using CloudInlet.Core.Transfers;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    // Read only selected paths. A stale baseline, excluded child or incomplete upload must never produce a partial link.
    public IReadOnlyList<TransferEntry> ReviewShare(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var settings = _settings;
        var point = paths.Count == 1 && File.Exists(paths[0]) ? PathRules.ValidateRelative(Path.GetRelativePath(settings.RootPath, paths[0]).Replace(Path.DirectorySeparatorChar, '/')) : null;
        var files = _manifest.ReadAll(point);
        var directories = point is null ? _manifest.ReadDirectories() : null;
        var reviewed = new List<TransferEntry>();
        foreach (var (safe, relative, folder) in SharePaths(settings, paths, ct))
        {
            CloudObject remote;
            if (folder)
            {
                var children = Directory.GetFileSystemEntries(safe);
                if (directories is not null && directories.TryGetValue(relative, out var directory)) remote = directory.Remote;
                else if (children.Length > 0)
                {
                    reviewed.Add(new("", relative, "", 0, Directory.GetLastWriteTimeUtc(safe), IsFolder: true));
                    continue;
                }
                else throw new IOException($"The empty folder {relative} has not reached the cloud yet.");
            }
            else
            {
                if (!files.TryGetValue(relative, out var file) || file.NativeMarkPending || IsLocallyChanged(ReadLocal(safe), file))
                    throw new IOException($"The current version of {relative} has not finished syncing.");
                remote = file.Remote;
            }
            var cloudName = PathRules.FromKey(folder ? remote.Key.TrimEnd('/') : remote.Key, settings.Prefix);
            if (!cloudName.Equals(relative, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The cloud path for {relative} has changed. Sync before sharing it.");
            reviewed.Add(new(remote.FileId, cloudName, remote.FileId, remote.Size, remote.ModifiedUtc, remote.Sha1, folder));
        }
        return reviewed;
    }

    // A live gateway shares the folder identity. The folder's contents stay live under that scope.
    public async Task<IReadOnlyList<TransferEntry>> PrepareLiveShareAsync(string[] paths, IProgress<string> progress, CancellationToken ct)
    {
        await _cycleGate.WaitAsync(ct);
        try
        {
            var settings = _settings;
            await ReadLocalJournalAsync(ct);
            var kept = _manifest.KeptLocal();
            var reviewed = new List<TransferEntry>(paths.Length);
            var spelling = new LocalPathSpelling(settings.RootPath);
            foreach (var item in paths)
            {
                var relative = spelling.ResolveSelection(item);
                if (Held(kept, relative) || kept.Any(p => p.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new IOException($"Resume local-only items in Folder backup before sharing {relative}.");
                var safe = PathRules.FullPath(settings.RootPath, relative);
                if (!Directory.Exists(safe)) continue;
                if (PathRules.IsExcluded(relative, settings, true) || new DirectoryInfo(safe).LinkTarget is not null)
                    throw new IOException("Choose an included folder inside this backup.");
                // The full first upload is still needed if this directory has uncommitted descendants.
                lock (_changesGate)
                    if (_snapshot.State != ClientState.UpToDate || _needsInventory || _dirty.Any(p => p.Equals(relative, StringComparison.OrdinalIgnoreCase) || p.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)))
                        break;
                if (_localInventory?.Directories.Contains(relative) != true) break;
                reviewed.Add(new("", relative, "", 0, Directory.GetLastWriteTimeUtc(safe), IsFolder: true));
            }
            if (reviewed.Count == paths.Length) return reviewed;
        }
        finally { _cycleGate.Release(); }
        return await PrepareShareAsync(paths, progress, ct);
    }

    private IEnumerable<(string Safe, string Relative, bool Folder)> SharePaths(AppSettings settings, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var kept = _manifest.KeptLocal();
        var spelling = new LocalPathSpelling(settings.RootPath);
        var pending = new Stack<string>(paths.Select(path => PathRules.FullPath(settings.RootPath, spelling.ResolveSelection(path))));
        while (pending.TryPop(out var path))
        {
            ct.ThrowIfCancellationRequested();
            var relative = PathRules.ValidateRelative(Path.GetRelativePath(settings.RootPath, path).Replace('\\', '/'));
            var safe = PathRules.FullPath(settings.RootPath, relative);
            if (Held(kept, relative))
                throw new IOException($"Resume backup for {relative} in Folder backup before sharing it.");
            var attrs = File.GetAttributes(safe);
            var folder = attrs.HasFlag(FileAttributes.Directory);
            if (new FileInfo(safe).LinkTarget is not null || (!folder && attrs.HasFlag(FileAttributes.ReparsePoint) && !_placeholders.IsPlaceholder(safe)))
                throw new IOException("Choose the original item instead of a linked file or folder.");
            if (PathRules.IsExcluded(relative, settings, folder))
            {
                if (paths.Contains(path, StringComparer.OrdinalIgnoreCase)) throw new IOException($"The backup excludes {relative}.");
                continue;
            }
            if (_localInventory?.Conflicts.Protects(relative) == true)
                throw new IOException($"Resolve the name conflict for “{relative}” in Activity before sharing.");
            yield return (safe, relative, folder);
            if (folder) foreach (var child in Directory.EnumerateFileSystemEntries(safe)) pending.Push(child);
        }
    }

    public async Task<IReadOnlyList<TransferEntry>> PrepareShareAsync(IReadOnlyList<string> paths, IProgress<string> progress, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        ct = lifetime.Token;
        if (paths.Count == 1 && File.Exists(paths[0]))
        {
            try
            {
                var ready = ReviewShare(paths, ct);
                if (ready.Count == 1 && (await FindCurrentAsync(_settings.BucketId, _settings.Prefix + ready[0].RelativePath, ct))?.FileId == ready[0].Id)
                    return ready;
            }
            catch (IOException) { /* A pending save needs the verified upload pipeline. */ }
        }
        string[] refresh;
        await _cycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settings;
            var selected = SharePaths(settings, paths, ct).ToArray();
            var current = new Dictionary<string, CloudObject>(StringComparer.Ordinal);
            var keys = selected.Select(s => settings.Prefix + s.Relative + (s.Folder ? "/" : "")).ToHashSet(StringComparer.Ordinal);
            var spelling = new LocalPathSpelling(settings.RootPath);
            foreach (var path in paths)
            {
                var key = settings.Prefix + spelling.ResolveSelection(path);
                if (Directory.Exists(path))
                {
                    await foreach (var row in _cloud.ListCurrentAsync(settings.BucketId, key + "/", ct))
                        if (keys.Contains(row.Key)) current[row.Key] = row;
                }
                else if (await FindCurrentAsync(settings.BucketId, key, ct) is { } row) current[key] = row;
            }
            try
            {
                var ready = ReviewShare(paths, ct);
                if (ready.All(e => e.IsFolder && e.Id.Length == 0 || current.GetValueOrDefault(settings.Prefix + e.RelativePath + (e.IsFolder ? "/" : ""))?.FileId == e.Id))
                    return ready;
            }
            catch (IOException) { /* Pending local changes are handled by the ordinary sync pipeline. */ }
            if (_paused || _policy() is not null) throw new IOException("Resume this backup before uploading the selected items.");
            progress.Report("Syncing selected changes to " + settings.BucketName + "…");
            // Explicitly sharing a local copy of a remotely removed file requests an upload.
            // Repair missing objects before normal reconciliation can interpret their absence as a delete.
            string ShareKey(string relative, string? previous)
            {
                var key = settings.Prefix + relative;
                if (previous is null) return key;
                if (!previous.StartsWith(settings.Prefix, StringComparison.Ordinal) ||
                    !previous.Equals(key, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The cloud path has changed. Sync before sharing it.");
                return previous;
            }

            var absent = selected.Where(s => !s.Folder && !current.ContainsKey(settings.Prefix + s.Relative)).ToArray();
            var priorFiles = absent.Length == 0 ? null : _manifest.ReadAll(absent.Length == 1 ? absent[0].Relative : null);
            foreach (var item in absent)
            {
                var key = ShareKey(item.Relative, priorFiles?.GetValueOrDefault(item.Relative)?.Remote.Key);
                if (await FindCurrentAsync(settings.BucketId, key, ct) is not null) continue;
                if (_placeholders.IsPlaceholder(item.Safe) && !_placeholders.IsHydrated(item.Safe))
                    throw new IOException("The local contents of " + item.Relative + " are unavailable.");
                progress.Report("Uploading " + item.Relative);
                var prepared = await PrepareLocalAsync(item.Relative, key, settings, ct) ?? throw new FileNotFoundException("The selected file moved.");
                UploadedLocal uploaded;
                await using (prepared.Source) uploaded = await UploadPreparedLocalAsync(prepared, settings, ct);
                await VerifyUploadedLocalAsync(uploaded, settings, ct);
                current[key] = uploaded.File;
                _transfers.Complete(item.Relative, ActivityKind.Upload);
            }
            IReadOnlyDictionary<string, SyncDirectoryEntry>? priorFolders = null;
            foreach (var item in selected.Where(s => s.Folder && !Directory.EnumerateFileSystemEntries(s.Safe).Any()))
            {
                priorFolders ??= _manifest.ReadDirectories();
                var key = ShareKey(item.Relative + "/", priorFolders.GetValueOrDefault(item.Relative)?.Remote.Key);
                if (current.ContainsKey(key) || await FindCurrentAsync(settings.BucketId, key, ct) is not null) continue;
                using var empty = new MemoryStream([]);
                var marker = await _cloud.UploadAsync(settings.BucketId, key, empty, 0, "da39a3ee5e6b4b0d3255bfef95601890afd80709",
                    Directory.GetLastWriteTimeUtc(item.Safe), cancellationToken: ct);
                await _cloud.VerifyUploadAsync(marker, settings.BucketId, ct);
                RememberDirectory(new(item.Relative, marker));
                current[key] = marker;
            }
            // Newly uploaded entries already passed the normal integrity checks.
            // Do not scan or transfer unrelated folders just to publish their link.
            try
            {
                var ready = ReviewShare(paths, ct);
                if (ready.All(e => e.IsFolder && e.Id.Length == 0 ||
                    current.GetValueOrDefault(settings.Prefix + e.RelativePath + (e.IsFolder ? "/" : ""))?.FileId == e.Id))
                    return ready;
            }
            catch (IOException) { /* Existing edits still need normal conflict resolution. */ }
            refresh = paths.Select(p => Path.GetRelativePath(settings.RootPath, p).Replace('\\', '/')).ToArray();
        }
        finally { _cycleGate.Release(); }
        await RefreshPathsAsync(refresh, ct);
        ct.ThrowIfCancellationRequested();
        var result = ReviewShare(paths, ct);
        foreach (var entry in result.Where(e => e.Id.Length > 0))
        {
            var key = _settings.Prefix + entry.RelativePath + (entry.IsFolder ? "/" : "");
            if ((await FindCurrentAsync(_settings.BucketId, key, ct))?.FileId != entry.Id)
                throw new IOException("The cloud copy changed. Review the latest version before sharing.");
        }
        return result;
    }
}
