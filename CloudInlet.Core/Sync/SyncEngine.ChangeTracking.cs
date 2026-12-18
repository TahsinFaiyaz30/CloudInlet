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
    // Appearance, bandwidth, taskbar and notification preferences do not change the tree.
    private static string FeedScope(AppSettings s) => Digest(new
    {
        s.AccountId, s.BucketId, s.RootPath, s.Prefix, s.FilesOnDemand, s.Exclusions,
        s.DisabledLegacyExclusions, s.SelectedExclusions, s.GuidedExclusions, s.RootBindings
    });
    private static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value)));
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
                    if (!batch.CoversExternalChanges) RecoverCloudFeed();
                    else _feedHealthy = true;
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

    private volatile bool _journalInitialized;
    private string? _journalIdentity;
    private bool _drainingJournal;
    private string _scanReason = "Initial inventory";
    private HashSet<string> _outstanding = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _nextRetry = DateTimeOffset.MaxValue;
    private int _retryAttempts;
    private bool _retryCycle;
    private bool _unrepresentableCloudKeys;
    private int _retryRequested;
    private string? _journalScope;
    private DateTimeOffset _journalRetry;
    private bool _rebuiltInventory;
    private bool _restampInventory;
    private CancellationTokenSource? _backgroundListing;
    private DateTimeOffset _allowListingYield;

    // Only an idle, read-only audit can yield. A partial page must never be
    // interpreted as a deletion, and deliberate recovery scans always finish.
    private async Task<List<CloudObject>?> ReadIdleListingAsync(AppSettings settings, CancellationToken ct)
    {
        using var listing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_changesGate)
        {
            if (_dirty.Count != 0 || _needsInventory || _feedBatch is not null || _retryRequested != 0)
                return null;
            _backgroundListing = listing;
        }
        try
        {
            var files = await ReadCloudInventoryAsync(settings, listing.Token);
            listing.Token.ThrowIfCancellationRequested();
            return files;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && listing.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_changesGate) _backgroundListing = null;
        }
    }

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

    // A version change to an already verified key cannot change the folder
    // hierarchy. Keep the normal conflict, approval and transfer code, but
    // read only the corresponding SQLite rows. Structural changes take the
    // full hierarchy validation path, including case collisions on Windows.
    private Dictionary<string, SyncEntry>? ExistingFilesOnly(AppSettings settings, HashSet<string>? affected,
        HashSet<string> changedKeys, string[]? changes)
    {
        if (affected is not { Count: > 0 and <= 32 } || changes is null ||
            _localInventory is not { } inventory || _cloudIndex is null || _verifyAllFolderStatus ||
            inventory.BlockedPaths.Count != 0 || inventory.Conflicts.Any || !_retryActions.IsEmpty || _unrepresentableCloudKeys ||
            _snapshot.State is not (ClientState.UpToDate or ClientState.Attention)) return null;
        var files = new Dictionary<string, SyncEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in affected)
        {
            var key = settings.Prefix + path;
            if (!inventory.Files.ContainsKey(path) || inventory.Directories.Contains(path) ||
                !_cloudIndex.TryGetValue(key, out var remote) || remote.Action != "upload" ||
                remote.Key != key || PathRules.IsExcluded(path, settings) ||
                Ancestors(path).Any(parent => !inventory.Directories.Contains(parent))) return null;
            var prior = _manifest.ReadAll(path).GetValueOrDefault(path);
            if (prior is null || prior.RelativePath != path || prior.Remote.Key != key) return null;
            files.Add(path, prior);
        }
        var known = files.Values.Select(f => f.Remote.Key).ToHashSet(StringComparer.Ordinal);
        return changedKeys.All(known.Contains) && changes.All(files.ContainsKey) ? files : null;
    }

    // Explorer and the Windows journal can deliver a child notification long
    // before the parent. Collapse only ancestors known to the previous inventory
    // that Windows positively reports missing. A live parent means a selection
    // of individual children, even when every child was removed.
    private string[] IncludeRemovedParents(AppSettings settings, string[] paths)
    {
        if (_localInventory is not { } inventory || paths.Length == 0) return paths;
        var parents = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var root = path;
            foreach (var parent in Ancestors(path))
            {
                if (!inventory.Directories.Contains(parent) || inventory.IsUnavailable(parent)) break;
                if (!parents.TryGetValue(parent, out var absent))
                {
                    try { absent = IsAbsent(PathRules.FullPath(settings.RootPath, parent)); }
                    catch (Exception e) when (IsUnavailableScanError(e)) { absent = false; }
                    parents[parent] = absent;
                }
                if (!absent) break;
                root = parent;
            }
            roots.Add(root);
        }
        return roots.ToArray();
    }

    private async Task RefreshCloudPathsAsync(AppSettings settings, string[] changes, CancellationToken ct)
    {
        var index = _cloudIndex!;
        var local = _localInventory!;
        var scanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requests = new List<(string Key, bool Tree)>(changes.Length);
        foreach (var relative in changes.OrderBy(p => p.Length))
        {
            ct.ThrowIfCancellationRequested();
            if (Ancestors(relative).Any(scanned.Contains)) continue;
            var path = PathRules.FullPath(settings.RootPath, relative);
            bool folder = Directory.Exists(path) || local.Directories.Contains(relative);
            if (PathRules.IsExcluded(relative, settings, folder)) continue;
            bool tree = folder || !(local.Files.ContainsKey(relative) || File.Exists(path));
            requests.Add((settings.Prefix + relative, tree));
            if (tree) scanned.Add(relative);
        }

        // Independent branches and loose files can be checked together. Keep a
        // single ceiling on requests, and only retire a branch after its last page.
        var previousByRoot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (scanned.Count != 0)
        {
            var prefixes = requests.Where(r => r.Tree).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var key in index.Keys)
            {
                var parent = Ancestors(key).FirstOrDefault(prefixes.Contains);
                if (parent is null) continue;
                if (!previousByRoot.TryGetValue(parent, out var keys)) previousByRoot[parent] = keys = [];
                keys.Add(key);
            }
        }
        var options = new ParallelOptions { CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(TransferLimits.For(settings).Uploads, 1, 16) };
        await Parallel.ForEachAsync(requests, options, async (request, token) =>
        {
            var (key, tree) = request;
            var current = await FindCurrentAsync(settings.BucketId, key, token);
            if (current is null) index.TryRemove(key, out _);
            else index[key] = current;
            if (!tree) return;
            var prefix = key + "/";
            var branch = new Dictionary<string, CloudObject>(StringComparer.Ordinal);
            await foreach (var file in _cloud.ListCurrentAsync(settings.BucketId, prefix, token))
            {
                if (!file.Key.StartsWith(prefix, StringComparison.Ordinal) || !branch.TryAdd(file.Key, file))
                    throw new InvalidDataException("The connector returned an inconsistent folder listing.");
            }
            if (previousByRoot.TryGetValue(key, out var previous))
                foreach (var old in previous)
                    if (!branch.ContainsKey(old)) index.TryRemove(old, out _);
            foreach (var file in branch.Values) index[file.Key] = file;
        }).ConfigureAwait(false);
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
                var settings = _settings;
                var scope = Digest(new { identity, tree = FeedScope(settings) });
                var inventory = new LocalSnapshot();
                void Restore(string path, string? value)
                {
                    if (value == "blocked") inventory.Block(path);
                    else if (value is null) inventory.Directories.Add(path);
                    else inventory.Files.Add(path, System.Text.Json.JsonSerializer.Deserialize<LocalFile>(value)
                        ?? throw new InvalidDataException("The local inventory is incomplete."));
                }

                // Also accept the previous version's stamp for this exact device and settings.
                // Only restore on startup. A live watcher may have newer, unsaved metadata.
                if (_localInventory is null && epoch == 0 &&
                    (_manifest.RestoreInventory(scope, Restore) || _manifest.RestoreInventory(Digest(new { identity, settings }), Restore)))
                {
                    _localInventory = inventory;
                    lock (_changesGate) if (_invalidations == epoch) _needsInventory = false;
                }
                else if (_journalScope is null && _localInventory is not null &&
                         (_journalIdentity is null || _journalIdentity == identity))
                {
                    // The watcher stayed up throughout a journal outage. Re-stamp
                    // its live inventory only after a successful journal read.
                    _restampInventory = true;
                }
                else if (_journalIdentity != identity || _journalScope != scope)
                    _localInventory = null;
                _drainingJournal = ReferenceEquals(_localInventory, inventory);
                _journalIdentity = identity;
                _journalScope = scope;
                lock (_changesGate) _dirty.UnionWith(_manifest.PendingLocalChanges());
            }
            if (_journalScope is null) return;
            const int batchBudget = 8;
            for (var read = 0; ; read++)
            {
                var batch = await journal.ReadJournalAsync(ct);
                if (batch.Lost)
                {
                    _scanReason = "Windows change history was reset";
                    _manifest.InvalidateInventory(); _localInventory = null; _journalInitialized = false;
                    _drainingJournal = false;
                    await journal.AcknowledgeJournalAsync(true, ct);
                    break;
                }
                if (batch.Paths.Count == 0) { _drainingJournal = false; break; }
                var accepted = batch.Paths.Where(p => !ConnectorPathsExcluded(p)).ToArray();
                _manifest.JournalChanges(accepted);
                lock (_changesGate) _dirty.UnionWith(accepted);
                await journal.AcknowledgeJournalAsync(false, ct);
                if (read + 1 == batchBudget && !_drainingJournal)
                {
                    Wake();
                    break;
                }
                if (_drainingJournal && (read + 1) % batchBudget == 0)
                    SetStatus(_snapshot with { State = ClientState.Syncing, Message = "Catching up on changes made while CloudInlet was closed" });
            }
        }
        catch (OperationCanceledException)
        {
            if (_drainingJournal) _localInventory = null;
            _drainingJournal = false;
            _journalInitialized = false;
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _journalInitialized = false;
            _journalRetry = DateTimeOffset.UtcNow.AddMinutes(1);
            // Watcher coverage is still valid in this process. Never restore an
            // untracked interval after a restart or an incomplete journal replay.
            if (_drainingJournal || _journalScope is null && _journalIdentity is not null && _needsInventory)
                _localInventory = null;
            _drainingJournal = false;
            _journalScope = null;
            _manifest.InvalidateInventory();
            _scanReason = "Windows change history unavailable";
            System.Diagnostics.Trace.TraceInformation("Using live Windows notifications until the change journal is available.");
        }
    }

    private void CommitInventory(IEnumerable<string>? changed)
    {
        if (_journalScope is null) return;
        // A case-insensitive journal cannot represent both local spellings. Re-enumerate
        // before trusting either of them across a restart.
        if (_localInventory is not { } local || local.LocalAliases.Count > 0) { _manifest.InvalidateInventory(); return; }
        bool replace = _rebuiltInventory || changed is null || _restampInventory;
        if (!replace && changed is string[] { Length: 0 } && _inventoryWrites.Count == 0 && _outstanding.Count == 0) return;
        IEnumerable<string> paths = replace ? local.Directories.Concat(local.Files.Keys).Concat(local.BlockedPaths) : changed!.Concat(_inventoryWrites).Distinct(StringComparer.OrdinalIgnoreCase);
        _manifest.SaveInventory(_journalScope, replace, paths.Select(p => local.BlockedPaths.Contains(p) ?
            (p, (string?)"blocked", true) : local.Files.TryGetValue(p, out var f) ?
            (p, (string?)System.Text.Json.JsonSerializer.Serialize(f), true) : (p, (string?)null, local.Directories.Contains(p))), _outstanding);
        _restampInventory = false;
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
            if ((!_needsInventory || _invalidations == 0) && _dirty.Add(path) && _dirty.Count > WatcherCapacity)
            {
                FoldLargeBatches();
                if (_dirty.Count > WatcherCapacity)
                {
                    _scanReason = "Windows reported changes across too many separate locations";
                    _needsInventory = true;
                    _invalidations++;
                    _dirty.Clear();
                }
            }
        }
        Wake();
    }

    private const int WatcherCapacity = 8192;
    private const int SiblingBatchSize = 256;

    // Called with _changesGate held. A large copy under an existing directory
    // needs one verified branch listing, not thousands of provider lookups or
    // another walk of the entire root. Retain sparse paths and root-level files.
    private void FoldLargeBatches()
    {
        if (_dirty.Count < SiblingBatchSize) return;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _dirty)
        {
            var slash = path.LastIndexOf('/');
            if (slash < 1) continue;
            var folder = path[..slash];
            counts[folder] = counts.GetValueOrDefault(folder) + 1;
        }
        var folders = counts.Where(p => p.Value >= SiblingBatchSize).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (folders.Count == 0) return;
        _dirty.RemoveWhere(path => Ancestors(path).Any(folders.Contains));
        _dirty.UnionWith(folders);
    }

    private static bool ConnectorPathsExcluded(string path) => PathRules.IsExcluded(path, Array.Empty<string>());

    private void InvalidateInventory(string reason = "Windows notifications were interrupted")
    {
        lock (_changesGate) { _scanReason = reason; _needsInventory = true; _invalidations++; _dirty.Clear(); }
        Wake();
    }

}
