using CloudInlet.Core.Transfers;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    // Read only selected paths. A stale baseline, excluded child or incomplete upload must never produce a partial link.
    public IReadOnlyList<TransferEntry> ReviewShare(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var settings = _settings;
        var files = _manifest.ReadAll();
        var directories = _manifest.ReadDirectories();
        var reviewed = new List<TransferEntry>();
        foreach (var (safe, relative, folder) in SharePaths(settings, paths, ct))
        {
            CloudObject remote;
            if (folder)
            {
                var children = Directory.GetFileSystemEntries(safe);
                if (directories.TryGetValue(relative, out var directory)) remote = directory.Remote;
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
            reviewed.Add(new(remote.FileId, relative, remote.FileId, remote.Size, remote.ModifiedUtc, remote.Sha1, folder));
        }
        return reviewed;
    }

    private IEnumerable<(string Safe, string Relative, bool Folder)> SharePaths(AppSettings settings, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var pending = new Stack<string>(paths);
        var count = 0;
        while (pending.TryPop(out var path))
        {
            ct.ThrowIfCancellationRequested();
            var relative = PathRules.ValidateRelative(Path.GetRelativePath(settings.RootPath, path).Replace('\\', '/'));
            var safe = PathRules.FullPath(settings.RootPath, relative);
            var attrs = File.GetAttributes(safe);
            var folder = attrs.HasFlag(FileAttributes.Directory);
            if (new FileInfo(safe).LinkTarget is not null || (!folder && attrs.HasFlag(FileAttributes.ReparsePoint) && !_placeholders.IsPlaceholder(safe)))
                throw new IOException("Choose the original item instead of a linked file or folder.");
            if (PathRules.IsExcluded(relative, settings, folder))
            {
                if (paths.Contains(path, StringComparer.OrdinalIgnoreCase)) throw new IOException($"The backup excludes {relative}.");
                continue;
            }
            if (++count > 5000) throw new IOException("Share up to 5,000 files and folders at once.");
            yield return (safe, relative, folder);
            if (folder) foreach (var child in Directory.EnumerateFileSystemEntries(safe)) pending.Push(child);
        }
    }

    public async Task<IReadOnlyList<TransferEntry>> PrepareShareAsync(IReadOnlyList<string> paths, IProgress<string> progress, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        ct = lifetime.Token;
        await _cycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settings;
            var selected = SharePaths(settings, paths, ct).ToArray();
            var current = new Dictionary<string, CloudObject>(StringComparer.Ordinal);
            var keys = selected.Select(s => settings.Prefix + s.Relative + (s.Folder ? "/" : "")).ToHashSet(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                var key = settings.Prefix + Path.GetRelativePath(settings.RootPath, path).Replace('\\', '/');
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
            var absent = selected.Where(s => !s.Folder && !current.ContainsKey(settings.Prefix + s.Relative)).ToArray();
            foreach (var item in absent)
            {
                var key = settings.Prefix + item.Relative;
                if (await FindCurrentAsync(settings.BucketId, key, ct) is not null) continue;
                if (_placeholders.IsPlaceholder(item.Safe) && !_placeholders.IsHydrated(item.Safe))
                    throw new IOException("The local contents of " + item.Relative + " are unavailable.");
                progress.Report("Uploading " + item.Relative);
                var prepared = await PrepareLocalAsync(item.Relative, settings, ct) ?? throw new FileNotFoundException("The selected file moved.");
                UploadedLocal uploaded;
                await using (prepared.Source) uploaded = await UploadPreparedLocalAsync(prepared, settings, ct);
                await VerifyUploadedLocalAsync(uploaded, settings, ct);
                _transfers.Complete(item.Relative, ActivityKind.Upload);
            }
            foreach (var item in selected.Where(s => s.Folder && !Directory.EnumerateFileSystemEntries(s.Safe).Any()))
            {
                var key = settings.Prefix + item.Relative + "/";
                if (current.ContainsKey(key) || await FindCurrentAsync(settings.BucketId, key, ct) is not null) continue;
                using var empty = new MemoryStream([]);
                var marker = await _cloud.UploadAsync(settings.BucketId, key, empty, 0, "da39a3ee5e6b4b0d3255bfef95601890afd80709",
                    Directory.GetLastWriteTimeUtc(item.Safe), cancellationToken: ct);
                await _cloud.VerifyUploadAsync(marker, settings.BucketId, ct);
                _manifest.PutDirectory(new(item.Relative, marker));
            }
            await ReconcileAsync(ct);
            return ReviewShare(paths, ct);
        }
        finally { _cycleGate.Release(); }
    }
}
