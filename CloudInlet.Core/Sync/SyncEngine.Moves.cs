using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    private readonly ConcurrentDictionary<string, byte> _stopped = new(StringComparer.OrdinalIgnoreCase);
    private const string StoppedMessage = "Stopped. Choose Retry in Activity to continue syncing this item.";
    // CfHydratePlaceholder returns HRESULT_FROM_WIN32(ERROR_CLOUD_FILE_REQUEST_CANCELED)
    // to its caller even when the connector's own cancellation token is unrelated.
    private static bool NativeDownloadCancelled(Exception error) =>
        error.HResult == unchecked((int)0x8007018E) ||
        error is System.ComponentModel.Win32Exception { NativeErrorCode: 398 } ||
        error.InnerException is { } inner && NativeDownloadCancelled(inner);

    private IOException Stopped(string path)
    {
        if (_stopped.TryAdd(path, 1))
        {
            try { _manifest.SetStopped(path, true); }
            catch { _stopped.TryRemove(path, out _); throw; }
        }
        return new IOException(StoppedMessage);
    }

    private void ThrowIfStopped(string path)
    {
        if (_stopped.ContainsKey(path)) throw Stopped(path);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _renamedFolders =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record MoveCandidate(string Target, SyncEntry Old, LocalFile? Disk, ActivityKind Kind)
    {
        public bool Marker => Disk is null;
        public string Anchor { get; set; } = Target;
    }

    private void IdentifyMovedFolders(List<MoveCandidate> candidates,
        HashSet<string> missing, LocalSnapshot local, AppSettings settings,
        IReadOnlyDictionary<string, SyncDirectoryEntry> baseline, IReadOnlySet<string> recovering,
        IReadOnlySet<string> kept, Func<string, bool> relevant)
    {
        if (_cloud is not ICloudMoveStore || _placeholders is not IMovePlaceholderService) return;
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string source, string target)
        {
            if (source.Equals(target, StringComparison.OrdinalIgnoreCase) || !local.Directories.TryGetValue(target, out var actualTarget) ||
                local.Directories.Contains(source) || local.Files.ContainsKey(source) || local.IsUnavailable(source) ||
                local.IsUnavailable(target) || Held(kept, source) || Held(kept, target) ||
                PathRules.IsExcluded(source, settings, true) || PathRules.IsExcluded(target, settings, true) ||
                recovering.Contains("D:" + source) || !IsAbsent(PathRules.FullPath(settings.RootPath, source))) return;
            target = actualTarget;
            if (!roots.TryAdd(source, target) && roots[source] != target) ambiguous.Add(source);
        }
        foreach (var pair in _renamedFolders)
            if (relevant(pair.Key) || relevant(pair.Value))
            {
                _renamedFolders.TryRemove(pair);
                Add(pair.Key, pair.Value);
            }
        foreach (var move in candidates)
        {
            if (move.Kind == ActivityKind.Restore)
            {
                move.Anchor = Ancestors(move.Target).TakeWhile(p => !baseline.ContainsKey(p)).LastOrDefault() ?? move.Target;
                continue;
            }
            var source = move.Old.RelativePath;
            foreach (var parent in Ancestors(source))
            {
                var suffix = source[parent.Length..];
                if (move.Target.Length <= suffix.Length || !move.Target.EndsWith(suffix, StringComparison.Ordinal)) break;
                var target = move.Target[..^suffix.Length];
                if (move.Kind == ActivityKind.Copy)
                {
                    if (baseline.ContainsKey(target)) break;
                    move.Anchor = target;
                    continue;
                }
                if (!missing.Contains(parent) && (local.Directories.Contains(parent) ||
                    !IsAbsent(PathRules.FullPath(settings.RootPath, parent)))) break;
                Add(parent, target);
            }
        }
        var scope = TrashScope(settings);
        var previous = _manifest.FolderMoves(scope);
        var updates = new List<(string Source, string Version, string? Target)>();
        foreach (var entry in previous)
        {
            if (baseline.GetValueOrDefault(entry.Source)?.Remote.FileId != entry.Version ||
                local.Directories.Contains(entry.Source) || !local.Directories.Contains(entry.Target))
                updates.Add((entry.Source, entry.Version, null));
            else Add(entry.Source, entry.Target);
        }
        foreach (var path in ambiguous) roots.Remove(path);
        if (roots.Count > 0)
        {
            foreach (var move in candidates.Where(m => m.Kind == ActivityKind.Move))
                foreach (var parent in Ancestors(move.Old.RelativePath))
                    if (roots.TryGetValue(parent, out var target) && target + move.Old.RelativePath[parent.Length..] == move.Target)
                        move.Anchor = target;
            // The source marker is handled as part of the move, never as Trash.
            // Persist its mapping before any child loses its old placeholder identity.
            foreach (var (source, marker) in baseline)
            {
                var parent = Ancestors(source).Prepend(source).LastOrDefault(roots.ContainsKey);
                if (parent is null || recovering.Contains("D:" + source) || local.IsUnavailable(source) ||
                    Held(kept, source) || PathRules.IsExcluded(source, settings, true)) continue;
                var target = roots[parent] + source[parent.Length..];
                if (!local.Directories.TryGetValue(target, out var actualTarget) || local.IsUnavailable(target) || Held(kept, target) ||
                    PathRules.IsExcluded(target, settings, true)) continue;
                target = actualTarget;
                updates.Add((source, marker.Remote.FileId, target));
                candidates.Add(new(target, new(source, marker.Remote, 0, marker.Remote.ModifiedUtc), null,
                    ActivityKind.Move) { Anchor = roots[parent] });
            }
        }
        if (updates.Count != 0) _manifest.SaveFolderMoves(scope, updates);
    }

    private async Task<int> ApplyExplorerMovesAsync(AppSettings settings, List<MoveCandidate> candidates,
        LocalSnapshot snapshot, Dictionary<string, CloudObject> remote, Dictionary<string, CloudObject> directories,
        HashSet<string> handled, HashSet<string> deferred,
        Action<string> pending, CancellationToken token)
    {
        var mover = (ICloudMoveStore)_cloud;
        var native = (IMovePlaceholderService)_placeholders;
        var errors = 0;
        using var display = new BatchDisplay(this);
        var batches = new Dictionary<(string Anchor, ActivityKind Kind), CloudBatch>();
        var updated = new ConcurrentDictionary<MoveCandidate, CloudObject>();
        var changed = candidates.Where(item => item.Kind == ActivityKind.Move &&
            (item.Marker ? directories : remote).TryGetValue(item.Old.RelativePath, out var source) &&
            source.FileId != item.Old.Remote.FileId).ToHashSet();
        var finished = new List<(string, string, string?)>();
        foreach (var item in candidates)
        {
            if (item.Marker)
            {
                deferred.Add("D:" + item.Target);
                deferred.Add("D:" + item.Old.RelativePath);
            }
            else handled.Add(item.Target);
        }
        try
        {
            foreach (var group in candidates.GroupBy(m => (m.Anchor, m.Kind)))
            {
                var (anchor, kind) = group.Key;
                if (group.Any(m => deferred.Contains("F:" + m.Target) ||
                    kind == ActivityKind.Move && deferred.Contains("F:" + m.Old.RelativePath))) continue;
                var stopped = group.Select(m => m.Target).Prepend(anchor).FirstOrDefault(_stopped.ContainsKey);
                if (stopped is not null)
                {
                    pending(stopped);
                    Record(ActivityKind.Error, stopped, StoppedMessage);
                    errors++;
                    continue;
                }
                var label = kind == ActivityKind.Restore ? "Restoring from cloud Trash" :
                    kind == ActivityKind.Copy ? "Copying in cloud storage" : "Moving in cloud storage";
                var batch = new CloudBatch("move:" + settings.RootPath + "|" + anchor, _rootName, settings.RootPath,
                    anchor, kind, label, group.Count(), false, display.Publish, token, display.Retire, group.Select(DisplayPath));
                batches.Add(group.Key, batch);
                batch.Control.Changed += () =>
                {
                    if (batch.Control.CancelledByUser && batch.Completed < batch.Count) Stopped(anchor);
                };
            }
            async Task Execute(MoveCandidate item, CloudBatch batch, CancellationToken ct)
            {
                if (item.Marker && batch.Failure is not null) throw new IOException("Waiting for the folder contents.");
                if (changed.Contains(item)) throw new IOException("The original changed during the move.");
                var destination = await MovePlaceholderAsync(mover, native, settings, item, batch, ct).ConfigureAwait(false);
                updated[item] = destination;
            }
            void Settle(MoveCandidate item, Exception? error)
            {
                if (error is not null) return;
                var destination = updated[item];
                if (item.Marker)
                {
                    RememberDirectory(new(item.Target, destination));
                    _manifest.RemoveDirectory(item.Old.RelativePath);
                    directories.Remove(item.Old.RelativePath);
                    directories[item.Target] = destination;
                    finished.Add((item.Old.RelativePath, item.Old.Remote.FileId, null));
                }
                else
                {
                    RememberFile(new(item.Target, destination, item.Old.LocalSize, item.Old.LocalWriteUtc));
                    remote[item.Target] = destination;
                    if (item.Kind == ActivityKind.Move)
                    {
                        _manifest.Remove(item.Old.RelativePath);
                        remote.Remove(item.Old.RelativePath);
                    }
                    if (item.Kind == ActivityKind.Restore) _refreshTrash = true;
                    RefreshFileMetadata(snapshot, settings, item.Target);
                }
                if (item.Kind == ActivityKind.Move)
                {
                    _cloudIndex?.TryRemove(item.Old.Remote.Key, out _);
                    _inventoryWrites.Add(item.Old.RelativePath);
                }
                _inventoryWrites.Add(item.Target);
            }
            var active = candidates.Where(m => batches.ContainsKey((m.Anchor, m.Kind))).ToArray();
            foreach (var level in active.GroupBy(m => m.Marker ? m.Target.Count(c => c == '/') : int.MaxValue)
                .OrderByDescending(g => g.Key))
                await CloudBatch.RunAsync(level, TransferLimits.For(settings).Uploads, m => batches[(m.Anchor, m.Kind)],
                    Execute, Settle, token, DisplayPath);
            if (finished.Count > 0) _manifest.SaveFolderMoves(TrashScope(settings), finished);
            foreach (var group in active.GroupBy(m => (m.Anchor, m.Kind)))
            {
                var batch = batches[group.Key];
                if (batch.Failure is { } failure)
                {
                    errors++;
                    pending(batch.Path);
                    if (!batch.Control.CancelledByUser)
                        foreach (var item in group.Where(m => !updated.ContainsKey(m)))
                        {
                            pending(item.Target);
                            if (item.Kind == ActivityKind.Move) pending(item.Old.RelativePath);
                        }
                    Record(ActivityKind.Error, batch.Path, batch.Control.CancelledByUser ? Stopped(batch.Path).Message : failure.Message);
                }
                else
                {
                    var message = group.Key.Kind == ActivityKind.Restore ? "Restored from cloud Trash." :
                        group.Key.Kind == ActivityKind.Copy ? "Copied in cloud storage." : "Moved in cloud storage.";
                    Record(group.Key.Kind, batch.Path, message, group.Sum(m => m.Old.Remote.Size));
                }
            }
            return errors;
        }
        finally { foreach (var batch in batches.Values) batch.Dispose(); }
    }

    private static string DisplayPath(MoveCandidate item) => item.Target + (item.Marker ? "/" : "");

    private async Task<CloudObject> MovePlaceholderAsync(ICloudMoveStore mover, IMovePlaceholderService native,
        AppSettings settings, MoveCandidate item, CloudBatch batch, CancellationToken ct)
    {
        var old = item.Old;
        var copy = item.Kind == ActivityKind.Copy;
        var restore = item.Kind == ActivityKind.Restore;
        var key = settings.Prefix + item.Target + (item.Marker ? "/" : "");
        var path = PathRules.FullPath(settings.RootPath, item.Target);
        var source = PathRules.FullPath(settings.RootPath, old.RelativePath);
        var operation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
            copy ? "CloudInlet-copy-v1" : "CloudInlet-move-v1", settings.BucketId, old.Remote.Key, old.Remote.FileId, key)))).ToLowerInvariant();
        var control = batch.Control;
        var progress = new ControlledProgress<CloudDeletionProgress>(control, value =>
        {
            var label = value.Stage switch
            {
                CloudDeletionStage.VerifyingCopy => "Verifying the copy",
                CloudDeletionStage.RemovingOriginal => "Finishing the move",
                CloudDeletionStage.AwaitingConfirmation => "Waiting for copy confirmation",
                _ => restore ? "Restoring from cloud Trash" : copy ? "Copying in cloud storage" : "Moving in cloud storage"
            };
            batch.ReportItem(DisplayPath(item), label, value);
        });
        void VerifyLocal()
        {
            if (!restore && !copy && !IsAbsent(source)) throw new IOException("The original reappeared. Both locations were kept.");
            if (item.Marker)
            {
                if (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null)
                    throw new IOException("The destination folder changed during the move.");
                return;
            }
            var identity = native.ReadMoveIdentity(path);
            var disk = item.Disk!;
            if (identity?.FileId != old.Remote.FileId || identity.Key != old.Remote.Key ||
                identity.IsTrashPlaceholder != restore || disk.Size != old.Remote.Size ||
                disk.WriteUtc != (restore ? old.Remote.ModifiedUtc : old.LocalWriteUtc) ||
                File.GetLastWriteTimeUtc(path) != disk.WriteUtc.UtcDateTime ||
                copy && native.ReadMoveIdentity(source)?.FileId != identity.FileId)
                throw new IOException("The file changed during the move. The original was kept.");
        }
        VerifyLocal();
        progress.Report(new(CloudDeletionStage.Checking, TotalBytes: old.Remote.Size));
        await control.WaitAsync(ct);
        var destination = await mover.CopyForMoveAsync(settings.BucketId, old.Remote, key, operation, progress, ct);
        if (destination.Key != key || destination.Action != "upload" || destination.IsTrashPlaceholder ||
            destination.Size != old.Remote.Size || string.IsNullOrWhiteSpace(destination.FileId) ||
            !string.IsNullOrEmpty(old.Remote.Sha1) && !string.Equals(old.Remote.Sha1, destination.Sha1, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The cloud copy did not match. The original was kept.");
        if (!copy) progress.Report(new(CloudDeletionStage.RemovingOriginal, destination.Size, destination.Size));
        using var commit = await control.EnterRequestAsync(ct);
        VerifyLocal();
        if (!copy) await mover.FinishMoveAsync(settings.BucketId, old.Remote, destination, operation, ct);
        if (!item.Marker) await native.RebindMovedFileAsync(path, old.Remote, destination, CancellationToken.None);
        return destination;
    }
}
