namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    // A 1.5.7 installation could exit after writing a Trash receipt but before
    // committing its inventory. Only reuse a single corroborated group for the
    // SAME deleted root. Never join separate deletions based on the name alone.
    private async Task<Dictionary<string, Guid>> RecoverTrashGroupsAsync(AppSettings settings,
        Dictionary<string, (CloudObject File, string? Folder)> items, Dictionary<string, RemovalIntent> saved,
        IReadOnlyDictionary<string, SyncEntry> baseline, IReadOnlyDictionary<string, SyncDirectoryEntry> markers,
        Dictionary<string, LocalFile>? interrupted, Dictionary<string, CloudObject> current,
        Dictionary<string, CloudObject> directories, CancellationToken token)
    {
        var groups = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        if (settings.PermanentlyDeleteCloudHistory || items.Count == 0) return groups;
        var missing = items.Values.Select(v => v.Folder).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, plan) in saved)
            if (plan.Folder is { } folder && items.TryGetValue(item, out var entry) &&
                entry.Folder == folder && plan.Matches(entry.File, false))
                groups[folder] = plan.Batch;
        missing.ExceptWith(groups.Keys);
        if (missing.Count == 0) return groups;
        bool Inspected(string path) => Ancestors(path).Any(missing.Contains);
        if (interrupted is not { Count: > 0 } &&
            !baseline.Keys.Any(p => !current.ContainsKey(p) && Inspected(p)) &&
            !markers.Keys.Any(p => !directories.ContainsKey(p) && Inspected(p))) return groups;
        if (_cloud.ListTrashAsync(settings.BucketId, settings.Prefix, token) is not { } receipts) return groups;
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var (path, file) in VisibleTrashAsync(receipts, settings, token))
        {
            if (file.TrashOrigin is not { Folder: { } root, Group: { } group } origin ||
                !missing.Contains(root) || !Guid.TryParseExact(group, "N", out var id) || id == Guid.Empty) continue;
            var relative = path.TrimEnd('/');
            if (!(relative == root || relative.StartsWith(root + "/", StringComparison.Ordinal))) continue;
            var prior = path.EndsWith('/') ? markers.GetValueOrDefault(relative)?.Remote : baseline.GetValueOrDefault(relative)?.Remote;
            if (prior is null)
            {
                if (interrupted?.GetValueOrDefault(relative) is not { } old || old.Size != file.Size ||
                    old.WriteUtc.ToUnixTimeMilliseconds() != file.ModifiedUtc.ToUnixTimeMilliseconds() ||
                    current.ContainsKey(relative) || directories.ContainsKey(relative)) continue;
            }
            else if (prior.FileId != origin.Version) continue;
            if (!groups.TryAdd(root, id) && groups[root] != id) ambiguous.Add(root);
        }
        foreach (var root in ambiguous) groups.Remove(root);
        return groups;
    }

    // Publish a bounded number of logical operations, with stable controls
    // across all their worker callbacks. Progress never mutates the inventory.
    private sealed class BatchDisplay(SyncEngine engine) : IDisposable
    {
        private readonly SyncSnapshot _before = engine._snapshot;
        private readonly Dictionary<string, TransferSnapshot> _rows = new(StringComparer.Ordinal);
        private bool _closed, _published;
        public void Publish(TransferSnapshot row)
        {
            lock (_rows)
            {
                if (_closed) return;
                _published = true;
                _rows[row.Id] = row;
                var visible = _rows.Values.Take(256).ToArray();
                var first = visible[0];
                engine.SetStatus(_before with
                {
                    State = ClientState.Syncing, Message = first.OperationLabel + " · " + (first.SelectionName ?? first.RelativePath),
                    Pending = _rows.Count, Deletion = first.Deletion, DeletionItem = first,
                    AdditionalDeletions = visible.Length > 1 ? visible[1..] : []
                });
            }
        }

        public void Retire(string id)
        {
            lock (_rows) _rows.Remove(id);
        }

        public void Dispose()
        {
            lock (_rows)
            {
                _closed = true;
                if (_published) engine.SetStatus(_before with { Message = "Finishing cloud changes" });
            }
        }
    }

    private async Task<int> ApplyRemovalsAsync(AppSettings settings,
        Dictionary<string, (CloudObject File, string? Folder)> items, Dictionary<string, RemovalIntent> saved,
        Dictionary<string, Guid> groups, bool approved, Dictionary<string, CloudObject> remote,
        Dictionary<string, CloudObject> remoteDirectories, HashSet<string> deferred, Action<string> pending,
        CancellationToken token)
    {
        var permanent = settings.PermanentlyDeleteCloudHistory;
        var scope = TrashScope(settings);
        var plan = new List<RemovalIntent>(items.Count);
        var looseId = Guid.NewGuid();
        string? first = null;
        var obsolete = new List<string>();
        foreach (var (item, prior) in saved)
        {
            var head = (prior.Directory ? remoteDirectories : remote).GetValueOrDefault(prior.Path);
            // A policy change must stay under review on subsequent scans too.
            // Discarding the saved mode here could silently turn a move into a purge.
            if (!deferred.Contains(item) && (head is null || !prior.Matches(head, permanent) || !items.ContainsKey(item)))
                obsolete.Add(item);
        }
        foreach (var (item, (file, folder)) in items)
        {
            var path = item[2..];
            var previous = saved.GetValueOrDefault(item);
            RemovalIntent intent;
            if (previous is not null && previous.Folder == folder && previous.Matches(file, permanent))
                intent = previous with { Approved = approved || previous.Approved };
            else
            {
                if (folder is not null && !groups.ContainsKey(folder)) groups[folder] = Guid.NewGuid();
                intent = new(item, file.Key, file.FileId, folder, folder is null ? looseId : groups[folder],
                    folder ?? (first ??= path), permanent, approved);
            }
            plan.Add(intent);
            // Never let ordinary reconciliation recreate a source, including
            // failed children or a parent held back for an unfinished marker.
            deferred.Add(item);
        }
        _manifest.SaveRemovals(scope, plan, obsolete);
        if (plan.Count == 0) return 0;
        using var display = new BatchDisplay(this);
        var batches = new Dictionary<Guid, CloudBatch>();
        var confirmed = new List<RemovalIntent>(32);
        var errors = 0;
        void Flush()
        {
            if (confirmed.Count == 0) return;
            _manifest.CompleteRemovals(scope, confirmed);
            foreach (var entry in confirmed)
            {
                (entry.Directory ? remoteDirectories : remote).Remove(entry.Path);
                _cloudIndex?.TryRemove(entry.Key, out _);
                if (!entry.Directory)
                {
                    deferred.Remove(entry.Item);
                    if (_removedLeaves.Count >= WatcherCapacity) _removedLeaves.Clear();
                    _removedLeaves.Add(entry.Path);
                }
            }
            if (!permanent) _refreshTrash = true;
            confirmed.Clear();
        }

        try
        {
            static string DisplayPath(RemovalIntent entry) => entry.Path + (entry.Directory ? "/" : "");
            foreach (var set in plan.GroupBy(p => p.Batch))
            {
                var root = set.First();
                if (_stopped.ContainsKey(root.Anchor) || set.Any(e => _stopped.ContainsKey(e.Path)))
                {
                    foreach (var path in set.Select(e => e.Path).Append(root.Anchor).Distinct().Where(_stopped.ContainsKey))
                    {
                        pending(path);
                        Record(ActivityKind.Error, path, StoppedMessage);
                        errors++;
                    }
                    continue;
                }
                var batch = new CloudBatch("delete:" + set.Key.ToString("N"), _rootName, settings.RootPath, root.Anchor,
                    ActivityKind.Delete, permanent ? "Deleting permanently" : "Moving to cloud Trash",
                    set.Count(), root.Folder is null, display.Publish, token, display.Retire, set.Select(DisplayPath));
                batches.Add(set.Key, batch);
                batch.Control.Changed += () =>
                {
                    if (batch.Control.CancelledByUser && batch.Completed < batch.Count) Stopped(batch.Path);
                };
            }
            async Task RemoveAsync(RemovalIntent entry, CloudBatch batch, CancellationToken ct)
            {
                if (entry.Directory && batch.Failure is not null)
                    throw new IOException("Waiting for the folder contents to finish.");
                CheckRoot(settings);
                if (!IsAbsent(PathRules.FullPath(settings.RootPath, entry.Folder ?? entry.Path)))
                {
                    Wake();
                    throw new IOException("The local item reappeared. Its cloud version was kept.");
                }
                (Guid Id, int Depth)? group = !permanent && entry.Folder is { } folder
                    ? (entry.Batch, entry.Path[folder.Length..].Count(c => c == '/')) : null;
                await CloudDeletion.RunAsync(_cloud, settings.BucketId, items[entry.Item].File, permanent, entry.Path,
                    (label, value) => batch.ReportItem(DisplayPath(entry), label, value), ct, batch.Control, group).ConfigureAwait(false);
            }
            void Settle(RemovalIntent entry, Exception? error)
            {
                if (error is not null) return;
                confirmed.Add(entry);
                if (confirmed.Count >= 32) Flush();
            }
            // A failed child never retires its parent. Levels are barriers only
            // for directory markers, not for files in different subdirectories.
            var workers = TransferLimits.For(settings).Uploads;
            var levels = plan.Where(p => batches.ContainsKey(p.Batch))
                .GroupBy(p => p.Directory ? p.Path.Count(c => c == '/') : int.MaxValue)
                .OrderByDescending(g => g.Key);
            foreach (var level in levels)
            {
                await CloudBatch.RunAsync(level, workers, p => batches[p.Batch], RemoveAsync, Settle, token, DisplayPath);
                Flush();
            }
            foreach (var batch in batches.Values)
            {
                if (batch.Failure is { } failure)
                {
                    errors++;
                    pending(batch.Path);
                    var detail = batch.Control.CancelledByUser ? Stopped(batch.Path).Message :
                        batch.Count == 1 ? failure.Message : $"{batch.Completed:N0} of {batch.Count:N0} items finished. {failure.Message}";
                    Record(ActivityKind.Error, batch.Path, detail, selectionName: batch.SelectionName);
                }
                else
                {
                    var detail = DeletionDetail(settings, batch.Count);
                    Record(ActivityKind.Delete, batch.Path, detail, selectionName: batch.SelectionName);
                }
            }
        }
        finally
        {
            foreach (var batch in batches.Values) batch.Dispose();
            Flush();
        }
        return errors;
    }
}
