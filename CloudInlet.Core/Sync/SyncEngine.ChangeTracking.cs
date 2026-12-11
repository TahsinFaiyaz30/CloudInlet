using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    private readonly ICloudChangeFeed? _changeFeed;
    private Task? _feedTask;
    private CloudChangeBatch? _feedBatch;
    private TaskCompletionSource? _applied;
    private volatile bool _feedHealthy;
    private int _recoverFeed;
    private ConcurrentDictionary<string, CloudObject>? _cloudIndex;
    private string? _indexScope;
    private DateTimeOffset _lastAudit;
    private int _quietPolls;
    private string FeedScope(AppSettings settings) => Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(settings)));
    private readonly TaskCompletionSource _initialFeed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _batchScope;

    private async Task WatchCloudAsync()
    {
        var token = _lifetime.Token;
        string? cursor = null, scope = null;
        bool connected = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var settings = _settings;
                    var currentScope = FeedScope(settings);
                    if (scope != currentScope)
                    {
                        cursor = _manifest.ChangeCheckpoint(currentScope)?.Cursor;
                        scope = currentScope;
                        connected = false;
                    }
                    var batch = await _changeFeed!.ReadChangesAsync(settings.BucketId, settings.Prefix, cursor, connected, token);
                    if (settings != _settings) continue;
                    if (batch is null)
                    {
                        connected = false;
                        RecoverCloudFeed();
                        _initialFeed.TrySetResult();
                        await Task.Delay(TimeSpan.FromSeconds(30), token);
                        continue;
                    }

                    var reconnect = !connected;
                    connected = true;
                    _feedHealthy = batch.CoversExternalChanges;
                    if (reconnect || batch.Reset || batch.Keys.Count > 0 || cursor != batch.Cursor)
                    {
                        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (_changesGate)
                        {
                            _feedBatch = batch;
                            _batchScope = scope;
                            _applied = applied;
                        }
                        _initialFeed.TrySetResult();
                        Wake();
                        await applied.Task.WaitAsync(token);
                    }
                    cursor = batch.Cursor;
                }
                catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    connected = false;
                    RecoverCloudFeed();
                    _initialFeed.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void RecoverCloudFeed()
    {
        if (!_feedHealthy) return;
        _feedHealthy = false;
        Interlocked.Exchange(ref _recoverFeed, 1);
        Wake();
    }

    private void ReleaseCloudBatch()
    {
        lock (_changesGate)
        {
            _feedBatch = null;
            _batchScope = null;
            _applied?.TrySetResult();
            _applied = null;
        }
    }

    private readonly object _changesGate = new();
    private HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private bool _needsInventory = true;
    private long _invalidations;
    private LocalSnapshot? _localInventory;
    private DateTimeOffset _nextRemoteCheck;

    private bool _journalInitialized;
    private string? _journalScope;
    private DateTimeOffset _journalRetry;
    private bool _rebuiltInventory;
    private Dictionary<string, string>? _lastCloudVersions;
    private async Task<List<CloudObject>> ReadCloudInventoryAsync(AppSettings settings, CancellationToken ct)
    {
        var inventory = new List<CloudObject>();
        await foreach (var item in _cloud.ListCurrentAsync(settings.BucketId, settings.Prefix, ct))
            inventory.Add(item);
        return inventory;
    }
    private void RememberFile(SyncEntry entry)
    {
        _manifest.Put(entry);
        if (_cloudIndex is { } index) index[entry.Remote.Key] = entry.Remote;
    }

    private void RememberDirectory(SyncDirectoryEntry entry)
    {
        _manifest.PutDirectory(entry);
        if (_cloudIndex is { } index) index[entry.Remote.Key] = entry.Remote;
    }

    private async Task RefreshCloudPathsAsync(AppSettings settings, string[] changes, CancellationToken ct)
    {
        var index = _cloudIndex!;
        var local = _localInventory!;
        var scanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in changes.OrderBy(p => p.Length))
        {
            ct.ThrowIfCancellationRequested();
            if (Ancestors(relative).Any(scanned.Contains)) continue;
            var path = PathRules.FullPath(settings.RootPath, relative);
            bool folder = Directory.Exists(path) || local.Directories.Contains(relative);
            if (PathRules.IsExcluded(relative, settings, folder)) continue;
            var key = settings.Prefix + relative;
            var current = await FindCurrentAsync(settings.BucketId, key, ct);
            if (current is null) index.TryRemove(key, out _);
            else index[key] = current;

            // A directory deletion must include objects created by another device below that directory.
            if (!folder && (local.Files.ContainsKey(relative) || File.Exists(path))) continue;
            var prefix = key + "/";
            var branch = new Dictionary<string, CloudObject>(StringComparer.Ordinal);
            await foreach (var file in _cloud.ListCurrentAsync(settings.BucketId, prefix, ct))
            {
                if (!file.Key.StartsWith(prefix, StringComparison.Ordinal) || !branch.TryAdd(file.Key, file))
                    throw new InvalidDataException("The connector returned an inconsistent folder listing.");
            }
            foreach (var previous in index.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && !branch.ContainsKey(k)))
                index.TryRemove(previous, out _);
            foreach (var file in branch.Values) index[file.Key] = file;
            scanned.Add(relative);
        }
    }

    private readonly HashSet<string> _inventoryWrites = new(StringComparer.OrdinalIgnoreCase);

    private async Task ReadLocalJournalAsync(CancellationToken ct)
    {
        if (_placeholders is not ILocalChangeJournal journal || _watcher is null || _journalRetry > DateTimeOffset.UtcNow) return;
        try
        {
            var opening = !_journalInitialized;
            if (opening)
            {
                _journalInitialized = true;
                long epoch;
                lock (_changesGate) epoch = _invalidations;
                var identity = await journal.OpenJournalAsync(_settings.RootPath, ct);
                _manifest.BindLocalRoot(identity);
                _journalScope = Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { identity, settings = _settings })));
                var inventory = new LocalSnapshot();
                if (_manifest.RestoreInventory(_journalScope, (path, value) =>
                {
                    if (value == "blocked") inventory.Block(path);
                    else if (value is null) inventory.Directories.Add(path);
                    else inventory.Files.Add(path, System.Text.Json.JsonSerializer.Deserialize<LocalFile>(value)!);
                })) { _localInventory = inventory; lock (_changesGate) if (_invalidations == epoch) _needsInventory = false; }
            }
            if (_journalScope is null) return;
            const int batchBudget = 8;
            for (var read = 0; read < batchBudget; read++)
            {
                var batch = await journal.ReadJournalAsync(ct);
                if (batch.Lost)
                {
                    _manifest.InvalidateInventory(); _localInventory = null; _journalInitialized = false;
                    await journal.AcknowledgeJournalAsync(true, ct);
                    break;
                }
                if (batch.Paths.Count == 0) break;
                _manifest.JournalChanges(batch.Paths.Where(p => !ConnectorPathsExcluded(p)).ToArray());
                await journal.AcknowledgeJournalAsync(false, ct);
                if (read + 1 == batchBudget)
                {
                    // The watcher covers new changes. If previous downtime still has unconsumed
                    // records, establish a current baseline before trusting the restored inventory.
                    if (opening) lock (_changesGate) _needsInventory = true;
                    Wake();
                }
            }
            lock (_changesGate) _dirty.UnionWith(_manifest.PendingLocalChanges());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _journalInitialized = false;
            _journalRetry = DateTimeOffset.UtcNow.AddMinutes(1);
            _journalScope = null; _localInventory = null; _manifest.InvalidateInventory();
            System.Diagnostics.Trace.TraceInformation("Windows change tracking is unavailable for this root. A full inventory will recover it.");
        }
    }

    private void CommitInventory(IEnumerable<string>? changed)
    {
        if (_journalScope is null) return;
        if (_localInventory is not { } local) { _manifest.InvalidateInventory(); return; }
        bool replace = _rebuiltInventory || changed is null;
        if (!replace && changed is string[] { Length: 0 } && _inventoryWrites.Count == 0) return;
        IEnumerable<string> paths = replace ? local.Directories.Concat(local.Files.Keys).Concat(local.BlockedPaths) : changed!.Concat(_inventoryWrites).Distinct(StringComparer.OrdinalIgnoreCase);
        _manifest.SaveInventory(_journalScope, replace, paths.Select(p => local.Files.TryGetValue(p, out var f) ?
            (p, (string?)System.Text.Json.JsonSerializer.Serialize(f), true) : local.BlockedPaths.Contains(p) ? (p, (string?)"blocked", true) : (p, (string?)null, local.Directories.Contains(p))));
    }

    private void LocalMetadataChanged(string fullPath)
    {
        try
        {
            // Directory timestamps can arrive after an inventory. Child edits and name changes
            // have their own notifications, including both sides of a rename.
            if (Directory.Exists(fullPath) && new DirectoryInfo(fullPath).LinkTarget is null) return;
        }
        catch (Exception error) when (IsUnavailableScanError(error)) { }
        RecordPath(fullPath);
    }

    private void RecordPath(string fullPath)
    {
        var path = Path.GetRelativePath(_settings.RootPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        if (ConnectorPathsExcluded(path)) return;
        lock (_changesGate)
        {
            if (_dirty.Count >= 8192) { _needsInventory = true; _invalidations++; }
            else _dirty.Add(path);
        }
        Wake();
    }

    private static bool ConnectorPathsExcluded(string path) => PathRules.IsExcluded(path, Array.Empty<string>());

    private void InvalidateInventory()
    {
        lock (_changesGate) { _needsInventory = true; _invalidations++; _dirty.Clear(); }
        Wake();
    }

}
