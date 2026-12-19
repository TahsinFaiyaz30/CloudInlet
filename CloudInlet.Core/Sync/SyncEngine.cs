using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Threading.Channels;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Core.Sync;

/// <summary>Queues local changes and reconciles them with the verified connector baseline.</summary>
public sealed partial class SyncEngine : IAsyncDisposable
{
    private readonly ICloudStore _cloud;
    private readonly IPlaceholderService _placeholders;
    private readonly SyncManifest _manifest;
    private readonly string _recoveryPath;
    private readonly Action<ActivityEvent> _activity;
    private readonly Action<SyncSnapshot> _status;
    private readonly Func<string?> _policy;
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _cycleCancellation;
    private FileSystemWatcher? _watcher;
    private HashSet<string>? _scannedDirectories;
    private readonly ConcurrentDictionary<string, byte> _removedDuringPass = new(StringComparer.OrdinalIgnoreCase);
    private static IEnumerable<string> Ancestors(string relative)
    {
        for (int end = relative.LastIndexOf('/'); end > 0; end = relative.LastIndexOf('/', end - 1))
            yield return relative[..end];
    }
    private bool WasRemovedDuringPass(string relative) => _removedDuringPass.ContainsKey(relative) || Ancestors(relative).Any(_removedDuringPass.ContainsKey);

    private int _folderRemovedDuringScan;
    private long _lastRemoval;
    private Task? _background;
    private volatile bool _refreshTrash = true;
    // The watcher and Windows journal may deliver the same removal on different cycles.
    // Keep only recent verified leaves. A new local or remote entry always takes precedence.
    private readonly HashSet<string> _removedLeaves = new(StringComparer.Ordinal);
    private AppSettings _settings;
    private volatile bool _paused;
    private DateTimeOffset _nextStagingCleanup;
    private DateTimeOffset? _resumeAt;
    private readonly object _stateGate = new();
    private HashSet<string>? _pendingDeletionReview;
    private HashSet<string>? _approvedDeletionReview;
    private HashSet<string> _localDeletions = new(StringComparer.Ordinal);
    private bool _keepApproved;
    private bool _trashReadThisCycle;
    private readonly object _progressGate = new();
    private readonly TransferTracker _transfers;
    private readonly string _rootName;
    private SyncSnapshot _snapshot = new(ClientState.Connecting, "Connecting to cloud storage");

    public SyncEngine(ICloudStore cloud, IPlaceholderService placeholders, SyncManifest manifest,
        AppSettings settings, string recoveryPath, Action<ActivityEvent> activity, Action<SyncSnapshot> status,
        Func<string?>? policy = null, string? rootDisplayName = null, ICloudChangeFeed? changeFeed = null)
    {
        _cloud = cloud; _placeholders = placeholders; _manifest = manifest; _settings = settings;
        _localOnly = manifest.KeptLocal().ToArray();
        if (manifest.TrashRequests(TrashScope(settings)).Count != 0) _trashDue = 0;
        _recoveryPath = recoveryPath; _activity = activity; _status = status; _policy = policy ?? (() => null);
        _changeFeed = cloud as ICloudChangeFeed ?? changeFeed;
        _rootName = rootDisplayName ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(settings.RootPath));
        _transfers = new(settings.RootPath, _rootName);
        foreach (var path in manifest.StoppedItems()) _stopped.TryAdd(path, 1);
        if (placeholders is ICloudTrashView view) view.SetTrashDeleteHandler(PurgeTrashItemAsync);
    }

    public void Start()
    {
        if (_background is not null) return;
        _watcher = new FileSystemWatcher(_settings.RootPath) { IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024 };
        _watcher.Changed += (_, e) => LocalMetadataChanged(e.FullPath);
        _watcher.Created += (_, e) => RecordPath(e.FullPath);
        _watcher.Deleted += (_, e) => LocalPathRemoved(e.FullPath);
        _watcher.Renamed += (_, e) =>
        {
            // Publish the two names as a single change. A consumer must never see a
            // deletion without the matching destination halfway through this event.
            lock (_changesGate)
            {
                var old = Path.GetRelativePath(_settings.RootPath, e.OldFullPath).Replace('\\', '/');
                var target = Path.GetRelativePath(_settings.RootPath, e.FullPath).Replace('\\', '/');
                if (Volatile.Read(ref _scannedDirectories)?.Contains(old) == true && !ConnectorPathsExcluded(target))
                    _renamedFolders[old] = target;
                LocalPathRemoved(e.OldFullPath);
                RecordPath(e.FullPath);
            }
        };
        _watcher.Error += (_, _) => { _journalInitialized = false; InvalidateInventory(); }; _watcher.EnableRaisingEvents = true;
        if(_changeFeed is not null) _feedTask=Task.Run(WatchCloudAsync);
        _background = Task.Run(BackgroundAsync);
        Wake();
    }

    private void LocalPathRemoved(string path)
    {
        var relative = Path.GetRelativePath(_settings.RootPath, path).Replace('\\', '/');
        Interlocked.Exchange(ref _lastRemoval, System.Diagnostics.Stopwatch.GetTimestamp());
        _removedDuringPass.TryAdd(relative, 0);
        var directory = Volatile.Read(ref _scannedDirectories)?.Contains(relative) == true;
        if (directory) Interlocked.Exchange(ref _folderRemovedDuringScan, 1);
        if (_transfers.DiscardRemovedUploads(relative, directory)) SetStatus(_snapshot);
        RecordPath(path);
    }

    public void Configure(AppSettings settings)
    {
        PathRules.ValidateSettings(settings);
        var treeChanged = FeedScope(_settings) != FeedScope(settings);
        lock (_stateGate)
        {
            var previous = _settings;
            _settings = settings;
            if (!treeChanged && previous.ReviewRemoteChanges == settings.ReviewRemoteChanges &&
                previous.PermanentlyDeleteCloudHistory == settings.PermanentlyDeleteCloudHistory)
            {
                Wake();
                return;
            }
            _approvedDeletionReview = null;
            _pendingDeletionReview = null;
            _reviewId = null;
            // An in-flight reconciliation owns a snapshot of the old preferences. Stop
            // it before it can infer deletions or transfer newly excluded items.
            try { _cycleCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (treeChanged)
        {
            _journalInitialized = false;
            _journalRetry = DateTimeOffset.MinValue;
            InvalidateInventory("Sync location or file rules changed");
        }
        else
        {
            Interlocked.Exchange(ref _retryRequested, 1);
            Wake();
        }
    }
    public bool IsPaused => _paused;
    public string RootPath => _settings.RootPath;
    private string[] _localOnly = [];
    public IReadOnlyList<string> LocalOnly => Volatile.Read(ref _localOnly);
    private static bool Held(IReadOnlySet<string> kept, string path) =>
        kept.Count != 0 && (kept.Contains(path) || kept.Contains(path + "/") || Ancestors(path).Any(p => kept.Contains(p + "/")));

    public async Task ResumeLocalBackupAsync(string relative, CancellationToken token = default)
    {
        await _cycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var kept = _manifest.KeptLocal();
            if (!kept.TryGetValue(relative, out var stored)) throw new IOException("This item is no longer local only.");
            kept.Remove(stored);
            _manifest.ReleaseLocal(stored);
            Volatile.Write(ref _localOnly, kept.ToArray());
            InvalidateInventory("Resuming backup for a local item");
        }
        finally { _cycleGate.Release(); }
        Wake();
    }
    public async Task WaitForCurrentCycleAsync(CancellationToken token)
    {
        await _cycleGate.WaitAsync(token).ConfigureAwait(false);
        _cycleGate.Release();
    }
    /// <summary>Read after QuiesceAsync when reviewing removal of verified local copies.</summary>
    public IReadOnlyDictionary<string, SyncEntry> ReadVerifiedEntries() => _manifest.ReadAll();
    /// <summary>Refresh measured activity without starting a scan or transfer.</summary>
    public void RefreshTransferStatus()
    {
        lock (_progressGate)
            if (_snapshot.ActiveTransfers > 0) SetStatus(_snapshot);
    }
    public async Task QuiesceAsync(CancellationToken cancellationToken = default)
    {
        Pause();
        await _cycleGate.WaitAsync(cancellationToken);
        _cycleGate.Release();
    }
    public void Pause(TimeSpan? duration = null)
    {
        lock (_stateGate)
        {
            _paused = true; _resumeAt = duration.HasValue ? DateTimeOffset.UtcNow + duration : null;
            try { _cycleCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }
        _transfers.Pause();
        SetStatus(_snapshot with { State = ClientState.Paused, Message = "Sync paused" });
    }
    public void Resume() { lock (_stateGate) { _paused = false; _resumeAt = null; } Wake(); }
    public sealed record DeletionReview(IReadOnlySet<string> Versions, string Description)
    {
        public Guid? ActionId { get; init; }
        public IReadOnlySet<string> LocalDeletions { get; init; } = new HashSet<string>();
    }
    private Guid? _reviewId;
    private string _reviewDescription = "";
    public DeletionReview? CaptureDeletionReview()
    {
        lock (_stateGate) return _pendingDeletionReview is { } paths ? new(new HashSet<string>(paths, StringComparer.Ordinal), _reviewDescription) { ActionId = _reviewId, LocalDeletions = new HashSet<string>(_localDeletions, StringComparer.Ordinal) } : null;
    }

    public void ApproveDeletions(DeletionReview? reviewed = null, bool keepLocal = false)
    {
        lock (_stateGate)
        {
            if (reviewed is not null && (_pendingDeletionReview?.SetEquals(reviewed.Versions) != true ||
                reviewed.ActionId is not null && reviewed.ActionId != _reviewId))
                throw new IOException("The files awaiting deletion changed. Review them again.");
            if (keepLocal && (reviewed is null || !_localDeletions.SetEquals(reviewed.LocalDeletions)))
                throw new IOException("The local copies changed. Review them again.");
            _keepApproved = keepLocal;
            _approvedDeletionReview = _pendingDeletionReview is null ? null : new(_pendingDeletionReview, StringComparer.Ordinal);
        }
        Wake();
    }
    private void Wake()
    {
        if (_lifetime.IsCancellationRequested) return;
        lock (_changesGate)
            if (_backgroundListing is { IsCancellationRequested: false } listing)
                _ = listing.CancelAsync();
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (Exception error) when (error is SemaphoreFullException or ObjectDisposedException) { }
    }

    // Touched only inside the cycle gate. A startup reconciliation verifies folder status again.
    private readonly HashSet<string> _deferredFolderStatus = new(StringComparer.OrdinalIgnoreCase);
    private bool _verifyAllFolderStatus = true;
    private long _nextFolderStatusTicks = long.MaxValue;

    private async Task MarkVerifiedDirectoryAsync(AppSettings settings, string folder, CancellationToken ct)
    {
        var full = PathRules.FullPath(settings.RootPath, folder);
        try
        {
            if (Directory.Exists(full)) await _placeholders.MarkDirectoryInSyncAsync(full, ct);
            if (_deferredFolderStatus.Remove(folder) && !_outstanding.Contains(folder))
                ResolveIssue(folder);
        }
        catch (Exception ex) when (IsUnavailableScanError(ex))
        {
            var firstFailure = _deferredFolderStatus.Add(folder);
            if (firstFailure && !SharingViolation(ex) && (ex.HResult & 0xffff) != 802 &&
                ex is not System.ComponentModel.Win32Exception { NativeErrorCode: 802 })
                Record(ActivityKind.Error, folder, "Windows could not update this folder's Explorer status. CloudInlet will retry. " + FileSystemError.Describe(ex));
            Interlocked.CompareExchange(ref _nextFolderStatusTicks, DateTime.UtcNow.AddSeconds(15).Ticks, long.MaxValue);
        }
    }

    private async Task RetryFolderStatusAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _nextFolderStatusTicks)) return;
        foreach (var folder in _deferredFolderStatus.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            lock (_changesGate)
                if (_needsInventory || _dirty.Count != 0) break;
            if (_localInventory is { } local && local.Directories.Contains(folder) && !local.IsUnavailable(folder) &&
                !PathRules.IsExcluded(folder, _settings, true))
                await MarkVerifiedDirectoryAsync(_settings, folder, ct);
            else if (_deferredFolderStatus.Remove(folder) && !_outstanding.Contains(folder))
                ResolveIssue(folder);
        }
        Interlocked.Exchange(ref _nextFolderStatusTicks, _deferredFolderStatus.Count == 0 ? long.MaxValue : DateTime.UtcNow.AddSeconds(30).Ticks);
    }

    private async Task BackgroundAsync()
    {
        try
        {
            if (_changeFeed is not null)
                await Task.WhenAny(_initialFeed.Task, Task.Delay(TimeSpan.FromSeconds(2), _lifetime.Token));
            while (!_lifetime.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                var due = _nextRemoteCheck;
                if (_snapshot.State == ClientState.Paused)
                    due = _resumeAt ?? now.AddSeconds(Math.Min(30, _settings.PollSeconds));
                else
                {
                    if (_nextRetry < due || _retryCycle) due = _nextRetry;
                    var trashDue = Interlocked.Read(ref _trashDue);
                    if (!_retryCycle && trashDue < due.UtcTicks) due = new DateTimeOffset(trashDue, TimeSpan.Zero);
                    var folderRetry = Interlocked.Read(ref _nextFolderStatusTicks);
                    if (!_retryCycle && folderRetry < due.UtcTicks) due = new DateTimeOffset(folderRetry, TimeSpan.Zero);
                }
                var untilPoll = due - now;
                var delay = untilPoll > TimeSpan.Zero ? untilPoll : TimeSpan.Zero;
                if (await _wake.WaitAsync(delay, _lifetime.Token))
                {
                    await Task.Delay(150, _lifetime.Token);
                    // Explorer may emit thousands of child notifications before
                    // the folder itself disappears. Coalesce the burst while
                    // bounding the delay for unrelated edits on a busy volume.
                    for (int i = 0; i < 16 && System.Diagnostics.Stopwatch.GetElapsedTime(
                        Interlocked.Read(ref _lastRemoval)) < TimeSpan.FromMilliseconds(300); i++)
                        await Task.Delay(150, _lifetime.Token);
                }
                await RunCycleAsync(true, _lifetime.Token);

            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    public Task SyncNowAsync(CancellationToken cancellationToken = default) => RunCycleAsync(false, cancellationToken);

    public Task RefreshPathsAsync(IEnumerable<string> relativePaths, CancellationToken ct = default)
    {
        var paths = relativePaths.Select(PathRules.ValidateRelative).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return paths.Length == 0 ? Task.CompletedTask : RunCycleAsync(true, ct, paths);
    }

    private async Task RunCycleAsync(bool background, CancellationToken cancellationToken, string[]? refresh = null)
    {
        // A manual sync can start on the WinUI dispatcher. Even an immediately
        // available gate must hand off directory and database work to a worker.
        await _cycleGate.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            lock (_stateGate)
                if (_paused && _resumeAt is not null && DateTimeOffset.UtcNow >= _resumeAt) { _paused = false; _resumeAt = null; }
            var policy = _policy();
            if (_paused || policy is not null)
            {
                SetStatus(_snapshot with { State = ClientState.Paused, Message = policy ?? "Sync paused" }); return;
            }
            using var cycle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            lock (_stateGate) _cycleCancellation = cycle;
            _rebuiltInventory = false; _inventoryWrites.Clear();
            if (_watcher is { EnableRaisingEvents: false } watcher)
            {
                CheckRoot(_settings);
                watcher.EnableRaisingEvents = true;
                InvalidateInventory("Windows change notifications restarted");
            }
            var recovery = Interlocked.Exchange(ref _recoverFeed, 0) != 0;
            if (recovery) _nextRemoteCheck = DateTimeOffset.MinValue;
            await ReadLocalJournalAsync(cycle.Token);
            if (Interlocked.Read(ref _trashDue) <= DateTime.UtcNow.Ticks || !background)
                await ReplayTrashRequestsAsync(_settings, cycle.Token);
            CloudChangeBatch? batch;
            string[]? changes = null;
            lock (_changesGate)
            {
                if (_batchScope is not null && _batchScope != FeedScope(_settings))
                    ReleaseCloudBatch();
                batch = _feedBatch;
                if (refresh is not null) _dirty.UnionWith(refresh);
                if (background && !_needsInventory && _localInventory is not null)
                {
                    FoldLargeBatches();
                    changes = _dirty.ToArray();
                }
                if (!background) _scanReason = "Requested full check";
                _needsInventory = false;
                _dirty.Clear();
            }
            var requested = Interlocked.Exchange(ref _retryRequested, 0) != 0;
            var retry = refresh is not null || requested || _nextRetry <= DateTimeOffset.UtcNow;
            bool approving;
            lock (_stateGate) approving = _approvedDeletionReview is not null;
            try
            {
                if (requested) Interlocked.Exchange(ref _nextFolderStatusTicks, DateTime.UtcNow.Ticks);
                var spelling = new LocalPathSpelling(_settings.RootPath);
                if (changes is { Length: > 0 }) changes = spelling.ResolveChanges(changes, cycle.Token);
                if (changes is null) _removedLeaves.Clear();
                else if (changes.Length > 0 && !retry && !approving && !_retryCycle && _removedLeaves.Count > 0)
                {
                    var original = changes;
                    changes = changes.Where(p => !_removedLeaves.Contains(p) || _outstanding.Contains(p) ||
                        _localInventory!.Files.ContainsKey(p) || _localInventory.Directories.Contains(p) ||
                        _cloudIndex?.ContainsKey(_settings.Prefix + p) != false ||
                        !IsAbsent(PathRules.FullPath(_settings.RootPath, p))).ToArray();
                    if (changes.Length == 0) CommitInventory(original);
                }
                if (batch is null && changes is not null && _nextRemoteCheck > DateTimeOffset.UtcNow &&
                    !retry && !_retryCycle && !approving)
                {
                    if (changes.Length > 0 && await SyncChangedFilesAsync(changes, cycle.Token)) return;
                    if (changes.Length == 0 && _snapshot.State is ClientState.UpToDate or ClientState.Attention or ClientState.Syncing)
                    {
                        await RetryFolderStatusAsync(cycle.Token);
                        if (_refreshTrash) await RefreshTrashAsync(_settings, cycle.Token);
                        return;
                    }
                }
                CheckRoot(_settings);
                var settings = _settings;
                var scope = FeedScope(settings);
                if (_indexScope != scope)
                {
                    _cloudIndex = null;
                    _nextRemoteCheck = DateTimeOffset.MinValue;
                    _indexScope = scope;
                }
                var checkpoint = batch is not null ? _manifest.ChangeCheckpoint(scope) : null;
                var now = DateTimeOffset.UtcNow;
                var starting = _cloudIndex is null;
                bool cachedRestart = starting && batch is { Reset: false, CoversExternalChanges: true } &&
                    checkpoint is not null && changes is not null && checkpoint.Value.Checked.AddHours(6) > now;
                if (cachedRestart)
                {
                    _cloudIndex = new(_manifest.ReadAll().Values.Select(f => f.Remote).Concat(_manifest.ReadDirectories().Values.Select(f => f.Remote))
                        .ToDictionary(f => f.Key, StringComparer.Ordinal), StringComparer.Ordinal);
                    _lastAudit = checkpoint!.Value.Checked;
                }
                bool incremental = background && changes is not null && _cloudIndex is not null &&
                    !(requested && _localInventory?.Conflicts.Any == true) && _lastAudit.AddHours(6) > now &&
                    batch is not { Reset: true } && (_nextRemoteCheck > now || cachedRestart);
                var changedKeys = new HashSet<string>(StringComparer.Ordinal);
                if (incremental)
                {
                    foreach (var key in (batch?.Keys ?? []).Distinct(StringComparer.Ordinal))
                    {
                        if (!key.StartsWith(settings.Prefix, StringComparison.Ordinal)) continue;
                        if (key[settings.Prefix.Length..].Split('/').Contains(".cloudinlet", StringComparer.OrdinalIgnoreCase))
                        {
                            _refreshTrash = true;
                            continue;
                        }
                        var current = await FindCurrentAsync(settings.BucketId, key, cycle.Token);
                        if (current is null)
                        {
                            if (_cloudIndex!.TryRemove(key, out _)) changedKeys.Add(key);
                        }
                        else
                        {
                            if (!_cloudIndex!.TryGetValue(key, out var prior) || current.FileId != prior.FileId) changedKeys.Add(key);
                            _cloudIndex[key] = current;
                        }
                    }
                }
                else
                {
                    // A complete listing is an independent cloud audit. It never forces a PC walk.
                    var idle = background && !recovery && batch is null && changes is { Length: 0 } &&
                        !retry && !_retryCycle && !approving && _cloudIndex is not null &&
                        _lastAudit.AddHours(6) > now && now >= _allowListingYield;
                    var cloud = idle ? await ReadIdleListingAsync(settings, cycle.Token)
                        : await ReadCloudInventoryAsync(settings, cycle.Token);
                    if (cloud is null)
                    {
                        // Serve the queued save first, then retry the audit. Bound
                        // preemption so continuous edits cannot starve remote checks.
                        _nextRemoteCheck = DateTimeOffset.UtcNow.AddSeconds(2);
                        _allowListingYield = DateTimeOffset.UtcNow.AddSeconds(30);
                        Wake();
                        return;
                    }
                    var next = new ConcurrentDictionary<string, CloudObject>(StringComparer.Ordinal);
                    foreach (var item in cloud)
                    {
                        if (!next.TryAdd(item.Key, item)) throw new InvalidDataException("The connector returned duplicate storage keys.");
                        if (_cloudIndex is not null && (!_cloudIndex.TryGetValue(item.Key, out var old) || old.FileId != item.FileId))
                            changedKeys.Add(item.Key);
                    }
                    if (_cloudIndex is not null)
                        foreach (var key in _cloudIndex.Keys)
                            if (!next.ContainsKey(key)) changedKeys.Add(key);
                    _lastAudit = DateTimeOffset.UtcNow;
                    _cloudIndex = next;
                }

                // Duplicate or self-generated notifications can advance the cursor without
                // rebuilding the tree, rewriting folder marks or disturbing a pending review.
                var reconcile = changes is not { Length: 0 } || changedKeys.Count > 0 || retry || approving ||
                    _retryCycle || cachedRestart || _snapshot.State is ClientState.Paused or ClientState.Connecting || !incremental && (_snapshot.State != ClientState.UpToDate || batch is { Reset: true });
                _trashReadThisCycle = false;
                SyncSnapshot? completed = null;
                if (reconcile)
                {
                    if (changes is not null && _outstanding.Count > 0)
                        changes = changes.Union(_outstanding, StringComparer.OrdinalIgnoreCase).ToArray();
                    var saved = _manifest.ReadRemovals(TrashScope(settings));
                    if (changes is not null)
                    {
                        if (saved.Count != 0)
                            changes = changes.Union(saved.Values.Select(i => i.Folder ?? i.Path), StringComparer.OrdinalIgnoreCase).ToArray();
                        changes = IncludeRemovedParents(settings, changes);
                        if (saved.Count > 0 || _outstanding.Count > 0)
                            changes = spelling.ResolveChanges(changes, cycle.Token);
                    }
                    if (incremental && changes is { Length: > 0 })
                        await RefreshCloudPathsAsync(settings, changes, cycle.Token);
                    HashSet<string>? affected = null;
                    if (changes is not null && !cachedRestart && !_retryCycle && !_unrepresentableCloudKeys &&
                        _snapshot.State != ClientState.Connecting && batch is not { Reset: true })
                    {
                        affected = new(changes, StringComparer.OrdinalIgnoreCase);
                        foreach (var key in changedKeys)
                        {
                            var path = key.TrimEnd('/');
                            if (path.StartsWith(settings.Prefix, StringComparison.Ordinal) && path.Length > settings.Prefix.Length)
                                affected.Add(path[settings.Prefix.Length..]);
                        }
                    }
                    var replacements = saved.Count == 0 ? ExistingFilesOnly(settings, affected, changedKeys, changes) : null;
                    completed = await ReconcileAsync(cycle.Token, changes, affected, replacements, saved, starting);
                    cycle.Token.ThrowIfCancellationRequested();
                    CommitInventory(changes);
                    _retryCycle = false;
                    ClearResolvedActions();
                    if (_deferredFolderStatus.Count > 0) await RetryFolderStatusAsync(cycle.Token);
                }
                if (batch is not null)
                {
                    // Pending operations are committed first. On a crash before this write
                    // the same hints are replayed and verified again.
                    _manifest.SaveChangeCheckpoint(scope, batch.Cursor, _unrepresentableCloudKeys ||
                        _localInventory?.Conflicts.Any == true ? DateTimeOffset.UnixEpoch : _lastAudit);
                    ReleaseCloudBatch();
                }
                if (completed is not null) SetStatus(completed);
                // Refresh once per batch. Ordinary file edits do not enumerate Trash.
                if (_refreshTrash || !_trashReadThisCycle && (!incremental || batch is not null))
                    await RefreshTrashAsync(settings, cycle.Token);
                if (!incremental)
                    _quietPolls = !reconcile ? Math.Min(5, _quietPolls + 1) : 0;
                if (_feedHealthy) _nextRemoteCheck = _lastAudit.AddHours(6);
                else if (!incremental || _nextRemoteCheck <= now)
                    _nextRemoteCheck = DateTimeOffset.UtcNow.AddSeconds(Math.Max(settings.PollSeconds, Math.Min(900, settings.PollSeconds * (1 << _quietPolls))));
            }
            catch
            {
                // A provider timeout is not a gap in Windows tracking. Replay the
                // uncommitted paths, including writes we made before interruption.
                if (changes is null || _rebuiltInventory)
                {
                    _localInventory = null;
                    _scanReason = "Previous inventory interrupted";
                }
                else
                {
                    lock (_changesGate)
                    {
                        _dirty.UnionWith(changes);
                        _dirty.UnionWith(_inventoryWrites);
                    }
                }
                _retryCycle = true;
                ScheduleRetry();
                throw;
            }
        }
        catch (OperationCanceledException) when (_paused || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
            _cycleCancellation?.IsCancellationRequested == true) { }
        catch (Exception exception)
        {
            if (!_retryCycle || _nextRetry <= DateTimeOffset.UtcNow)
            {
                _retryCycle = true;
                ScheduleRetry();
            }
            var offline = exception is HttpRequestException;
            SetStatus(_snapshot with { State = offline ? ClientState.Offline : ClientState.Attention,
                Message = offline ? "Connection unavailable. Changes will retry automatically." : exception.Message });
            Record(ActivityKind.Error, "", offline ? "Storage connection unavailable; retry scheduled." : exception.Message);
        }
        finally { lock (_stateGate) _cycleCancellation = null; _cycleGate.Release(); }
    }

    private async Task<SyncSnapshot> ReconcileAsync(CancellationToken ct, string[]? changes, HashSet<string>? affected,
        Dictionary<string, SyncEntry>? replacements, Dictionary<string, RemovalIntent> saved, bool starting)
    {
        var kept = _manifest.KeptLocal();
        bool Relevant(string path) => !Held(kept, path) && (affected is null || affected.Contains(path) || Ancestors(path).Any(affected.Contains));
        var settings = _settings;
        if (!Directory.Exists(settings.RootPath)) throw new IOException("The sync folder is unavailable. No deletions were sent to cloud storage.");
        if (DateTimeOffset.UtcNow >= _nextStagingCleanup)
        {
            await Task.Run(() => DownloadStaging.CleanupAbandoned(settings.RootPath, ct), ct);
            _nextStagingCleanup = DateTimeOffset.UtcNow.AddDays(1);
        }
        _transfers.Reset();
        var before = _snapshot;
        SetStatus(before with { State = ClientState.Syncing, Pending = 0,
            Message = replacements is null ? "Checking for changes" : "Syncing changed files" });
        long localBefore = 0;
        if (replacements is not null)
        {
            foreach (var path in replacements.Keys)
                if (_localInventory!.Files[path] is { Hydrated: true } file) localBefore += file.Size;
            changes = replacements.Keys.ToArray();
            _inventoryWrites.UnionWith(changes);
        }
        var registrationRecovery = _manifest.ReadRegistrationRecovery();
        var priorFiles = _localInventory?.Files;
        Dictionary<string, LocalFile>? interrupted = null;
        if (starting && saved.Count == 0 && changes is { Length: > 0 } && priorFiles is not null)
        {
            var branches = changes.Where(p => _localInventory!.Directories.Contains(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (branches.Count != 0) interrupted = priorFiles.Where(f => Ancestors(f.Key).Any(branches.Contains))
                .ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
        }
        _removedDuringPass.Clear();
        Interlocked.Exchange(ref _folderRemovedDuringScan, 0);
        if (_localInventory is { Conflicts.Any: true } priorInventory)
        {
            // A rename of one alias can release an entire protected subtree.
            affected?.UnionWith(priorInventory.Conflicts.AffectedPaths);
        }
        var localSnapshot = await Task.Run(() => RefreshLocalInventory(settings, changes, ct), ct);
        var conflicts = new NameConflicts();
        foreach (var (path, reason) in localSnapshot.LocalAliases) conflicts.Hold(path, reason);
        // A rename, lock or directory replacement can race the provider event.
        if (replacements is not null)
        {
            var missingFiles = replacements.Keys.Where(path => !localSnapshot.Files.ContainsKey(path)).ToArray();
            // A verified leaf removal can use the same indexed manifest lookup as a save.
            // Preserve the complete denominator for bulk review and the hierarchy for
            // removed folders, conflicting cloud versions and inaccessible branches.
            if (missingFiles.Length >= 10 ||
                replacements.Keys.Any(path => localSnapshot.IsUnavailable(path) || localSnapshot.Directories.Contains(path)) ||
                missingFiles.Any(path => registrationRecovery.Contains("F:" + path) ||
                    _cloudIndex![replacements[path].Remote.Key].FileId != replacements[path].Remote.FileId ||
                    Ancestors(path).Any(parent => !Directory.Exists(PathRules.FullPath(settings.RootPath, parent)))))
                replacements = null;
        }
        var baseline = replacements ?? _manifest.ReadAll();
        IReadOnlyDictionary<string, SyncDirectoryEntry> directoryBaseline = replacements is null
            ? _manifest.ReadDirectories() : new Dictionary<string, SyncDirectoryEntry>();
        if (replacements is null && changes is null && localSnapshot.LocalAliases.Count == 0)
            _manifest.RefreshLocalSpelling(localSnapshot.Files.Keys, localSnapshot.Directories, baseline, directoryBaseline);
        IEnumerable<CloudObject> cloudInventory = replacements is null
            ? _cloudIndex!.Values : replacements.Values.Select(item => _cloudIndex![item.Remote.Key]);
        if (replacements is null)
            Volatile.Write(ref _scannedDirectories, new HashSet<string>(localSnapshot.Directories, StringComparer.OrdinalIgnoreCase));
        var scanIssues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void ReportScanIssues(LocalSnapshot snapshot)
        {
            foreach (var issue in snapshot.Issues)
                if (scanIssues.Add(issue.Key)) Record(ActivityKind.Error, issue.Key, issue.Value);
        }
        ReportScanIssues(localSnapshot);
        var local = replacements is null ? localSnapshot.Files :
            replacements.Keys.Where(localSnapshot.Files.ContainsKey)
                .ToDictionary(p => p, p => localSnapshot.Files[p], StringComparer.OrdinalIgnoreCase);
        var remote = new Dictionary<string, CloudObject>(StringComparer.OrdinalIgnoreCase);
        var remoteDirectories = new Dictionary<string, CloudObject>(StringComparer.OrdinalIgnoreCase);
        var invalid = 0;
        var unresolved = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        _unrepresentableCloudKeys = false;
        if (replacements is null) SetStatus(_snapshot with { Message = "Checking cloud storage" });
        foreach (var file in cloudInventory)
        {
            if (file.Action != "upload" || file.Key == settings.Prefix) continue;
            var directory = file.Key.EndsWith('/');
            string relative;
            try { relative = PathRules.FromKey(directory ? file.Key[..^1] : file.Key, settings.Prefix); }
            catch (InvalidDataException error) { invalid++; _unrepresentableCloudKeys = true; Record(ActivityKind.Error, file.Key, error.Message); continue; }
            if (PathRules.IsExcluded(relative, settings, isDirectory: directory)) continue;
            if (localSnapshot.IsBlocked(relative)) continue;
            conflicts.AddRemote(directory ? remoteDirectories : remote, relative, file, directory, settings.Prefix);
        }
        // A paged listing can miss a key that another writer changed during the scan.
        // Resolve missing baselines before planning deletions so review includes the actual
        // current version, even when the file or folder has also disappeared from the PC.
        var missing = baseline.Values.Where(e => Relevant(e.RelativePath) && remote.GetValueOrDefault(e.RelativePath)?.Key != e.Remote.Key)
            .Select(e => (e.RelativePath, e.Remote.Key, Directory: false))
            .Concat(directoryBaseline.Values.Where(e => Relevant(e.RelativePath) && remoteDirectories.GetValueOrDefault(e.RelativePath)?.Key != e.Remote.Key)
                .Select(e => (e.RelativePath, e.Remote.Key, Directory: true)));
        async Task<(CloudObject? File, Exception? Error)> ConfirmAsync(string key)
        {
            try { return (await FindCurrentAsync(settings.BucketId, key, ct).ConfigureAwait(false), null); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { return (null, error); }
        }
        // Fetch independent versions in bounded windows. Apply them in stable
        // order so case conflicts and inaccessible parents keep their protections.
        var checks = missing.Where(e => !PathRules.IsExcluded(e.RelativePath, settings, isDirectory: e.Directory) &&
            !localSnapshot.IsBlocked(e.RelativePath) && !conflicts.Issues.ContainsKey(e.RelativePath)).ToArray();
        foreach (var window in checks.Chunk(Math.Clamp(TransferLimits.For(settings).Downloads, 1, 16)))
        {
            ct.ThrowIfCancellationRequested();
            var answers = await Task.WhenAll(window.Select(item => ConfirmAsync(item.Key)));
            for (var i = 0; i < window.Length; i++)
            {
                var (relative, key, directory) = window[i];
                if (localSnapshot.IsBlocked(relative) || conflicts.Issues.ContainsKey(relative)) continue;
                try
                {
                    if (answers[i].Error is { } failure) throw failure;
                    if (answers[i].File is not { } current) continue;
                    if (!current.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Storage returned a different path when checking the previous version.");
                    conflicts.AddRemote(directory ? remoteDirectories : remote,
                        PathRules.FromKey(directory ? current.Key[..^1] : current.Key, settings.Prefix), current, directory, settings.Prefix);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    localSnapshot.Block(relative);
                    unresolved.TryAdd(relative, 0);
                    invalid++;
                    Record(ActivityKind.Error, relative, error.Message);
                }
            }
        }
        conflicts.CheckHierarchy(localSnapshot, remote, remoteDirectories);
        if (conflicts.Any)
        {
            if (_cloud is ICloudMoveStore && _placeholders is IMovePlaceholderService placeholders)
            {
                foreach (var (target, disk) in local)
                {
                    if (!disk.IsPlaceholder || baseline.ContainsKey(target)) continue;
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var origin = placeholders.ReadMoveIdentity(PathRules.FullPath(settings.RootPath, target));
                        if (origin is null || origin.IsTrashPlaceholder || !origin.Key.StartsWith(settings.Prefix, StringComparison.Ordinal)) continue;
                        var source = PathRules.FromKey(origin.Key, settings.Prefix);
                        if (baseline.TryGetValue(source, out var previous) && previous.Remote.FileId == origin.FileId &&
                            previous.Remote.Key == origin.Key && (!local.ContainsKey(source) || conflicts.Protects(source)))
                            conflicts.ProtectMove(source, target);
                    }
                    catch (Exception error) when (IsUnavailableScanError(error))
                    {
                        localSnapshot.Block(target, error);
                        ReportScanIssues(localSnapshot);
                    }
                }
            }
            conflicts.RemoveProtected(remote, remoteDirectories);
        }
        localSnapshot.Conflicts = conflicts;
        // Exempt only the exact version already queued on this root. Never
        // infer permission for a sibling or a new upload from a missing folder.
        // Keep the persistent recovery guard until reconciliation commits.
        if (registrationRecovery.Count != 0 &&
            (_watcher is null || _placeholders is not ILocalChangeJournal || _journalIdentity is not null))
        {
            foreach (var intent in saved.Values)
            {
                if (!registrationRecovery.Contains(intent.Item) || local.ContainsKey(intent.Path) ||
                    localSnapshot.Directories.Contains(intent.Path) || localSnapshot.IsUnavailable(intent.Path) ||
                    PathRules.IsExcluded(intent.Path, settings, intent.Directory)) continue;
                var head = (intent.Directory ? remoteDirectories : remote).GetValueOrDefault(intent.Path);
                if (head is not null && intent.Matches(head, settings.PermanentlyDeleteCloudHistory))
                    registrationRecovery.Remove(intent.Item);
            }
        }
        foreach (var (path, description) in conflicts.Issues) Record(ActivityKind.Error, path, description);
        // Missing paths are deletion candidates only inside successfully inspected portions
        // of both snapshots. Unavailable subtrees retain their last verified cloud baseline.
        var deletions = baseline.Keys.Where(p => Relevant(p) && !PathRules.IsExcluded(p, settings) && !localSnapshot.IsUnavailable(p) &&
            !(registrationRecovery.Contains("F:" + p) && !local.ContainsKey(p) && remote.ContainsKey(p)) &&
            (!local.ContainsKey(p) || !remote.ContainsKey(p))).Select(p => "F:" + p)
            .Concat(directoryBaseline.Keys.Where(p => Relevant(p) && !PathRules.IsExcluded(p, settings, isDirectory: true) && !localSnapshot.IsUnavailable(p) &&
                !(registrationRecovery.Contains("D:" + p) && !localSnapshot.Directories.Contains(p) && remoteDirectories.ContainsKey(p)) &&
                (!localSnapshot.Directories.Contains(p) || !remoteDirectories.ContainsKey(p))).Select(p => "D:" + p)).ToList();
        // Resolve version-bearing Explorer destinations before counting destructive
        // changes. A whole-folder rename is not a mass deletion. Hold unreadable
        // identities for review instead of retiring a possible source.
        var moveCandidates = new List<MoveCandidate>();
        var handledMoves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var moveSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (replacements is null && _cloud is ICloudMoveStore && _placeholders is IMovePlaceholderService native)
        {
            var unreadable = false;
            foreach (var (target, disk) in local)
            {
                if (!disk.IsPlaceholder || baseline.ContainsKey(target) || Held(kept, target) ||
                    PathRules.IsExcluded(target, settings) || localSnapshot.IsUnavailable(target)) continue;
                ct.ThrowIfCancellationRequested();
                try
                {
                    var identity = native.ReadMoveIdentity(PathRules.FullPath(settings.RootPath, target));
                    if (identity is null) continue;
                    if (identity.IsTrashPlaceholder)
                    {
                        if (Relevant(target))
                            moveCandidates.Add(new(target, new(target, identity, disk.Size, disk.WriteUtc), disk, ActivityKind.Restore));
                        continue;
                    }
                    if (!identity.Key.StartsWith(settings.Prefix, StringComparison.Ordinal)) continue;
                    var source = PathRules.FromKey(identity.Key, settings.Prefix);
                    if (source.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                        !baseline.TryGetValue(source, out var old) || old.Remote.FileId != identity.FileId ||
                        old.Remote.Key != identity.Key || old.NativeMarkPending || Held(kept, source) ||
                        PathRules.IsExcluded(source, settings) || localSnapshot.IsUnavailable(source) ||
                        registrationRecovery.Contains("F:" + source) || !(Relevant(source) || Relevant(target))) continue;
                    var copy = !IsAbsent(PathRules.FullPath(settings.RootPath, source));
                    if (!copy) moveSources.Add(source);
                    moveCandidates.Add(new(target, old, disk, copy ? ActivityKind.Copy : ActivityKind.Move));
                }
                catch (Exception e) when (IsUnavailableScanError(e))
                {
                    unreadable = true;
                    handledMoves.Add(target);
                    unresolved.TryAdd(target, 0);
                    invalid++;
                    Record(ActivityKind.Error, target, e.Message);
                }
            }
            if (unreadable)
            {
                // A failed identity read must not turn a possible move into a delete.
                // Unrelated backup work can continue during the next metadata check.
                foreach (var item in deletions)
                {
                    var path = item[2..];
                    if (local.ContainsKey(path) || localSnapshot.Directories.Contains(path)) continue;
                    localSnapshot.Block(path);
                    unresolved.TryAdd(path, 0);
                }
            }
            foreach (var source in moveSources)
            {
                if (local.Remove(source)) _inventoryWrites.Add(source);
                handledMoves.Add(source);
            }
        }
        // Only live remote objects can be removed from storage. Absent
        // cloud versions must never turn a local decision into remote approval.
        // A cloud change must be reviewed before it restores a locally deleted file or subtree.
        // Infer a removed subtree from a previously verified entry, outside registration recovery.
        var missingFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TrackMissingAncestors(string path)
        {
            foreach (var folder in Ancestors(path))
            {
                if (localSnapshot.Directories.Contains(folder) || !missingFolders.Add(folder)) break;
            }
        }
        foreach (var p in deletions)
        {
            var path = p[2..];
            if (p[0] == 'D' && !localSnapshot.Directories.Contains(path)) missingFolders.Add(path);
            if (!local.ContainsKey(path) && !localSnapshot.Directories.Contains(path)) TrackMissingAncestors(path);
        }
        string? MissingRoot(string path) => missingFolders.Count == 0 ? null :
            Ancestors(path).Prepend(path).LastOrDefault(missingFolders.Contains);
        if (replacements is null)
            IdentifyMovedFolders(moveCandidates, missingFolders, localSnapshot, settings, directoryBaseline,
                registrationRecovery, kept, Relevant);
        var folderMoves = moveCandidates.Where(m => m.Marker).Select(m => m.Old.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        deletions.RemoveAll(item => item[0] == 'F' ? moveSources.Contains(item[2..]) : folderMoves.Contains(item[2..]));
        var outbound = deletions.Count(p => p[0] == 'F' ? remote.ContainsKey(p[2..]) : remoteDirectories.ContainsKey(p[2..]));
        var policyChanged = deletions.Any(item => saved.TryGetValue(item, out var plan) &&
            plan.Permanent != settings.PermanentlyDeleteCloudHistory);
        var massDelete = policyChanged || outbound >= 10 && outbound > (baseline.Count + directoryBaseline.Count) / 4;
        var residuals = remote.Where(it => Relevant(it.Key) && !moveSources.Contains(it.Key) && !local.ContainsKey(it.Key) && !registrationRecovery.Contains("F:" + it.Key) &&
            (baseline.TryGetValue(it.Key, out var prior) ? prior.Remote.FileId != it.Value.FileId :
                Ancestors(it.Key).Any(missingFolders.Contains)))
            .Concat(remoteDirectories.Where(it => Relevant(it.Key) && !folderMoves.Contains(it.Key) && !localSnapshot.Directories.Contains(it.Key) && !registrationRecovery.Contains("D:" + it.Key) &&
            (!directoryBaseline.TryGetValue(it.Key, out var prior) || prior.Remote.FileId != it.Value.FileId) &&
            (missingFolders.Contains(it.Key) || Ancestors(it.Key).Any(missingFolders.Contains)))).ToArray();
        var review = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in deletions)
        {
            var key = item[2..];
            var version = item[0] == 'D' ? remoteDirectories.GetValueOrDefault(key)?.FileId : remote.GetValueOrDefault(key)?.FileId;
            if (version is not null) review.Add(item + "\0" + version);
        }
        foreach (var (path, file) in residuals)
            review.Add((file.Key.EndsWith('/') ? "D:" : "F:") + path + "\0" + file.FileId);
        // A kept path is an explicit local-only decision. Keep it out of
        // both synchronization directions until the owner opts back in.
        var origins = new Dictionary<string, TrashOrigin>(StringComparer.OrdinalIgnoreCase);
        if (deletions.Any(p => local.ContainsKey(p[2..]) || localSnapshot.Directories.Contains(p[2..])) &&
            _cloud.ListTrashAsync(settings.BucketId, settings.Prefix, ct) is { } receipts)
        {
            async IAsyncEnumerable<(string Path, CloudObject File)> Inspect()
            {
                await foreach (var item in VisibleTrashAsync(receipts, settings, ct))
                {
                    var name = item.Path.TrimEnd('/');
                    var prior = item.Path.EndsWith('/') ? directoryBaseline.GetValueOrDefault(name)?.Remote : baseline.GetValueOrDefault(name)?.Remote;
                    if (item.File.TrashOrigin is { } origin && prior?.FileId == origin.Version &&
                        !remote.ContainsKey(name) && !remoteDirectories.ContainsKey(name) &&
                        (origin.Folder is null || name.StartsWith(origin.Folder + "/", StringComparison.Ordinal) ||
                         item.Path.EndsWith('/') && name == origin.Folder))
                        origins[name] = origin;
                    yield return item;
                }
            }
            try
            {
                if (_placeholders is ICloudTrashView view) await view.RefreshTrashAsync(Inspect(), ct);
                else await foreach (var _ in Inspect()) { }
                _trashReadThisCycle = true;
                _refreshTrash = false;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _refreshTrash = true;
                ScheduleTrashRetry();
                System.Diagnostics.Trace.TraceWarning("Trash metadata unavailable (0x{0:X8}).", e.HResult);
            }
        }
        var inbound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.ReviewRemoteChanges)
        {
            foreach (var (path, previous) in baseline)
                if (Relevant(path) && local.TryGetValue(path, out var disk) && (disk.Hydrated || disk.HasLocalChanges || remote.ContainsKey(path)) &&
                    !PathRules.IsExcluded(path,settings) && !localSnapshot.IsUnavailable(path) &&
                    previous.Remote.FileId != remote.GetValueOrDefault(path)?.FileId)
                    inbound.Add("F:" + path);
            foreach (var marker in directoryBaseline.Keys)
                if (Relevant(marker) && localSnapshot.Directories.Contains(marker) && !remoteDirectories.ContainsKey(marker) &&
                    !PathRules.IsExcluded(marker, settings, isDirectory: true) && !localSnapshot.IsUnavailable(marker) &&
                    !remote.ContainsKey(marker))
                    inbound.Add("D:" + marker);
            foreach (var item in inbound)
                review.Add(item + "\0" + (remote.GetValueOrDefault(item[2..])?.FileId ?? "<absent>"));
        }
        if (!massDelete && residuals.Length == 0 && inbound.Count > 0)
            review.RemoveWhere(item => !inbound.Contains(item[..item.IndexOf('\0')]));
        var needsReview = massDelete || residuals.Length > 0 || inbound.Count > 0;
        // A restart may finish an already approved batch, but approval cannot
        // cover a new child, a different version, a different root or a purge.
        bool StillApproved(string item)
        {
            var path = item[2..];
            var file = (item[0] == 'D' ? remoteDirectories : remote).GetValueOrDefault(path);
            return saved.TryGetValue(item, out var plan) && plan.Approved && plan.Folder == MissingRoot(path) &&
                file is not null && plan.Matches(file, settings.PermanentlyDeleteCloudHistory);
        }
        var resuming = needsReview && inbound.Count == 0 && review.Count != 0 &&
            review.All(key => StillApproved(key[..key.IndexOf('\0')]));

        // A deleted cloud version cannot be deleted a second time. Tie the
        // decision to the exact previous version and the local copy reviewed.
        var localDeletions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in baseline.Keys)
        {
            if (!local.TryGetValue(path, out var disk) || !disk.Hydrated || remote.ContainsKey(path) ||
                !review.Remove("F:" + path + "\0<absent>")) continue;
            var key = $"F:{path}\0<absent>\0{baseline[path].Remote.FileId}\0{disk.Size}\0{disk.WriteUtc.UtcTicks}\0{origins.GetValueOrDefault(path)?.Folder}";
            localDeletions.Add(key);
            review.Add(key);
        }
        foreach (var item in inbound.Where(item => item.StartsWith("D:", StringComparison.Ordinal)))
        {
            var path = item[2..];
            var key = $"{item}\0<absent>\0{directoryBaseline[path].Remote.FileId}\0{origins.GetValueOrDefault(path)?.Folder ?? path}";
            review.Remove(item + "\0<absent>");
            review.Add(key);
            localDeletions.Add(key);
        }
        bool approved, keepApproved;
        Guid? newReview = null;
        lock (_stateGate)
        {
            approved = resuming || _approvedDeletionReview?.SetEquals(review) == true && _localDeletions.SetEquals(localDeletions);
            keepApproved = approved && _keepApproved;
            _keepApproved = false;
            _localDeletions = localDeletions;
            if (!needsReview || approved) _reviewId = null;
            else if (_reviewId is null || _pendingDeletionReview?.SetEquals(review) != true)
                newReview = _reviewId = Guid.NewGuid();
            _pendingDeletionReview = needsReview && !approved ? review : null;
            if (needsReview)
            {
                var label = inbound.Count > 0 ? $"{inbound.Count:N0} remote {(inbound.Count == 1 ? "file change is" : "file changes are")} waiting for permission to update this PC." : residuals.Length > 0 ? $"{residuals.Length:N0} current cloud items are new or changed at paths removed from this PC. {(settings.PermanentlyDeleteCloudHistory ? "Approval permanently deletes their cloud history." : "Approval removes these versions from cloud files using your current recovery settings.")}" : policyChanged ?
                    (settings.PermanentlyDeleteCloudHistory ? "Your deletion setting changed. Approval permanently deletes these cloud versions and skips Trash." :
                        "Your deletion setting changed. Review these items before moving them to cloud Trash.") :
                    "Changes apply to the other side of sync.";
                _reviewDescription = settings.RootPath + " — " + label + Environment.NewLine +
                    string.Join(Environment.NewLine, residuals.Select(r => r.Key).Concat(deletions.Select(d => d[2..])).Concat(inbound.Select(d => d[2..])).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
            }
            _approvedDeletionReview = null;
        }
        if (newReview.HasValue)
            RecordReview(review, newReview.Value, localDeletions.SetEquals(review));
        if (approved && !resuming) Record(ActivityKind.Information, "", $"Approved {review.Count:N0} pending {(review.Count == 1 ? "change" : "changes")} for this sync folder.");
        var waitingForReview = needsReview && !approved;
        var deferred = waitingForReview
            ? (inbound.Count > 0 && !massDelete && residuals.Length == 0 ? inbound : review.Select(item => item[..item.IndexOf('\0')])).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingFolders = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        void HoldFolder(string p) { pendingFolders.TryAdd(p, 0); foreach (var ancestor in Ancestors(p)) pendingFolders.TryAdd(ancestor, 0); }
        void PendingPath(string p) { unresolved.TryAdd(p, 0); HoldFolder(p); }
        foreach (var p in deferred) HoldFolder(p[2..]);
        var errors = invalid + scanIssues.Count + conflicts.Issues.Count;
        var busyFiles = 0;
        // A newly created file inside a deleted folder must not recreate the
        // folder remotely while its owner is deciding what to do with it.
        var pendingRoots = localDeletions.Select(key => key[(key.LastIndexOf('\0') + 1)..])
            .Where(p => p.Length > 0).Select(p => p + "/").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (pendingRoots.Count > 0 && (waitingForReview || keepApproved))
        {
            foreach (var p in localSnapshot.Directories.Where(p => Held(pendingRoots, p))) deferred.Add("D:" + p);
            foreach (var p in local.Keys.Where(p => Held(pendingRoots, p) && !baseline.ContainsKey(p))) deferred.Add("F:" + p);
        }
        if (moveCandidates.Count != 0)
            errors += await ApplyExplorerMovesAsync(settings, moveCandidates, localSnapshot, remote,
                remoteDirectories, handledMoves, deferred, PendingPath, ct);
        // Finish resolving both sides of Explorer moves before admitting any source
        // as a deletion. Never infer a new operation from the checkpoint alone.
        var removals = new Dictionary<string, (CloudObject File, string? Folder)>(StringComparer.OrdinalIgnoreCase);
        void PlanRemoval(string item, CloudObject file)
        {
            var path = item[2..];
            if (deferred.Contains(item) || registrationRecovery.Contains(item) || handledMoves.Contains(path) ||
                local.ContainsKey(path) || localSnapshot.Directories.Contains(path) || localSnapshot.IsUnavailable(path) ||
                PathRules.IsExcluded(path, settings, item[0] == 'D')) return;
            removals[item] = (file, MissingRoot(path));
        }
        if (approved) foreach (var (path, file) in residuals)
            PlanRemoval((file.Key.EndsWith('/') ? "D:" : "F:") + path, file);
        foreach (var item in deletions)
        {
            var path = item[2..];
            var marker = item[0] == 'D';
            var current = (marker ? remoteDirectories : remote).GetValueOrDefault(path);
            var previous = marker ? directoryBaseline.GetValueOrDefault(path)?.Remote : baseline.GetValueOrDefault(path)?.Remote;
            if (current is not null && current.FileId == previous?.FileId) PlanRemoval(item, current);
        }
        if (removals.Count != 0 || saved.Count != 0)
        {
            var priorGroups = await RecoverTrashGroupsAsync(settings, removals, saved, baseline, directoryBaseline,
                interrupted, remote, remoteDirectories, ct);
            errors += await ApplyRemovalsAsync(settings, removals, saved, priorGroups, approved, remote, remoteDirectories,
                deferred, PendingPath, ct);
        }
        var newlyKept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in localDeletions.Where(key => key.StartsWith("D:", StringComparison.Ordinal)))
        {
            var relative = ReviewPath(entry);
            var folder = entry[(entry.LastIndexOf('\0') + 1)..];
            if (keepApproved)
            {
                _manifest.RemoveDirectory(relative, folder + "/");
                newlyKept.Add(folder + "/");
            }
            else if (approved)
                removedParents.UnionWith(Ancestors(relative).Where(p => p.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)));
        }
        var approvedLocal = approved ? localDeletions.Select(ReviewPath).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var uploads = new List<string>();
        var downloads = new List<RemoteChange>();
        if (replacements is null) SetStatus(_snapshot with { Message = "Comparing local and cloud files" });
        foreach (var relative in local.Keys.Concat(remote.Keys).Concat(baseline.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (_stopped.ContainsKey(relative) && !handledMoves.Contains(relative) && !removals.ContainsKey("F:" + relative) && Relevant(relative))
            {
                errors++;
                PendingPath(relative);
                Record(ActivityKind.Error, relative, StoppedMessage);
                continue;
            }
            if (handledMoves.Contains(relative) || removals.ContainsKey("F:" + relative) || !Relevant(relative) || deferred.Contains("F:" + relative) || PathRules.IsExcluded(relative, settings) || localSnapshot.IsUnavailable(relative)) continue;
            local.TryGetValue(relative, out var disk);
            remote.TryGetValue(relative, out var cloud);
            baseline.TryGetValue(relative, out var last);
            try
            {
                var path = PathRules.FullPath(settings.RootPath, relative);
                if (disk is not null && registrationRecovery.Contains("F:" + relative))
                    _manifest.CompleteRegistrationRecovery(relative);
                if (cloud is null)
                {
                    if (last is null && disk is not null) { uploads.Add(relative); continue; }
                    if (last is null) continue;
                    if (disk is not null)
                    {
                        var reviewedLocal = approvedLocal.Contains(relative);
                        if ((reviewedLocal && keepApproved) || !await TryMoveUnchangedFileToRecoveryAsync(path, relative, last, ct))
                        {
                            if (reviewedLocal)
                            {
                                // Never silently undo a Web deletion by re-uploading an edited copy.
                                if (!ReadLocal(path).Hydrated) throw new IOException("The local copy is no longer available.");
                                if (_placeholders is ILocalCopyPreserver preserver) preserver.KeepLocal(path);
                                var hold = origins.GetValueOrDefault(relative)?.Folder is { } folder
                                    ? folder + "/" : relative;
                                _manifest.Remove(relative, hold);
                                newlyKept.Add(hold);
                                _cloudIndex?.TryRemove(last.Remote.Key, out _);
                                Record(ActivityKind.Information, relative, keepApproved ?
                                    "Kept on this PC only. Resume from Folder backup to sync again." :
                                    "The file changed locally. Kept on this PC only.");
                            }
                            else uploads.Add(relative);
                            continue;
                        }
                        if (origins.TryGetValue(relative, out var receipt))
                        {
                            if (receipt.Folder is { } deletedRoot)
                                removedParents.UnionWith(Ancestors(relative).Where(p => p.Equals(deletedRoot, StringComparison.OrdinalIgnoreCase) ||
                                    p.StartsWith(deletedRoot + "/", StringComparison.OrdinalIgnoreCase)));
                        }
                        Record(ActivityKind.Delete, relative, "Moved to Recovery after confirming the file was removed from cloud storage.");
                    }
                    _manifest.Remove(relative);
                    _cloudIndex?.TryRemove(last.Remote.Key, out _);
                    continue;
                }
                if (disk is null)
                {
                    if (last is not null && cloud.FileId == last.Remote.FileId && !registrationRecovery.Contains("F:" + relative))
                    {
                        // Already planned above, or protected by a concurrent local change.
                        Wake();
                    }
                    else downloads.Add(new(relative, cloud, null));
                    continue;
                }
                if (last is null)
                {
                    // Matching bytes recover an already completed upload even if its baseline was lost.
                    if (disk.Hydrated && await TryAdoptRemoteAsync(relative, path, cloud, settings, ct)) continue;
                    downloads.Add(new(relative, cloud, disk, ReviewLocalEdit: disk.Hydrated || disk.HasLocalChanges));
                    continue;
                }
                var changed = IsLocallyChanged(disk, last);
                if (cloud.FileId != last.Remote.FileId)
                {
                    if (changed && disk.Hydrated && await TryAdoptRemoteAsync(relative, path, cloud, settings, ct)) continue;
                    downloads.Add(new(relative, cloud, disk, last.Remote, ReviewLocalEdit: changed));
                }
                else if (last.NativeMarkPending)
                {
                    // A completed, independently verified upload must not become a new B2
                    // version merely because Explorer metadata could not be committed.
                    if (!await TryFinishPendingNativeMarkAsync(last, settings, ct)) uploads.Add(relative);
                }
                else if (changed)
                {
                    // A dirty Windows flag on otherwise identical data just needs a native mark.
                    if (!disk.Hydrated || disk.Size != last.LocalSize || disk.WriteUtc != last.LocalWriteUtc ||
                        !await TryFinishPendingNativeMarkAsync(last, settings, ct)) uploads.Add(relative);
                }
                else if (!settings.FilesOnDemand && !disk.Hydrated)
                    await _placeholders.SetPinAsync(path, PinMode.AlwaysAvailable, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                PendingPath(relative);
                errors++;
                if (NativeDownloadCancelled(error) && !ct.IsCancellationRequested)
                {
                    _transfers.Discard(relative, ActivityKind.Upload);
                    Record(ActivityKind.Error, relative, Stopped(relative).Message);
                    continue;
                }
                _transfers.Phase(relative, ActivityKind.Upload, TransferPhase.Retrying);
                if (SharingViolation(error)) { errors--; busyFiles++; RecordWaiting(relative); } else Record(ActivityKind.Error, relative, error.Message);
            }
        }

        uploads = uploads.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var scheduledUploads = uploads.Select(relative => (Relative: relative,
            Size: local.TryGetValue(relative, out var planned) ? planned.Size :
                File.Exists(PathRules.FullPath(settings.RootPath, relative)) ? new FileInfo(PathRules.FullPath(settings.RootPath, relative)).Length : 0L)).ToArray();
        _transfers.Queue(scheduledUploads.Select(item => (item.Relative, ActivityKind.Upload, item.Size)));
        _transfers.Queue(downloads.Where(item => item.ReviewLocalEdit || !settings.FilesOnDemand ||
            item.Observed is { IsPlaceholder: false }).Select(item => (item.Relative, ActivityKind.Download, item.File.Size)));
        var remaining = uploads.Count + downloads.Count;
        if (remaining > 0 || replacements is null)
            SetStatus(_snapshot with { Pending = remaining, Message = remaining == 0 ? "Checking folder changes" : $"Syncing {remaining} files" });
        var limits = TransferLimits.For(settings);
        void FinishTransfer(string relative, ActivityKind kind, Exception? error = null)
        {
            lock (_progressGate)
            {
                if (error is not null && !ct.IsCancellationRequested && NativeDownloadCancelled(error))
                    error = Stopped(relative);
                if (error is not null) PendingPath(relative);
                if (error is not null && kind == ActivityKind.Upload && (error is FileNotFoundException or DirectoryNotFoundException ||
                    WasRemovedDuringPass(relative)) && IsAbsent(PathRules.FullPath(settings.RootPath, relative)))
                {
                    _transfers.DiscardRemovedUploads(relative, false);
                    error = null;
                    Wake();
                }
                else if (error is null) _transfers.Complete(relative, kind);
                else if (_stopped.ContainsKey(relative))
                {
                    Interlocked.Increment(ref errors);
                    _transfers.Discard(relative, kind);
                }
                else if (SharingViolation(error)) { Interlocked.Increment(ref busyFiles); _transfers.Phase(relative, kind, TransferPhase.Retrying); RecordWaiting(relative); error = null; }
                else { Interlocked.Increment(ref errors); _transfers.Phase(relative, kind, TransferPhase.Retrying); }
                var left = Interlocked.Decrement(ref remaining);
                SetStatus(_snapshot with { Pending = Math.Max(0, left) });
            }
            if (error is not null) Record(ActivityKind.Error, relative, error.Message);
        }
        var preservedEdits = new ConcurrentQueue<(string Relative, long Size)>();
        await Task.WhenAll(
            UploadPipelineAsync(scheduledUploads, settings, limits.Uploads, FinishTransfer, ct, remote),
            DownloadPipelineAsync(downloads, settings, limits.Downloads, FinishTransfer, preservedEdits.Enqueue, ct));
        if (!preservedEdits.IsEmpty)
        {
            var copies = preservedEdits.ToArray();
            remaining = copies.Length;
            _transfers.Queue(copies.Select(item => (item.Relative, ActivityKind.Upload, item.Size)));
            SetStatus(_snapshot with { Pending = remaining, Message = "Backing up preserved local edits" });
            await UploadPipelineAsync(copies, settings, limits.Uploads, FinishTransfer, ct);
        }
        kept.UnionWith(newlyKept);
        Volatile.Write(ref _localOnly, kept.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        // A conflict copy creates a new name and needs the ordinary hierarchy pass.
        if (preservedEdits.Count > 0) replacements = null;
        var final = replacements is null ? _manifest.ReadAll() :
            replacements.Keys.SelectMany(p => _manifest.ReadAll(p)).ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase);
        if (replacements is null)
            errors += await ReconcileDirectoriesAsync(localSnapshot, remoteDirectories, directoryBaseline, remote.Keys.Concat(kept).Concat(deferred.Select(p => p[2..])), removedParents, kept, deferred, settings, PendingPath, affected, ct);
        // Recheck the paths we changed for disk usage. The watcher owns changes that arrived during this pass.
        var touched = scheduledUploads.Select(x => x.Relative).Concat(downloads.Select(x => x.Relative))
            .Concat(preservedEdits.Select(x => x.Relative)).Concat(local.Keys.Where(p => !final.ContainsKey(p))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach(var dir in downloads.SelectMany(item=>Ancestors(item.Relative)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!localSnapshot.Directories.Contains(dir) && Directory.Exists(PathRules.FullPath(settings.RootPath,dir)))
            {localSnapshot.Directories.Add(dir);_inventoryWrites.Add(dir);}
        _inventoryWrites.UnionWith(touched);
        foreach (var path in touched)
            RefreshFileMetadata(localSnapshot, settings, path);
        var previousIssues = scanIssues.Count;
        ReportScanIssues(localSnapshot);
        errors += scanIssues.Count - previousIssues;
        if (invalid == 0)
        {
            var folders = replacements is null ? new HashSet<string>(localSnapshot.Directories, StringComparer.OrdinalIgnoreCase)
                : replacements.Keys.SelectMany(Ancestors).ToHashSet(StringComparer.OrdinalIgnoreCase);
            folders.UnionWith(remoteDirectories.Keys);
            foreach (var file in final.Keys) folders.UnionWith(Ancestors(file));
            IEnumerable<string>? touchedFolders=affected ?? (changes is {Length:>0} ? changes.ToHashSet(StringComparer.OrdinalIgnoreCase) : null);
            var candidates = touchedFolders is null ? folders : touchedFolders.Concat(_inventoryWrites).SelectMany(p => Ancestors(p).Prepend(p)).Where(folders.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (touchedFolders is null || _verifyAllFolderStatus || _rebuiltInventory)
            {
                _verifyAllFolderStatus = false;
                _deferredFolderStatus.RemoveWhere(folder => !folders.Contains(folder));
                candidates = folders;
            }
            foreach (var folder in candidates.OrderByDescending(p => p.Length))
            {
                ct.ThrowIfCancellationRequested();
                if (Held(kept, folder) || pendingFolders.ContainsKey(folder) || localSnapshot.IsUnavailable(folder) || PathRules.IsExcluded(folder, settings, true) || WasRemovedDuringPass(folder))
                {
                    _deferredFolderStatus.Remove(folder);
                    continue;
                }
                await MarkVerifiedDirectoryAsync(settings, folder, ct);
            }
        }
        foreach (var path in scanIssues) unresolved.TryAdd(path, 0);
        var pending = new HashSet<string>(unresolved.Keys, StringComparer.OrdinalIgnoreCase);
        if (pending.Any(path => !_stopped.ContainsKey(path))) ScheduleRetry();
        else { _nextRetry = DateTimeOffset.MaxValue; _retryAttempts = 0; }
        if (waitingForReview)
        {
            pending.UnionWith(review.Select(ReviewPath));
            if (residuals.Length > 0) pending.UnionWith(missingFolders);
        }
        _outstanding = pending;
        _localInventory = localSnapshot;
        var fileCount = final.Count;
        var cloudBytes = final.Values.Sum(f => f.Remote.Size);
        long localBytes;
        if (replacements is null) localBytes = localSnapshot.Files.Values.Where(f => f.Hydrated).Sum(f => f.Size);
        else
        {
            fileCount += before.FileCount - replacements.Count;
            cloudBytes += before.CloudBytes - replacements.Values.Sum(f => f.Remote.Size);
            localBytes = before.LocalBytes - localBefore;
            foreach (var path in replacements.Keys)
                if (localSnapshot.Files.GetValueOrDefault(path) is { Hydrated: true } file) localBytes += file.Size;
        }
        return new(errors == 0 && !waitingForReview ? (busyFiles > 0 ? ClientState.Syncing : ClientState.UpToDate) : ClientState.Attention,
            waitingForReview ? $"Review required: {review.Count:N0} pending {(review.Count == 1 ? "change" : "changes")}." :
            pending.Any(_stopped.ContainsKey) ? "Sync stopped for selected items. Choose Retry in Activity to continue." :
            conflicts.Any && errors == conflicts.Issues.Count ?
                $"Backup continues. {conflicts.Issues.Count:N0} {(conflicts.Issues.Count == 1 ? "name conflict needs" : "name conflicts need")} review in Activity." :
            busyFiles > 0 && errors == 0 ? $"Waiting for {busyFiles:N0} open file(s). Changes will retry automatically." : errors == 0 ? "Your files are up to date" : scanIssues.Count > 0
                ? $"{errors} {(errors == 1 ? "item needs" : "items need")} attention. Check unavailable paths in Activity."
                : $"{errors} {(errors == 1 ? "item needs" : "items need")} attention. Failed changes will retry.",
            waitingForReview ? review.Count : busyFiles, fileCount, cloudBytes, localBytes, LastSync: DateTimeOffset.UtcNow);
    }

    private void RefreshFileMetadata(LocalSnapshot snapshot, AppSettings settings, string relative)
    {
        try
        {
            var path = PathRules.FullPath(settings.RootPath, relative);
            if (IsAbsent(path)) { snapshot.Files.Remove(relative); return; }
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.Directory)) return;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) && !_placeholders.IsPlaceholder(path))
                throw new IOException("The path is a linked file.");
            var metadata = ReadLocal(path);
            // Indexer assignment keeps the first spelling of an OrdinalIgnoreCase key.
            snapshot.Files.Remove(relative);
            snapshot.Files.Add(relative, metadata);
        }
        catch (Exception error) when (IsUnavailableScanError(error)) { snapshot.Block(relative, error); }
    }

    private LocalSnapshot RefreshLocalInventory(AppSettings settings, string[]? changed, CancellationToken ct)
    {
        var snapshot = _localInventory;
        if (snapshot is null || changed is null || snapshot.LocalAliases.Count > 0)
            return ScanLocal(settings, ct, "Checking local files");
        CheckRoot(settings);
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in changed.OrderBy(p => p.Length))
        {
            ct.ThrowIfCancellationRequested();
            if (Ancestors(relative).Any(inspected.Contains)) continue;
            // Retry just the inaccessible branch. Retain protection for all other paths.
            if (Ancestors(relative).Any(snapshot.BlockedPaths.Contains)) continue;
            string path;
            try { path = PathRules.FullPath(settings.RootPath, relative); }
            catch (Exception error) when (IsUnavailableScanError(error))
            {
                snapshot.Block(relative, error);
                continue;
            }
            var wasBlocked = snapshot.BlockedPaths.Contains(relative);
            bool directory = Directory.Exists(path);
            if (PathRules.IsExcluded(relative, settings, directory)) continue;
            if (directory || snapshot.Directories.Contains(relative) || wasBlocked || snapshot.IsBlocked(relative))
            {
                try
                {
                    if (wasBlocked && directory && new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint)
                        && VerifiedTreeCopy.IsProtectedCompatibilityJunction(path)) continue;
                    if (!directory && !File.Exists(path) && !IsAbsent(path))
                        throw new IOException("Windows could not inspect this item.");
                }
                catch (Exception error) when (IsUnavailableScanError(error)) { snapshot.Block(relative, error); continue; }
                bool Within(string p) => p.Equals(relative, StringComparison.OrdinalIgnoreCase) || p.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase);
                snapshot.ClearBlocks(Within, _inventoryWrites);
                foreach (var p in snapshot.Files.Keys.Where(Within).ToArray()) { snapshot.Files.Remove(p); _inventoryWrites.Add(p); }
                foreach (var p in snapshot.Directories.Where(Within).ToArray()) { snapshot.Directories.Remove(p); _inventoryWrites.Add(p); }
                if (directory)
                {
                    var branch = ScanLocal(settings, ct, "Checking changed folder", relative);
                    foreach (var entry in branch.Files) snapshot.Files.Add(entry.Key, entry.Value);
                    snapshot.Directories.UnionWith(branch.Directories);
                    foreach (var p in branch.BlockedPaths) snapshot.Block(p);
                    foreach (var issue in branch.Issues) snapshot.Issues.TryAdd(issue.Key, issue.Value);
                    foreach (var alias in branch.LocalAliases) snapshot.LocalAliases.TryAdd(alias.Key, alias.Value);
                    _inventoryWrites.UnionWith(branch.Files.Keys.Concat(branch.Directories).Concat(branch.BlockedPaths));
                }
                inspected.Add(relative);
            }
            if (!directory) RefreshFileMetadata(snapshot, settings, relative);
        }
        return snapshot;
    }

    // A watcher save with a matching cloud baseline can go directly to the normal verified upload path.
    // Structural changes and conflicts return to the common reconciliation and bulk deletion review.
    private async Task<bool> SyncChangedFilesAsync(string[] changes, CancellationToken ct)
    {
        var settings = _settings;
        var previous = _snapshot;
        if (LocalOnly.Count > 0)
        {
            var held = _manifest.KeptLocal();
            if (changes.Any(p => Held(held, p))) return false;
        }
        if (_localInventory is not { } snapshot || changes.Length > 64 ||
            previous.State != ClientState.UpToDate && _outstanding.Count == 0 && !snapshot.Conflicts.Any ||
            changes.Any(p => _stopped.ContainsKey(p) || _outstanding.Contains(p) || Ancestors(p).Any(_outstanding.Contains))) return false;
        CheckRoot(settings);
        var uploads = new List<(string Relative, long Size)>();
        long cloudDelta = 0;
        int added = 0;
        foreach (var relative in changes)
        {
            if (PathRules.IsExcluded(relative, settings)) continue;
            LocalFile disk;
            try
            {
                var path = PathRules.FullPath(settings.RootPath, relative);
                if (snapshot.IsUnavailable(relative) || snapshot.Directories.Contains(relative) ||
                    !File.Exists(path) || new FileInfo(path).LinkTarget is not null ||
                    Ancestors(relative).Any(dir => !snapshot.Directories.Contains(dir) || new DirectoryInfo(PathRules.FullPath(settings.RootPath, dir)).LinkTarget is not null)) return false;
                disk = ReadLocal(path);
            }
            catch (Exception error) when (IsUnavailableScanError(error)) { return false; }
            var prior = _manifest.ReadAll(relative).GetValueOrDefault(relative);
            if (prior is null)
            {
                if (snapshot.Files.ContainsKey(relative) || disk.IsPlaceholder || !disk.Hydrated || Ancestors(relative).Any(dir => !snapshot.Directories.Contains(dir) || PathRules.IsExcluded(dir, settings, true)) ||
                    await FindCurrentAsync(settings.BucketId, settings.Prefix + relative, ct) is not null) return false;
                uploads.Add((relative, disk.Size)); cloudDelta += disk.Size; added++;
                continue;
            }
            if (prior.NativeMarkPending || prior.Remote.Key != settings.Prefix + relative) return false;
            if (!disk.Hydrated)
            {
                if (!disk.IsPlaceholder || disk.HasLocalChanges || disk.Size != prior.Remote.Size) return false;
                continue;
            }
            if (IsLocallyChanged(disk, prior))
            {
                if ((await FindCurrentAsync(settings.BucketId, settings.Prefix + relative, ct))?.FileId != prior.Remote.FileId) return false;
                if (disk.Size == prior.LocalSize && disk.WriteUtc == prior.LocalWriteUtc &&
                    await TryFinishPendingNativeMarkAsync(prior, settings, ct)) continue;
                uploads.Add((relative, disk.Size));
                cloudDelta += disk.Size - prior.Remote.Size;
            }
        }
        if (uploads.Count > 0)
        {
            _transfers.Reset();
            _transfers.Queue(uploads.Select(x => (x.Relative, ActivityKind.Upload, x.Size)));
            SetStatus(_snapshot with {State = ClientState.Syncing, Pending = uploads.Count, Message = "Syncing changed files"});
            Exception? failure = null;
            await UploadPipelineAsync(uploads, settings, TransferLimits.For(settings).Uploads, (path,kind,error) => {
                if (error is null) _transfers.Complete(path,kind);
                else
                {
                    if (!ct.IsCancellationRequested && NativeDownloadCancelled(error)) error = Stopped(path);
                    Interlocked.CompareExchange(ref failure,error,null);
                }
            },ct);
            if (failure is not null) return false;
        }
        long delta = 0;
        foreach (var relative in changes.Where(p => !PathRules.IsExcluded(p, settings)))
        {
            if (snapshot.Files.TryGetValue(relative,out var old) && old.Hydrated) delta -= old.Size;
            RefreshFileMetadata(snapshot,settings,relative);
            if (snapshot.Files.TryGetValue(relative,out var fresh) && fresh.Hydrated) delta += fresh.Size;
        }
        if (changes.Any(snapshot.IsUnavailable)) return false;
        foreach (var folder in changes.SelectMany(Ancestors).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(p => p.Length))
            if (!snapshot.IsUnavailable(folder) && snapshot.Directories.Contains(folder))
                await MarkVerifiedDirectoryAsync(settings, folder, ct);
        ct.ThrowIfCancellationRequested();
        CommitInventory(changes);
        if (uploads.Count > 0 || delta != 0) SetStatus(previous with
        {
            FileCount = previous.FileCount + added, LocalBytes = previous.LocalBytes + delta,
            CloudBytes = previous.CloudBytes + cloudDelta, LastSync = DateTimeOffset.UtcNow
        });
        return true;
    }

    private static void CheckRoot(AppSettings settings)
    {
        if (!Directory.Exists(settings.RootPath)) throw new IOException("The sync folder is unavailable. No deletions were sent to cloud storage.");
        for (var ancestor = Path.GetFullPath(settings.RootPath); ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            if (new DirectoryInfo(ancestor).LinkTarget is not null)
                throw new IOException("The sync folder or a parent folder is linked. Choose its actual location; no deletions were sent to B2.");
    }

    private LocalSnapshot ScanLocal(AppSettings settings, CancellationToken ct, string phase, string? subtree = null)
    {
        // A linked root or ancestor cannot be treated as a partial scan: it could redirect
        // every later write outside this backup, so stop before consulting cloud deletions.
        if (subtree is null) _rebuiltInventory = true;
        CheckRoot(settings);
        var snapshot = new LocalSnapshot();
        long inspectedFiles = 0, inspectedFolders = 0, reportedAt = 0;
        void ReportProgress(bool force = false)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!force && System.Diagnostics.Stopwatch.GetElapsedTime(reportedAt, now) < TimeSpan.FromMilliseconds(500)) return;
            reportedAt = now;
            SetStatus(_snapshot with { Pending = 0,
                Message = $"{phase}: {inspectedFiles:N0} {(inspectedFiles == 1 ? "file" : "files")}, " +
                    $"{inspectedFolders:N0} {(inspectedFolders == 1 ? "folder" : "folders")} checked" +
                    (subtree is null ? " · " + _scanReason : "") });
        }
        ReportProgress(force: true);
        var directories = new Stack<string>();
        var siblings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var start = subtree is null ? settings.RootPath : PathRules.FullPath(settings.RootPath, subtree);
        if (subtree is not null) snapshot.Directories.Add(subtree);
        directories.Push(start);
        while (directories.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            var directoryRelative = Path.GetRelativePath(settings.RootPath, directory).Replace('\\', '/');
            if (directoryRelative != "." && snapshot.IsUnavailable(directoryRelative)) continue;
            inspectedFolders++;
            ReportProgress();
            try
            {
                // Recheck a queued folder before traversing it; a rename can replace it
                // with a link between discovery and enumeration.
                if (new DirectoryInfo(directory).LinkTarget is not null)
                    throw new IOException("Linked folders are not followed. Choose the folder's actual location for backup.");
                siblings.Clear();
                foreach (var child in Directory.EnumerateFileSystemEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(settings.RootPath, child).Replace('\\', '/');
                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(child);
                        if (PathRules.IsExcluded(relative, settings, isDirectory: (attributes & FileAttributes.Directory) != 0)) continue;
                        if (!siblings.Add(relative))
                        {
                            siblings.TryGetValue(relative, out var first);
                            snapshot.Block(relative);
                            snapshot.LocalAliases.TryAdd(relative, $"“{first}” and “{relative}” use the same Windows name. Both were kept. Rename one on this PC, then choose Retry.");
                            continue;
                        }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                if (VerifiedTreeCopy.IsProtectedCompatibilityJunction(child))
                                {
                                    // Windows keeps these protected legacy aliases alongside
                                    // the actual folder. Never follow or reconcile their targets.
                                    snapshot.Block(relative); continue;
                                }
                                if (new DirectoryInfo(child).LinkTarget is not null)
                                    throw new IOException("Linked folders are not followed. Choose the folder's actual location for backup.");
                            }
                            PathRules.ValidateRelative(relative);
                        }
                        else
                        {
                            var placeholder = _placeholders.IsPlaceholder(child);
                            if ((attributes & FileAttributes.ReparsePoint) != 0 && !placeholder)
                                throw new IOException("Linked files are not followed. Back up the file from its actual location.");
                            PathRules.ValidateRelative(relative);
                            snapshot.Files.Add(relative, ReadLocal(child));
                            inspectedFiles++;
                            ReportProgress();
                            continue;
                        }
                    }
                    catch (Exception error) when (IsUnavailableScanError(error))
                    {
                        snapshot.Block(relative, error); continue;
                    }
                    snapshot.Directories.Add(relative);
                    directories.Push(child);
                }
            }
            catch (Exception error) when (IsUnavailableScanError(error))
            {
                if (directoryRelative == ".")
                    throw new IOException("The sync folder could not be scanned. No deletions were sent to cloud storage. " + FileSystemError.Describe(error), error);
                // Enumeration may fail after yielding some entries. Protect the whole
                // folder, including those entries, rather than infer anything from a prefix.
                snapshot.Block(directoryRelative, error);
            }
        }
        snapshot.RemoveUnavailableEntries();
        ReportProgress(force: true);
        return snapshot;
    }

    private static bool IsAbsent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static bool IsUnavailableScanError(Exception error) => error is IOException or UnauthorizedAccessException or
        System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException;

    private async Task PurgeTrashItemAsync(string relative, CloudObject item, CancellationToken request)
    {
        if (!item.IsTrashPlaceholder || item.Action != "upload" || string.IsNullOrWhiteSpace(item.FileId))
            throw new InvalidDataException("Select a cloud Trash file.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(request, _lifetime.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(45));
        using var control = new CloudOperationControl(stop.Token, canPause: false);
        var token = control.Token;
        var settings = _settings;
        var path = ".cloudinlet/" + relative;
        if (!await _cycleGate.WaitAsync(0, token).ConfigureAwait(false))
        {
            QueueTrashRequest(settings, path, item);
            return;
        }
        var prior = _snapshot;
        try
        {
            if (TrashScope(_settings) != TrashScope(settings)) throw new IOException("The backup location changed.");
            if (_paused || _policy() is not null)
            {
                QueueTrashRequest(settings, path, item);
                return;
            }
            var progress = new CloudDeletionProgress(CloudDeletionStage.DeletingVersions, TotalVersions: 1);
            SetStatus(prior with
            {
                State = ClientState.Syncing, Message = "Deleting from cloud Trash", Deletion = progress,
                DeletionItem = CloudDeletion.Item("trash:" + item.FileId, _rootName, settings.RootPath,
                    path, "Deleting from cloud Trash", progress) with { Control = control }
            });
            token.ThrowIfCancellationRequested();
            await _cloud.PurgeTrashItemAsync(settings.BucketId, settings.Prefix, item, token).ConfigureAwait(false);
            Record(ActivityKind.Delete, path, "Permanently deleted this version from cloud Trash.");
            RequestTrashRefresh();
        }
        catch (Exception error) when (!control.IsStopping && !request.IsCancellationRequested && !_lifetime.IsCancellationRequested &&
            (TrashNetworkError(error) || error is OperationCanceledException && stop.IsCancellationRequested))
        {
            QueueTrashRequest(settings, path, item);
        }
        catch (Exception error)
        {
            // The native request fails and Windows keeps the file. A general sync
            // retry must never repeat an irreversible operation on a different item.
            _activity(new(DateTimeOffset.UtcNow, ActivityKind.Error, path,
                "Cloud Trash deletion was not confirmed. " + error.Message));
            throw;
        }
        finally
        {
            try { SetStatus(prior); }
            finally { _cycleGate.Release(); }
        }
    }

    private async Task RefreshTrashAsync(AppSettings settings, CancellationToken ct)
    {
        _refreshTrash = false;
        if (_placeholders is not ICloudTrashView view) return;
        try
        {
            var items = _cloud.ListTrashAsync(settings.BucketId, settings.Prefix, ct);
            if (items is not null) await view.RefreshTrashAsync(VisibleTrashAsync(items, settings, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _refreshTrash = true; throw; }
        catch (Exception error)
        {
            // A failed projection cannot invalidate the live sync checkpoint.
            _refreshTrash = true;
            ScheduleTrashRetry();
            System.Diagnostics.Trace.TraceWarning("Cloud Trash refresh will retry (0x{0:X8}).", error.HResult);
        }
    }

    private string DeletionDetail(AppSettings settings, int count)
    {
        if (settings.PermanentlyDeleteCloudHistory)
            return count == 1 ? "Permanently deleted the reviewed cloud versions." : $"Permanently deleted {count:N0} reviewed items.";
        if (_cloud.ListTrashAsync(settings.BucketId, settings.Prefix, CancellationToken.None) is not null)
            return count == 1 ? "Moved to cloud Trash." : $"Moved {count:N0} items to cloud Trash.";
        return count == 1 ? "Removed from cloud files." : $"Removed {count:N0} items from cloud files.";
    }

    private Task<CloudObject?> FindCurrentAsync(string bucketId, string key, CancellationToken ct) =>
        _cloud.GetCurrentObjectAsync(bucketId, key, ct);

    private async Task<int> ReconcileDirectoriesAsync(LocalSnapshot snapshot, Dictionary<string, CloudObject> remote,
        IReadOnlyDictionary<string, SyncDirectoryEntry> baseline, IEnumerable<string> verifiedFiles, IReadOnlySet<string> removedParents, IReadOnlySet<string> kept, IReadOnlySet<string> deferred,
        AppSettings settings, Action<string> pendingPath, HashSet<string>? affected, CancellationToken ct)
    {
        var errors = 0;
        var local = snapshot.Directories;
        // B2 already exposes every ancestor of a current file as a folder. Explicit
        // markers are only needed when files do not already represent the path.
        var impliedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in verifiedFiles)
            for (var i = file.LastIndexOf('/'); i > 0 && impliedFolders.Add(file[..i]); i = file.LastIndexOf('/', i - 1)) { }
        int createdMarkers = 0;
        string lastMarker = "";
        var registrationRecovery = _manifest.ReadRegistrationRecovery();
        // Children first: remote folder removal only removes truly empty directories, never their data.
        var touchedParents = affected?.SelectMany(Ancestors).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = local.Concat(remote.Keys).Concat(baseline.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => (affected is null || affected.Contains(p) || touchedParents!.Contains(p) || Ancestors(p).Any(affected.Contains)) && !Held(kept, p) && !deferred.Contains("D:" + p) && !PathRules.IsExcluded(p, settings, isDirectory: true) && !snapshot.IsUnavailable(p))
            .OrderBy(p => local.Contains(p) || !baseline.ContainsKey(p))
            .ThenByDescending(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        var checkedFolders = 0;
        long reportedAt = 0;
        void ReportProgress(bool force = false)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!force && System.Diagnostics.Stopwatch.GetElapsedTime(reportedAt, now) < TimeSpan.FromMilliseconds(500)) return;
            reportedAt = now;
            SetStatus(_snapshot with { Pending = 0, Message = $"Checking folder changes: {checkedFolders:N0} of {paths.Length:N0}" });
        }
        void ReportFolderOperation(string operation, string relative)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (checkedFolders != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(reportedAt, now) < TimeSpan.FromMilliseconds(500)) return;
            reportedAt = now;
            SetStatus(_snapshot with { Pending = 0, Message = $"{operation} {relative} ({checkedFolders + 1:N0} of {paths.Length:N0})" });
        }
        ReportProgress(force: true);
        foreach (var relative in paths)
        {
            ct.ThrowIfCancellationRequested();
            remote.TryGetValue(relative, out var cloud);
            baseline.TryGetValue(relative, out var last);
            try
            {
                var path = PathRules.FullPath(settings.RootPath, relative);
                var existedInSnapshot = local.Contains(relative);
                if (WasRemovedDuringPass(relative) || existedInSnapshot && IsAbsent(path)) { Wake(); continue; }
                if (cloud is null)
                {
                    if (last is not null || removedParents.Contains(relative))
                    {
                        if (!impliedFolders.Contains(relative) && Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                        {
                            Directory.Delete(path, recursive: false);
                            snapshot.Directories.Remove(relative); _inventoryWrites.Add(relative);
                            Record(ActivityKind.Delete, relative, "Removed an empty folder after its cloud contents were removed.");
                        }
                        if (last is not null)
                        {
                            _manifest.RemoveDirectory(relative);
                            _cloudIndex?.TryRemove(last.Remote.Key, out _);
                        }
                    }
                    else if (existedInSnapshot && !impliedFolders.Contains(relative) && Volatile.Read(ref _folderRemovedDuringScan) == 0)
                    {
                        // Trailing-slash B2 markers retain otherwise invisible empty folders.
                        ReportFolderOperation("Backing up folder", relative);
                        await using var empty = new MemoryStream(Array.Empty<byte>(), writable: false);
                        var modified = new DateTimeOffset(Directory.GetLastWriteTimeUtc(path));
                        var marker = await _cloud.UploadAsync(settings.BucketId, settings.Prefix + relative + "/", empty, 0,
                            "da39a3ee5e6b4b0d3255bfef95601890afd80709", modified, cancellationToken: ct);
                        RememberDirectory(new(relative, marker));
                        createdMarkers++;
                        lastMarker = relative;
                    }
                    continue;
                }
                if (!existedInSnapshot && last is not null && cloud.FileId == last.Remote.FileId && IsAbsent(path) &&
                    !registrationRecovery.Contains("D:" + relative))
                {
                    // The reviewed batch owns outbound folder markers. A later
                    // disappearance is a new decision for the next pass.
                    Wake();
                    continue;
                }
                if (File.Exists(path)) throw new IOException($"The cloud folder '{relative}' conflicts with a local file. The local file was retained.");
                // An unchanged folder is already represented in Windows and in the durable
                // baseline. Avoid one filesystem mutation and SQLite commit per folder on
                // every no-op poll, especially for large directory trees.
                if (!Directory.Exists(path)) { Directory.CreateDirectory(path); snapshot.Directories.Add(relative); _inventoryWrites.Add(relative); }
                if (last?.Remote != cloud) RememberDirectory(new(relative, cloud));
                else if (registrationRecovery.Contains("D:" + relative)) _manifest.CompleteRegistrationRecovery(relative, directory: true);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { pendingPath(relative); errors++; Record(ActivityKind.Error, relative, error.Message); }
            finally { checkedFolders++; ReportProgress(); }
        }
        if (createdMarkers > 0)
            Record(ActivityKind.FolderSync, createdMarkers == 1 ? lastMarker : "",
                createdMarkers == 1 ? "Backed up one folder." : $"Backed up {createdMarkers:N0} folders.");
        ReportProgress(force: true);
        return errors;
    }

    private static bool IsLocallyChanged(LocalFile disk, SyncEntry baseline) =>
        disk.HasLocalChanges || disk.Size != baseline.LocalSize || disk.WriteUtc != baseline.LocalWriteUtc;

    private LocalFile ReadLocal(string path)
    {
        var info = new FileInfo(path);
        var state = _placeholders.GetFileState(path);
        return new(info.Length, info.LastWriteTimeUtc, !state.IsPlaceholder || state.IsHydrated, state.HasLocalChanges, state.IsPlaceholder);
    }

    private async Task UploadPipelineAsync(IReadOnlyList<(string Relative, long Size)> uploads, AppSettings settings, int workers,
        Action<string, ActivityKind, Exception?> finish, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, CloudObject>? existing = null)
    {
        if (uploads.Count == 0) return;
        // A completed HTTP upload releases its network worker immediately. Verification consumes
        // a bounded queue separately, so short files keep feeding pooled connections while earlier
        // acknowledgments are checked. Backpressure bounds pending metadata and tasks.
        var pending = Channel.CreateBounded<UploadedLocal>(new BoundedChannelOptions(workers * 2)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = workers == 1,
            AllowSynchronousContinuations = false
        });
        using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = pipeline.Token;
        // Keep bounded, writer-denying prepared handles ready while the network is busy.
        // The shared hashing gate still limits disk work independently of upload slots.
        var ready = Channel.CreateBounded<PreparedLocal>(new BoundedChannelOptions(workers)
        { FullMode = BoundedChannelFullMode.Wait, SingleReader = workers == 1, SingleWriter = false });
        var small = new ConcurrentQueue<string>(uploads.Where(item => item.Size < 8 * 1024 * 1024).Select(item => item.Relative));
        var large = new ConcurrentQueue<string>(uploads.Where(item => item.Size >= 8 * 1024 * 1024).Select(item => item.Relative));
        async Task PrepareOneAsync(string relative, CancellationToken ct)
        {
            PreparedLocal? prepared = null;
            try
            {
                // Windows can report a different casing after a rename. An edit must
                // update the exact listed object, never create a second spelling.
                var key = existing?.GetValueOrDefault(relative)?.Key ?? settings.Prefix + relative;
                prepared = await PrepareLocalAsync(relative, key, settings, ct);
                if (prepared is null) finish(relative, ActivityKind.Upload, null);
                else
                {
                    SetPhase(relative, ActivityKind.Upload, TransferPhase.Queued);
                    await ready.Writer.WriteAsync(prepared, ct);
                    prepared = null; // The upload worker now owns the stable handle.
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { finish(relative, ActivityKind.Upload, error); }
            finally { if (prepared is not null) await prepared.Source.DisposeAsync(); }
        }
        async Task PrepareLaneAsync(ConcurrentQueue<string> preferred, ConcurrentQueue<string> fallback)
        {
            try
            {
                while (preferred.TryDequeue(out var relative) || fallback.TryDequeue(out relative))
                {
                    token.ThrowIfCancellationRequested();
                    await PrepareOneAsync(relative, token);
                }
            }
            catch { pipeline.Cancel(); throw; }
        }
        async Task PrepareAsync()
        {
            try
            {
                if (!small.IsEmpty && !large.IsEmpty)
                {
                    // One lane supplies short files while a long hash/hydration prepares ahead.
                    // Source sizes are scheduling estimates from discovery; the original locked
                    // handle remains authoritative. Both lanes share the existing hashing budget
                    // and ready queue, independently of the configured network worker count.
                    await Task.WhenAll(PrepareLaneAsync(small, large), PrepareLaneAsync(large, small));
                }
                else
                    await Parallel.ForEachAsync(uploads, new ParallelOptions
                    { MaxDegreeOfParallelism = Math.Min(2, workers), CancellationToken = token },
                        (item, ct) => new ValueTask(PrepareOneAsync(item.Relative, ct)));
            }
            catch { pipeline.Cancel(); throw; }
            finally { ready.Writer.TryComplete(); }
        }
        async Task SendAsync()
        {
            await foreach (var prepared in ready.Reader.ReadAllAsync(token))
            {
                try
                {
                    UploadedLocal uploaded;
                    await using (prepared.Source)
                        uploaded = await UploadPreparedLocalAsync(prepared, settings, token);
                    await pending.Writer.WriteAsync(uploaded, token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { finish(prepared.Relative, ActivityKind.Upload, error); }
            }
        }
        async Task ProduceAsync()
        {
            try
            {
                await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => SendAsync()).Append(PrepareAsync()));
            }
            catch { pipeline.Cancel(); throw; }
            finally
            {
                pending.Writer.TryComplete();
                while (ready.Reader.TryRead(out var abandoned)) await abandoned.Source.DisposeAsync();
            }
        }
        async Task VerifyAsync()
        {
            try
            {
                await foreach (var uploaded in pending.Reader.ReadAllAsync(token))
                {
                    try
                    {
                        await VerifyUploadedLocalAsync(uploaded, settings, token);
                        finish(uploaded.Relative, ActivityKind.Upload, null);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) { finish(uploaded.Relative, ActivityKind.Upload, error); }
                }
            }
            catch { pipeline.Cancel(); throw; }
        }
        var verification = Enumerable.Range(0, Math.Min(workers, 8)).Select(_ => VerifyAsync()).ToArray();
        await Task.WhenAll(verification.Append(ProduceAsync()));
    }

    private async Task<PreparedLocal?> PrepareLocalAsync(string relative, string key, AppSettings settings, CancellationToken ct)
    {
        var path = PathRules.FullPath(settings.RootPath, relative);
        ThrowIfStopped(relative);
        if (!File.Exists(path)) { _transfers.Discard(relative, ActivityKind.Upload); return null; }
        if (_placeholders.IsPlaceholder(path) && !_placeholders.IsHydrated(path))
        {
            // A changed destination is not proof of a content edit. An interrupted
            // or unsupported cloud rename must never turn into a full-file recall.
            if (_placeholders is IMovePlaceholderService native && native.ReadMoveIdentity(path) is { } origin &&
                (origin.IsTrashPlaceholder || !origin.Key.Equals(settings.Prefix + relative, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("CloudInlet could not verify this move. Check both folders and the connector version. The file stayed online.");
            await _placeholders.HydrateAsync(path, ct);
        }
        FileStream source;
        DateTime modifiedUtc;
        try
        {
            source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException error) when (SharingViolation(error))
        {
            // A writer may permit shared reading. Upload a stable, verified copy so a later save
            // cannot change the stream after the provider has received its checksum.
            var staged = await SnapshotOpenFileAsync(path, ct);
            source = staged.Source;
            modifiedUtc = staged.Modified;
            return await Prepare(source, modifiedUtc);
        }
        try { modifiedUtc = File.GetLastWriteTimeUtc(path); }
        catch { await source.DisposeAsync(); throw; }
        return await Prepare(source, modifiedUtc);

        async Task<PreparedLocal> Prepare(FileStream source, DateTime stamp)
        {
            try
            {
                var modified = new DateTimeOffset(stamp);
            SetPhase(relative, ActivityKind.Upload, TransferPhase.Hashing);
            var sha1 = await NativeTransferAdapters.PrepareUploadChecksumAsync(_cloud, settings.BucketId, key, source, source.Length, modified, ct);
            source.Position = 0;
            return new(relative, key, source, sha1, modified);
        }
            catch { await source.DisposeAsync(); throw; }
        }
    }

    private static bool SharingViolation(Exception ex) =>
        (ex.HResult & 0xffff) is 32 or 33 || ex is System.ComponentModel.Win32Exception {NativeErrorCode:32 or 33} || ex.InnerException is { } cause && SharingViolation(cause);

    private static async Task<(FileStream Source, DateTime Modified)> SnapshotOpenFileAsync(string path, CancellationToken ct)
    {
        await using var live = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131072, true);
        var stamp = File.GetLastWriteTimeUtc(path);
        var size = live.Length;
        var snapshot = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        try
        {
            await live.CopyToAsync(snapshot, ct);
            snapshot.Position = 0;
            await using var check = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131072, true);
            var originalHash = await SHA256.HashDataAsync(check, ct);
            var stagedHash = await SHA256.HashDataAsync(snapshot, ct);
            if (size != snapshot.Length || check.Length != size || !CryptographicOperations.FixedTimeEquals(originalHash, stagedHash) || stamp != File.GetLastWriteTimeUtc(path))
                throw new IOException("The file is still being saved.", unchecked((int)0x80070020));
            snapshot.Position = 0;
            return (snapshot, stamp);
        }
        catch { await snapshot.DisposeAsync(); throw; }
    }

    private async Task<UploadedLocal> UploadPreparedLocalAsync(PreparedLocal prepared, AppSettings settings, CancellationToken ct)
    {
        var (relative, key, source, sha1, modified) = prepared;
        ThrowIfStopped(relative);
        using var control = TrackTransfer(relative, ct);
        CloudObject file;
        try
        {
            SetPhase(relative, ActivityKind.Upload, TransferPhase.Uploading);
            await control.WaitAsync(ct);
            file = await NativeTransferAdapters.UploadPreparedAsync(_cloud, settings.BucketId, key, source, source.Length,
                sha1, modified, new ControlledProgress<TransferProgress>(control, p => UpdateProgress(relative, ActivityKind.Upload, p)), control.Token);
        }
        catch (OperationCanceledException) when (control.IsStopping && !ct.IsCancellationRequested)
        { throw Stopped(relative); }
        finally { _controls.TryRemove(relative, out _); }
        var size = source.Length;
        SetPhase(relative, ActivityKind.Upload, TransferPhase.Verifying);
        // The handle closes when this method returns, before the acknowledgment waits in the
        // bounded queue. A subsequent edit is rechecked before native marking and stays dirty.
        return new(relative, file, size, modified);
    }

    private async Task VerifyUploadedLocalAsync(UploadedLocal uploaded, AppSettings settings, CancellationToken ct)
    {
        var (relative, file, size, modified) = uploaded;
        var path = PathRules.FullPath(settings.RootPath, relative);
        await NativeTransferAdapters.VerifyUploadAsync(_cloud, file, settings.BucketId, ct);
        // The cloud snapshot survives failure, cancellation, or a process exit during local
        // marking. It describes the locked uploaded bytes, never a newer user's save.
        var baseline = new SyncEntry(relative, file, size, modified) { NativeMarkPending = true };
        RememberFile(baseline);
        Record(ActivityKind.Upload, relative, "Uploaded and verified in Backblaze B2", file.Size);
        var after = new FileInfo(path);
        // A save immediately after upload remains dirty and will be sent by the next scan.
        if (after.Exists && after.Length == size && after.LastWriteTimeUtc == modified.UtcDateTime)
        {
            ShowPendingNativeMark(baseline, ActivityKind.Upload);
            await FinishNativeMarkAsync(baseline, settings, ct);
        }
    }

    private async Task DownloadPipelineAsync(IReadOnlyList<RemoteChange> downloads,
        AppSettings settings, int workers, Action<string, ActivityKind, Exception?> finish,
        Action<(string Relative, long Size)> preserveEdit, CancellationToken cancellationToken)
    {
        if (downloads.Count == 0) return;
        using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = pipeline.Token;
        // A network worker is reused after the last reported payload byte. Provider checksums,
        // atomic local installation, and Windows marking continue in bounded finalization work.
        // At most workers + 2*workers + min(workers,8) staging handles/tasks remain outstanding.
        var pending = Channel.CreateBounded<PendingRemote>(new BoundedChannelOptions(workers * 2)
        { FullMode = BoundedChannelFullMode.Wait, SingleReader = workers == 1, SingleWriter = workers == 1 });
        async Task ReceiveAsync()
        {
            try
            {
                await Parallel.ForEachAsync(downloads, new ParallelOptions
                { MaxDegreeOfParallelism = workers, CancellationToken = token }, async (item, ct) =>
                {
                    PendingRemote? remote = null;
                    try
                    {
                        if (WasRemovedDuringPass(item.Relative)) { Wake(); finish(item.Relative, ActivityKind.Download, null); return; }
                        remote = await PrepareRemoteAsync(item, settings, ct);
                        if (remote.Transfer is not null) await remote.Transfer.PayloadCompleted.WaitAsync(ct);
                        await pending.Writer.WriteAsync(remote, ct);
                        remote = null; // The finalizer now owns the transfer and staging handle.
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) { finish(item.Relative, ActivityKind.Download, error); }
                    finally { if (remote is not null) await DisposeRemoteAsync(remote); }
                });
            }
            catch { pipeline.Cancel(); throw; }
            finally { pending.Writer.TryComplete(); }
        }
        async Task FinalizeAsync()
        {
            try
            {
                await foreach (var remote in pending.Reader.ReadAllAsync(token))
                {
                    var relative = remote.Change.Relative;
                    try
                    {
                        if (WasRemovedDuringPass(relative)) Wake();
                        else await ApplyPreparedRemoteAsync(remote, settings, preserveEdit, token);
                        finish(relative, ActivityKind.Download, null);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) { finish(relative, ActivityKind.Download, error); }
                    finally { await DisposeRemoteAsync(remote); }
                }
            }
            catch { pipeline.Cancel(); throw; }
        }
        try
        {
            var finalizers = Enumerable.Range(0, Math.Min(workers, 8)).Select(_ => FinalizeAsync()).ToArray();
            await Task.WhenAll(finalizers.Append(ReceiveAsync()));
        }
        finally
        {
            pipeline.Cancel();
            while (pending.Reader.TryRead(out var abandoned)) await DisposeRemoteAsync(abandoned);
        }
    }

    private async Task<PendingRemote> PrepareRemoteAsync(RemoteChange change, AppSettings settings, CancellationToken ct)
    {
        var relative = change.Relative;
        var cloud = change.File;
        var path = PathRules.FullPath(settings.RootPath, relative);
        SetPhase(relative, ActivityKind.Download, TransferPhase.Downloading);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var metadataOnly = !change.ReviewLocalEdit && settings.FilesOnDemand && (!File.Exists(path) || _placeholders.IsPlaceholder(path));
        if (metadataOnly) return new(change, null, null);
        ThrowIfStopped(relative);
        var staging = await DownloadStaging.OpenAsync(settings.RootPath, relative, cloud, ct);
        var control = TrackTransfer(relative, ct);
        try
        {
            SetStatus(_snapshot);
            var transfer = NativeTransferAdapters.BeginDownload(_cloud, cloud, staging.Stream, staging.Chunks, staging.CheckpointAsync,
                new ControlledProgress<TransferProgress>(control, p =>
                {
                    if (p.Bytes == p.TotalBytes) SetPhase(relative, ActivityKind.Download, TransferPhase.Verifying);
                    UpdateProgress(relative, ActivityKind.Download, p);
                }), control.Token);
            return new(change, staging, transfer, control);
        }
        catch
        {
            _controls.TryRemove(relative, out _);
            control.Dispose();
            await staging.DisposeAsync();
            throw;
        }
    }

    private async Task ApplyPreparedRemoteAsync(PendingRemote remote, AppSettings settings,
        Action<(string Relative, long Size)> preserveEdit, CancellationToken ct)
    {
        var (change, staging, transfer, control) = remote;
        var (relative, cloud, _, _, _) = change;
        var path = PathRules.FullPath(settings.RootPath, relative);
        var metadataOnly = staging is null;
        if (metadataOnly) await _placeholders.CreateOrUpdateAsync(path, cloud, true, ct);
        else
        {
            var verifiedStaging = staging!;
            var temporary = verifiedStaging.Path;
            try
            {
                try
                {
                    await transfer!.Completion;
                    await control!.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (control!.IsStopping && !ct.IsCancellationRequested)
                { throw Stopped(relative); }
                ct.ThrowIfCancellationRequested();
                await verifiedStaging.Stream.DisposeAsync();
                File.SetLastWriteTimeUtc(temporary, cloud.ModifiedUtc.UtcDateTime);
                if (File.Exists(path))
                {
                    var current = ReadLocal(path);
                    // Hold a writer-denying handle for resident files through the final comparison
                    // and rename. A partial placeholder can be moved without recalling old bytes.
                    await using var guard = current.Hydrated ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                        128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan) : null;
                    if (guard is not null) current = ReadLocal(path);
                    var observed = change.Observed;
                    var edited = change.ReviewLocalEdit || observed is null || current.HasLocalChanges && !observed.HasLocalChanges ||
                        current.Size != observed.Size || current.WriteUtc != observed.WriteUtc;
                    if (edited && guard is not null && change.LastVersion is { } previous)
                    {
                        await TransferResources.Hashing.WaitAsync(ct);
                        try { edited = !await MatchesContentsAsync(guard, previous, ct); }
                        finally { TransferResources.Hashing.Release(); }
                    }
                    ct.ThrowIfCancellationRequested();
                    var saved = edited ? PreserveConflict(path, settings.RootPath) : PreserveBeforeDelete(path, relative);
                    try { File.Move(temporary, path, overwrite: false); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // A failed install should put the original name back if it is still free.
                        // Keep the saved copy if a different process has created a new file there.
                        var savedPath = edited ? PathRules.FullPath(settings.RootPath, saved) : saved;
                        if (IsAbsent(path)) File.Move(savedPath, path, overwrite: false);
                        throw;
                    }
                    if (edited)
                    {
                        preserveEdit((saved, current.Size));
                        Record(ActivityKind.Conflict, saved, "Saved the PC edits as a separate copy after verifying the different Backblaze B2 version.");
                    }
                }
                else File.Move(temporary, path, overwrite: false);
                verifiedStaging.ForgetCheckpoint();
                var baseline = new SyncEntry(relative, cloud, cloud.Size, cloud.ModifiedUtc) { NativeMarkPending = true };
                RememberFile(baseline);
                ShowPendingNativeMark(baseline, ActivityKind.Download);
                await FinishNativeMarkAsync(baseline, settings, ct);
            }
            catch (InvalidDataException) { if (verifiedStaging.Stream.CanWrite) verifiedStaging.DiscardCorruptBytes(); throw; }
        }
        if (!settings.FilesOnDemand) await _placeholders.SetPinAsync(path, PinMode.AlwaysAvailable, ct);
        SaveBaseline(relative, cloud);
        Record(metadataOnly ? ActivityKind.Information : ActivityKind.Download, relative,
            metadataOnly ? "Cloud file is available in Explorer" : "Downloaded and available offline",
            metadataOnly ? 0 : cloud.Size);
    }

    private async Task DisposeRemoteAsync(PendingRemote remote)
    {
        // Cancellation must stop and observe the provider before its FileStream closes. The
        // acknowledged partial and checkpoint remain; only successful installation forgets them.
        try { if (remote.Transfer is not null) await remote.Transfer.Completion; }
        catch { /* Its owning worker records failure, or the cancelled cycle retains recovery state. */ }
        finally
        {
            if (remote.Control is not null)
            {
                _controls.TryRemove(remote.Change.Relative, out _);
                remote.Control.Dispose();
            }
            if (remote.Staging is not null) await remote.Staging.DisposeAsync();
        }
    }

    private void SaveBaseline(string relative, CloudObject file)
    {
        // Store the applied snapshot rather than re-reading a path which a user can edit immediately
        // after native marking. Such an edit must remain different from the synced baseline.
        RememberFile(new(relative, file, file.Size, file.ModifiedUtc));
    }

    private string PreserveConflict(string path, string root)
    {
        if (!File.Exists(path)) throw new IOException("The conflicting local file disappeared.");
        var suffix = $" (conflict {DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]})";
        var conflict = Path.Combine(Path.GetDirectoryName(path)!, PathRules.ConflictFileName(Path.GetFileName(path), suffix));
        // Same-directory rename is atomic and preserves edits made through an open handle. A
        // copy-then-delete sequence could discard a save which arrived after the copy finished.
        File.Move(path, conflict, overwrite: false);
        return Path.GetRelativePath(root, conflict).Replace('\\', '/');
    }

    private string PreserveBeforeDelete(string path, string relative)
    {
        // Keep recovery on the same volume as the sync root so preservation is an atomic rename,
        // even when the configured app-state directory is on a different drive.
        var needsRoot = _placeholders.IsPlaceholder(path) && !_placeholders.IsHydrated(path);
        var recovery = !needsRoot && string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(_recoveryPath), StringComparison.OrdinalIgnoreCase)
            ? _recoveryPath : Path.Combine(_settings.RootPath, ".cloudbay", "Recovery");
        var destination = Path.Combine(recovery, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6], relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(path, destination, overwrite: false);
        return destination;
    }

    private async Task<bool> TryAdoptRemoteAsync(string relative, string path, CloudObject cloud, AppSettings settings, CancellationToken ct)
    {
        if (cloud.Sha1 is not { Length: > 0 } || cloud.Sha1.Equals("none", StringComparison.OrdinalIgnoreCase)) return false;
        await TransferResources.Hashing.WaitAsync(ct);
        try
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
            if (!await MatchesContentsAsync(source, cloud, ct)) return false;
            // The read handle denies writers while the matching bytes get the cloud timestamp.
            File.SetLastWriteTimeUtc(path, cloud.ModifiedUtc.UtcDateTime);
        }
        finally { TransferResources.Hashing.Release(); }
        var baseline = new SyncEntry(relative, cloud, cloud.Size, cloud.ModifiedUtc) { NativeMarkPending = true };
        RememberFile(baseline);
        ShowPendingNativeMark(baseline, ActivityKind.Upload);
        await FinishNativeMarkAsync(baseline, settings, ct);
        _transfers.Complete(relative, ActivityKind.Upload);
        return true;
    }

    private async Task<bool> TryFinishPendingNativeMarkAsync(SyncEntry baseline, AppSettings settings, CancellationToken ct)
    {
        var path = PathRules.FullPath(settings.RootPath, baseline.RelativePath);
        if (!File.Exists(path)) return false;
        if (_placeholders.IsPlaceholder(path) && !_placeholders.IsHydrated(path))
            await _placeholders.HydrateAsync(path, ct);
        if (baseline.Remote.Sha1 is not { Length: 40 } expected || !expected.All(Uri.IsHexDigit)) return false;
        await TransferResources.Hashing.WaitAsync(ct);
        try
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            // Timestamp equality is not enough: editors and restore tools can retain it while
            // replacing same-size bytes. A pending metadata operation must recheck the source.
            if (source.Length != baseline.LocalSize || File.GetLastWriteTimeUtc(path) != baseline.LocalWriteUtc.UtcDateTime)
                return false;
            if (!await MatchesContentsAsync(source, baseline.Remote, ct)) return false;
        }
        finally { TransferResources.Hashing.Release(); }
        // The source handle and shared hash slot are released before native marking, which
        // obtains its own protected handle and rechecks bytes atomically before marking clean.
        ShowPendingNativeMark(baseline, ActivityKind.Upload);
        await FinishNativeMarkAsync(baseline, settings, ct);
        _transfers.Complete(baseline.RelativePath, ActivityKind.Upload);
        Record(ActivityKind.Information, baseline.RelativePath, "Windows file sync status updated; the verified B2 copy was retained.");
        return true;
    }

    private void ShowPendingNativeMark(SyncEntry baseline, ActivityKind kind)
    {
        _transfers.Queue([(baseline.RelativePath, kind, baseline.LocalSize)]);
        SetPhase(baseline.RelativePath, kind, TransferPhase.Verifying);
        UpdateProgress(baseline.RelativePath, kind,
            new(baseline.LocalSize, baseline.LocalSize) { IsBaseline = true });
        SetStatus(_snapshot with { Message = "Completing Windows file sync status" });
    }

    private async Task FinishNativeMarkAsync(SyncEntry baseline, AppSettings settings, CancellationToken ct)
    {
        var path = PathRules.FullPath(settings.RootPath, baseline.RelativePath);
        try
        {
            await _placeholders.MarkInSyncAsync(path, baseline.Remote with { ModifiedUtc = baseline.LocalWriteUtc }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or
            System.Runtime.InteropServices.COMException)
        {
            throw new IOException("Your file is verified in Backblaze B2. Windows could not update its sync status; " +
                "CloudInlet will retry without uploading the same bytes again. " + error.Message, error);
        }
        RememberFile(baseline with { NativeMarkPending = false });
    }

    private async Task<bool> TryMoveUnchangedFileToRecoveryAsync(string path, string relative, SyncEntry baseline, CancellationToken ct)
    {
        var disk = ReadLocal(path);
        if (!disk.Hydrated)
        {
            // Reading an online-only placeholder could recall a version B2 has already removed.
            if (IsLocallyChanged(disk, baseline)) return false;
            ct.ThrowIfCancellationRequested();
            PreserveBeforeDelete(path, relative);
            return true;
        }
        await TransferResources.Hashing.WaitAsync(ct);
        try
        {
            // Deny writes during the comparison and recovery move. Windows can mark identical
            // bytes dirty after a metadata change or an editor's atomic replacement.
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (source.Length != baseline.LocalSize) return false;
            if (baseline.Remote.Sha1 is { Length: 40 } expected && expected.All(Uri.IsHexDigit))
            {
                if (!await MatchesContentsAsync(source, baseline.Remote, ct)) return false;
            }
            else if (IsLocallyChanged(ReadLocal(path), baseline)) return false;
            ct.ThrowIfCancellationRequested();
            PreserveBeforeDelete(path, relative);
            return true;
        }
        finally { TransferResources.Hashing.Release(); }
    }

    private static async Task<bool> MatchesContentsAsync(Stream source, CloudObject file, CancellationToken ct)
    {
        if (source.Length != file.Size || file.Sha1 is not { Length: 40 } expected || !expected.All(Uri.IsHexDigit)) return false;
        var actual = Convert.ToHexString(await SHA1.HashDataAsync(source, ct));
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
    private void SetPhase(string path, ActivityKind kind, TransferPhase phase)
    {
        _transfers.Phase(path, kind, phase);
        SetStatus(_snapshot with { State = ClientState.Syncing, Message = "Syncing your files" });
    }
    private void UpdateProgress(string path, ActivityKind kind, TransferProgress value)
    {
        if (_transfers.Progress(path, kind, value)) SetStatus(_snapshot with { State = ClientState.Syncing, Message = "Syncing your files" });
    }
    private void SetStatus(SyncSnapshot value)
    {
        lock (_progressGate)
        {
            if (_paused) value = value with { State = ClientState.Paused, Message = "Sync paused" };
            if (value.State == ClientState.Paused) _transfers.Pause();
            _snapshot = _transfers.Apply(value);
            if (!_controls.IsEmpty)
                _snapshot = _snapshot with { Transfers = _snapshot.Transfers.Select(row =>
                    _controls.TryGetValue(row.RelativePath, out var control) ? row with { Control = control } : row).ToArray() };
            _status(_snapshot);
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (_placeholders is ICloudTrashView view) view.SetTrashDeleteHandler(null);
        _lifetime.Cancel();
        lock (_stateGate)
        {
            try { _cycleCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }
        _watcher?.Dispose();
        if (_background is not null) await _background;
        if (_feedTask is not null) await _feedTask;
        await _cycleGate.WaitAsync(); _cycleGate.Release();
        _lifetime.Dispose(); _wake.Dispose(); _cycleGate.Dispose();
    }
    private sealed record LocalFile(long Size, DateTimeOffset WriteUtc, bool Hydrated, bool HasLocalChanges, bool IsPlaceholder);
    private sealed record UploadedLocal(string Relative, CloudObject File, long Size, DateTimeOffset Modified);
    private sealed record RemoteChange(string Relative, CloudObject File, LocalFile? Observed, CloudObject? LastVersion = null,
        bool ReviewLocalEdit = false);
    private sealed record PendingRemote(RemoteChange Change,
        DownloadStaging? Staging, NativeTransferAdapters.PendingDownload? Transfer, CloudOperationControl? Control = null);
    private sealed record PreparedLocal(string Relative, string Key, FileStream Source, string Sha1, DateTimeOffset Modified);
    private sealed class LocalSnapshot
    {
        public Dictionary<string, LocalFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Issues { get; } = new(StringComparer.OrdinalIgnoreCase);
        public NameConflicts Conflicts { get; set; } = new();
        public Dictionary<string, string> LocalAliases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlySet<string> BlockedPaths => _unavailable;
        private readonly HashSet<string> _unavailable = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _protectedParents = new(StringComparer.OrdinalIgnoreCase);

        public void Block(string relative, Exception? error = null)
        {
            _unavailable.Add(relative);
            // An ancestor folder marker can hide the unavailable subtree through a
            // cloud/local type change. Protect the marker without blocking healthy siblings.
            for (var index = relative.LastIndexOf('/'); index > 0; index = relative.LastIndexOf('/', index - 1))
                _protectedParents.Add(relative[..index]);
            if (error is not null)
                Issues.TryAdd(relative, $"Could not inspect '{relative}'. This path and its cloud history were left unchanged; " +
                    "readable folders can continue syncing. " + FileSystemError.Describe(error));
        }

        public void ClearBlocks(Predicate<string> within, HashSet<string> writes)
        {
            if (_unavailable.Count == 0) return;
            foreach (var path in _unavailable.Where(p => within(p)).ToArray())
            {
                _unavailable.Remove(path);
                Issues.Remove(path);
                writes.Add(path);
            }
            _protectedParents.Clear();
            foreach (var path in _unavailable) _protectedParents.UnionWith(Ancestors(path));
        }

        public bool IsUnavailable(string relative) => IsBlocked(relative) || Conflicts.Protects(relative);

        // While building a new remote listing, keep the previous protection in effect for
        // other readers (for example sharing), but re-evaluate every available local path.
        public bool IsBlocked(string relative)
        {
            if (_protectedParents.Contains(relative)) return true;
            for (var path = relative; ;)
            {
                if (_unavailable.Contains(path)) return true;
                var separator = path.LastIndexOf('/');
                if (separator < 0) return false;
                path = path[..separator];
            }
        }

        public void RemoveUnavailableEntries()
        {
            foreach (var path in Files.Keys.Where(IsUnavailable).ToArray()) Files.Remove(path);
            // Keep a known parent in the inventory while its blocked child protects it.
            // Removing that parent would manufacture a missing folder when access resumes.
            Directories.RemoveWhere(path => _unavailable.Contains(path) || Ancestors(path).Any(_unavailable.Contains));
        }
    }
    private readonly ConcurrentDictionary<string, CloudOperationControl> _controls = new(StringComparer.OrdinalIgnoreCase);

    private CloudOperationControl TrackTransfer(string relative, CancellationToken token)
    {
        var control = new CloudOperationControl(token);
        _controls[relative] = control;
        control.Changed += () => SetStatus(_snapshot);
        return control;
    }
}
