using System.Collections.Concurrent;
using System.Security.Cryptography;
using CloudInlet.Core;
using CloudInlet.Connectors;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    private readonly TransferBandwidthBudget _transferBandwidth;
    private TransferJobEngine? _cloudTransferEngine;
    private IBackupSession? _cloudTransferB2;
    private readonly SemaphoreSlim _cloudTransferProviderGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task> _cloudTransferRuns = new(StringComparer.Ordinal);
    private readonly object _cloudTransferRunGate = new();
    private readonly ConcurrentDictionary<string, byte> _globallyPausedCloudTransfers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _policyPausedCloudTransfers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _userPausedCloudTransfers = new(StringComparer.Ordinal);
    private int _refreshingCloudPausePolicy;
    private readonly object _cloudPolicyPauseStorageGate = new();
    private string? _cloudPolicyPauseMessage;
    private int _cloudPauseGeneration;
    private readonly ConcurrentDictionary<string, SyncSnapshot> _cloudTransferSnapshots = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _cloudBackupStopGate = new(1, 1);
    private string[] _interruptedCloudTransfers = [];
    private int _recoveringCloudTransfers;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextBackupCheck = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _createBackupGate = new(1, 1);
    public IReadOnlyList<TransferJobSnapshot> CloudTransferJobs => _cloudTransferEngine?.Snapshots() ?? [];
    // CloudTransferJobs reads the durable journal. Presentation must never wait
    // for a SQLite writer or re-read every old transfer for a sync progress tick.
    private readonly ConcurrentDictionary<string, TransferJobSnapshot> _displayJobs = new(StringComparer.Ordinal);
    internal IReadOnlyList<TransferJobSnapshot> DisplayJobs => _displayJobs.Values.ToArray();
    public bool CanPauseTransfers => BackupProfiles.Any(p => p.Settings.IsConfigured) || _displayJobs.Values.Any(job =>
        job.State is not (TransferJobState.Completed or TransferJobState.Cancelled));

    private void InitializeCloudTransfers()
    {
        if (_settingsRecoveryError is not null) return;
        try
        {
            var journal = new TransferJobJournal(Path.Combine(_storage.DirectoryPath, "CloudTransfers", "jobs.sqlite"), new UserCheckpointProtector());
            _interruptedCloudTransfers = journal.RecoverableJobIds.ToArray();
            var limits = TransferLimits.For(Settings);
            _transferBandwidth.ConfigureRequestLimits(limits.Uploads, limits.Downloads);
            _transferBandwidth.Configure(Settings.UploadBytesPerSecond, Settings.DownloadBytesPerSecond);
            _cloudTransferEngine = new(journal,
                OpenTransferEndpointsAsync, Math.Max(limits.Uploads, limits.Downloads));
            _cloudTransferEngine.ForgetActivity = _storage.ForgetTransferActivity;
            _cloudTransferEngine.OpenDiscardDestination = OpenTransferEndpointAsync;
            _cloudTransferEngine.Changed += CloudTransferChanged;
            _cloudTransferEngine.Activity += AddActivity;
            var autoPaused = _storage.LoadPolicyPausedCloudTransfers().Where(id => _cloudTransferEngine.Snapshots()
                .Any(job => job.Plan.Id == id && job.State == TransferJobState.Paused)).ToArray();
            foreach (var id in autoPaused) _policyPausedCloudTransfers[id] = 0;
            _interruptedCloudTransfers = _interruptedCloudTransfers.Concat(autoPaused).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var job in _cloudTransferEngine.Snapshots()) CloudTransferChanged(job);
            InitializeBackupOwnership();
        }
        catch (Exception error)
        {
            if (_cloudTransferEngine is not null)
            {
                _cloudTransferEngine.Changed -= CloudTransferChanged;
                _cloudTransferEngine.Activity -= AddActivity;
                _cloudTransferEngine.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _cloudTransferEngine = null;
                _displayJobs.Clear();
            }
            if (File.Exists(Path.Combine(_storage.DirectoryPath, "cloud-backup-stop.json")) || File.Exists(Path.Combine(_storage.DirectoryPath, "cloud-backup-stopped.json")))
            {
                _settingsRecoveryError = error.Message;
                _rootSnapshot = new(ClientState.Attention, "Stopped cloud backup ownership needs recovery: " + error.Message);
                Snapshot = _rootSnapshot;
            }
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", "Cloud transfer recovery needs attention: " + error.Message));
        }
    }

    private void InitializeBackupOwnership()
    {
        RestoreReleasedCloudBackupRoots();
        if (_storage.LoadCloudBackupStopIntent() is { } pending)
        {
            ValidateCloudBackupStopIntent(pending);
            // Protect the saved cloud source before native sync can start after a crash.
            ReleaseCloudBackupRoot(pending.Name);
        }
    }

    private bool UsesBackupAccount(TransferLocation location) =>
        location.Provider == "b2" && Settings.IsConfigured && location.AccountId == BackupAccountId;

    private bool UsesBackupBucket(TransferLocation location)
    {
        if (!Settings.IsConfigured || location.Provider != "b2" || location.ContainerId != Settings.BucketId) return false;
        var owner = _accountOwner ?? this;
        if (owner.BackupProfiles.Any(p => p.Settings.IsConfigured && p.BackupAccountId == location.AccountId && p.Settings.AccountId == Settings.AccountId)) return true;
        lock (owner._connectorVaultGate) return owner.ReadAccounts(location.Provider).Any(a => a.Id == location.AccountId && a.PhysicalAccountId == Settings.AccountId);
    }

    private async Task<(IConnectorSession? Session, IDisposable? Owner)> OpenTransferSessionAsync(string id, string account, CancellationToken ct,
        bool isolated = false)
    {
        if (_accountOwner is not null) return await _accountOwner.OpenTransferSessionAsync(id, account, ct, isolated);
        if (id == "local") return (null, null);
        if (Connectors.Issue(id) is { } issue) throw new ConnectorUnavailableException(issue);
        // Keep the original account vaults and pooled native sessions usable by existing jobs.
        if (id == "onedrive") return (GetOneDriveClient(account), null);
        if (id == "b2" && _backupProfiles.TryGetValue(account, out var backup) && backup.Settings.IsConfigured)
            return await backup.OpenBackupTransferSessionAsync(ct, isolated);
        if (id == "b2" && Settings.IsConfigured && account == Settings.AccountId)
            return await OpenBackupTransferSessionAsync(ct, isolated);
        var session = await OpenConnectorAccountAsync(id, account, ct);
        return (session, session as IDisposable);
    }

    private async Task<(ITransferEndpoint Endpoint, IDisposable? Owner)> OpenTransferEndpointAsync(TransferLocation location, CancellationToken token)
    {
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, token);
        try { return (session?.OpenEndpoint(location) ?? new LocalTransferEndpoint(location), owner); }
        catch { owner?.Dispose(); throw; }
    }

    private async Task<TransferEndpoints> OpenTransferEndpointsAsync(TransferJobPlan plan, CancellationToken ct)
    {
        var (from, fromOwner) = await OpenTransferSessionAsync(plan.Source.Provider, plan.Source.AccountId, ct);
        IDisposable? toOwner = null;
        try
        {
            var to = from;
            if (plan.Source.Provider != plan.Destination.Provider || plan.Source.AccountId != plan.Destination.AccountId)
                (to, toOwner) = await OpenTransferSessionAsync(plan.Destination.Provider, plan.Destination.AccountId, ct);
            var route = from is null || to is null ? (CanPipeline: true, NestedDestination: (string?)null, CaseSensitive: false)
                : await ConnectorTransferRoute.InspectAsync(plan.Source, from, plan.Destination, to, ct);
            var source = from is null ? new LocalTransferEndpoint(plan.Source, plan.IsFolderBackup) : from.OpenEndpoint(plan.Source);
            var destination = to is null ? new LocalTransferEndpoint(plan.Destination) : to.OpenEndpoint(plan.Destination);
            return new(source, destination, fromOwner, toOwner) { DiscoverBeforeWriting = !route.CanPipeline, NestedDestination = route.NestedDestination, CaseSensitive = route.CaseSensitive };
        }
        catch
        {
            try { toOwner?.Dispose(); }
            finally { if (!ReferenceEquals(toOwner, fromOwner)) fromOwner?.Dispose(); }
            throw;
        }
    }

    private async Task<(IConnectorSession?, IDisposable?)> OpenBackupTransferSessionAsync(CancellationToken ct, bool isolated)
    {
        var store = await GetBackupTransferSessionAsync(ct, isolated);
        return (store, isolated ? store : null);
    }

    private async Task<IBackupSession> GetBackupTransferSessionAsync(CancellationToken ct, bool isolated = false)
    {
        if (_disconnecting || _pendingDisconnectMode is not null) throw new IOException("Finish disconnecting this B2 account before starting another transfer.");
        await _cloudTransferProviderGate.WaitAsync(ct);
        try
        {
            if (!isolated && _cloudTransferB2 is not null) return _cloudTransferB2;
            if (_backupProfileId is not null && Connectors.Snapshot.Installed.TryGetValue("b2", out var installed) &&
                ConnectorFormat.VersionOf(installed.Current.Manifest.Version) < new Version(1, 0, 4))
                throw new IOException("Update the Backblaze B2 connector to 1.0.4 or later and restart CloudInlet to use additional backup accounts for transfers.");
            var credentials = _storage.LoadCredentials() ?? throw new IOException("Connect the B2 account before starting a cloud transfer.");
            var store = OpenBackup(Connectors, _transferBandwidth, _backupProfileId is null ? null : BackupAccountId, _connectorTransport);
            try
            {
                ConfigureTransport(store, Settings);
                var account = await store.ConnectAsync(credentials, ct);
                if (account.AccountId != Settings.AccountId) throw new IOException("The B2 credential account no longer matches this saved transfer.");
                if (!isolated) _cloudTransferB2 = store;
                return store;
            }
            catch { store.Dispose(); throw; }
        }
        finally { _cloudTransferProviderGate.Release(); }
    }

    private async Task ResetB2CloudTransferConnectionAsync(List<string> pausedForReconnect, CancellationToken ct)
    {
        var owner = _accountOwner ?? this;
        var jobs = owner.CloudTransferJobs.Where(job => (UsesBackupAccount(job.Plan.Source) || UsesBackupAccount(job.Plan.Destination)) &&
            job.State is TransferJobState.Discovering or TransferJobState.Running).ToArray();
        pausedForReconnect.AddRange(jobs.Select(job => job.Plan.Id));
        if (owner._cloudTransferEngine is not null)
            await Task.WhenAll(pausedForReconnect.Select(owner._cloudTransferEngine.PauseAsync));
        foreach (var id in pausedForReconnect)
            if (owner._cloudTransferRuns.TryGetValue(id, out var run))
            {
                await run;
                owner.RemoveCloudTransferRun(id, run);
            }
        await _cloudTransferProviderGate.WaitAsync(ct);
        try { _cloudTransferB2?.Dispose(); _cloudTransferB2 = null; }
        finally { _cloudTransferProviderGate.Release(); }
    }

    private void ResumeB2TransfersAfterReconnect(IEnumerable<string> pausedForReconnect)
    {
        var owner = _accountOwner ?? this;
        foreach (var id in pausedForReconnect)
        {
            if (!owner.CloudTransferJobs.Any(job => job.Plan.Id == id && job.State == TransferJobState.Paused)) continue;
            try { owner.QueueCloudTransferRun(id, resume: true); }
            catch (Exception error) { owner.AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, id, error.Message) { TransferJobId = id }); }
        }
    }

    public async Task<TransferFolderPage> BrowseTransferFoldersAsync(TransferLocation location, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, operation.Token);
        using var lifetime = owner;
        var endpoint = session?.OpenEndpoint(location) ?? new LocalTransferEndpoint(location);
        return await endpoint.BrowseFoldersAsync(cursor, operation.Token);
    }

    public async Task<string> StartCloudTransferAsync(TransferLocation source, TransferLocation destination,
        TransferOperation operation, TransferConflictPolicy conflicts, IReadOnlyList<string> exclusions,
        CancellationToken cancellationToken = default, bool includeDestinationContents = false, bool folderBackup = false)
    {
        EnsureSettingsHealthy();
        var engine = _cloudTransferEngine ?? throw new IOException("Cloud transfer checkpoints need recovery before another job can start.");
        ValidateNativeCloudMove(source, operation);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var plan = new TransferJobPlan(Guid.NewGuid().ToString("N"), source, destination, operation, conflicts,
            exclusions.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()).Distinct(StringComparer.Ordinal).ToArray(), DateTimeOffset.UtcNow) { IsFolderBackup = folderBackup, IncludeDestinationContents = operation == TransferOperation.Copy && includeDestinationContents };
        await _createBackupGate.WaitAsync(linked.Token);
        try
        {
            if (folderBackup) ValidateFolderBackupTarget(plan);
            await ReviewTransferPlanAsync(plan, linked.Token);
            if (UsesBackupAccount(source) || UsesBackupAccount(destination)) await GetBackupTransferSessionAsync(linked.Token);
            await engine.CreateAsync(plan, linked.Token);
            QueueCloudTransferRun(plan.Id);
            return plan.Id;
        }
        finally { _createBackupGate.Release(); }
    }

    private void ValidateFolderBackupTarget(TransferJobPlan plan)
    {
        TransferValidation.ValidatePlan(plan);
        var target = plan.Destination;
        foreach (var existing in CloudTransferJobs.Where(j => j.Plan.IsFolderBackup))
        {
            var other = existing.Plan.Destination;
            if (other.Provider != target.Provider || other.ContainerId != target.ContainerId) continue;
            // B2 bucket IDs and OneDrive drive IDs identify storage across credential aliases.
            if (other.AccountId != target.AccountId && target.Provider is not ("b2" or "onedrive")) continue;
            if (other.FolderId.Length > 0 && other.FolderId == target.FolderId ||
                TransferValidation.FoldersOverlap(target.Path, other.Path, target.Provider == "b2"))
                throw new IOException("Another folder backup already writes to this cloud folder. Choose a separate destination.");
        }
        foreach (var profile in BackupProfiles.Where(p => p.UsesBackupBucket(target)))
            foreach (var (prefix, root) in profile.Settings.CustomBackups.Select(f => (f.Prefix, f.SourcePath))
                .Prepend((profile.Settings.Prefix, profile.Settings.RootPath)))
            {
                if (!TransferValidation.FoldersOverlap(prefix, target.Path, true)) continue;
                var relative = target.Path.StartsWith(prefix, StringComparison.Ordinal) ? target.Path[prefix.Length..].Trim('/') : "";
                var mirror = relative.Length == 0 ? root : Core.Sync.PathRules.FullPath(root, relative);
                if (IsNested(plan.Source.Path, mirror) || IsNested(mirror, plan.Source.Path))
                    throw new IOException("This cloud destination syncs back into the selected local folder. Choose a separate destination.");
            }
    }

    internal void RunDueFolderBackups(DateTimeOffset now)
    {
        if (_cloudTransferEngine is null || _lifetime.IsCancellationRequested ||
            Interlocked.Read(ref _manualPauseUntilTicks) > now.UtcTicks || _cloudPauseReason(Settings) is not null) return;
        foreach (var job in CloudTransferJobs.Where(j => j.Plan.IsFolderBackup && j.State == TransferJobState.Completed))
        {
            if (_nextBackupCheck.GetValueOrDefault(job.Plan.Id) > now || Connectors.Issue(job.Plan.Destination.Provider) is not null) continue;
            if (_cloudTransferEngine.BeginBackupPass(job.Plan.Id)) QueueCloudTransferRun(job.Plan.Id);
        }
    }

    internal async Task<string?> ReviewTransferPlanAsync(TransferJobPlan plan, CancellationToken ct)
    {
        TransferValidation.ValidatePlan(plan);
        if (plan.Source.Provider == "local" && plan.Destination.Provider == "local")
            throw new IOException("Choose a cloud service for at least one side of the transfer.");
        CheckTransferConnectors(plan.Source, plan.Destination, plan.Operation);
        if (plan.Source.Provider == plan.Destination.Provider && plan.Source.ContainerId == plan.Destination.ContainerId)
        {
            using var endpoints = await OpenTransferEndpointsAsync(plan, ct);
            return endpoints.NestedDestination;
        }
        return null;
    }

    private async Task RecoverCloudTransfersAsync(CancellationToken ct)
    {
        if (_cloudTransferEngine is null || Interlocked.Exchange(ref _recoveringCloudTransfers, 1) != 0) return;
        try
        {
            await _cloudTransferEngine.ClearCancelledAsync();
            foreach (var profile in BackupProfiles)
                if (await profile.RecoverStoppedBackupAsync(this, ct) is { } jobId)
                    _interruptedCloudTransfers = _interruptedCloudTransfers.Append(jobId).Distinct(StringComparer.Ordinal).ToArray();
            if (_interruptedCloudTransfers.Length == 0) return;
            var unfinished = new List<string>();
            foreach (var id in _interruptedCloudTransfers)
            {
                try
                {
                    if (_userPausedCloudTransfers.ContainsKey(id)) continue;
                    if (CloudTransferJobs.SingleOrDefault(job => job.Plan.Id == id)?.Plan is not { } plan) continue;
                    CheckTransferConnectors(plan.Source, plan.Destination, plan.Operation);
                    if (UsesBackupAccount(plan.Source) || UsesBackupAccount(plan.Destination)) await GetBackupTransferSessionAsync(ct);
                    QueueCloudTransferRun(id, resume: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (ConnectorUnavailableException error)
                {
                    unfinished.Add(id);
                    if (CloudTransferJobs.SingleOrDefault(j => j.Plan.Id == id) is { Error: null })
                    {
                        _cloudTransferEngine.WaitForConnectors(id);
                        AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, id, error.Message));
                    }
                }
                catch (Exception error)
                {
                    unfinished.Add(id);
                    AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, id, "Interrupted cloud transfer needs attention: " + error.Message));
                }
            }
            _interruptedCloudTransfers = unfinished.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", "Interrupted cloud transfer needs attention: " + error.Message)); }
        finally { Interlocked.Exchange(ref _recoveringCloudTransfers, 0); }
    }

    private async Task<string?> RecoverStoppedBackupAsync(ClientController owner, CancellationToken ct)
    {
        if (_storage.LoadCloudBackupStopIntent() is null) return null;
        await _cloudBackupStopGate.WaitAsync(ct);
        try
        {
            if (_storage.LoadCloudBackupStopIntent() is not { } pending) return null;
            ValidateCloudBackupStopIntent(pending);
            CheckTransferConnectors(pending.Plan.Source, pending.Plan.Destination, pending.Plan.Operation);
            if (Settings.Backups.Any(folder => folder.Name.Equals(pending.Name, StringComparison.OrdinalIgnoreCase)))
            {
                using var endpoints = await OpenTransferEndpointsAsync(pending.Plan, ct);
                var review = await PreviewStopBackupAsync(pending.Name, pending.RestorePath, Core.Sync.BackupTransferMode.None, ct);
                await DisableReviewedBackupAsync(review, ct);
            }
            if (!Windows.KnownFolderBackup.GetPath(pending.Name).Equals(pending.RestorePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The interrupted cloud backup stop's Windows location changed. Review it before continuing.");
            ReleaseCloudBackupRoot(pending.Name);
            if (!owner.CloudTransferJobs.Any(job => job.Plan.Id == pending.Plan.Id)) await owner._cloudTransferEngine!.CreateAsync(pending.Plan, ct);
            _storage.ClearCloudBackupStopIntent();
            return pending.Plan.Id;
        }
        finally { _cloudBackupStopGate.Release(); }
    }

    public async Task<string> StopBackupAndStartCloudTransferAsync(Windows.BackupRestoreReview reviewed,
        TransferLocation source, TransferLocation destination, TransferOperation operation, TransferConflictPolicy conflicts,
        IReadOnlyList<string> exclusions, CancellationToken cancellationToken = default, bool includeDestinationContents = false)
    {
        if (reviewed.TransferMode != Core.Sync.BackupTransferMode.None) throw new ArgumentException("Cloud backup stop changes only the Windows mapping.", nameof(reviewed));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _cloudBackupStopGate.WaitAsync(linked.Token);
        try
        {
            var owner = _accountOwner ?? this;
            var engine = owner._cloudTransferEngine ?? throw new IOException("Cloud transfer recovery needs attention.");
            CheckTransferConnectors(source, destination, operation);
            var plan = new TransferJobPlan(Guid.NewGuid().ToString("N"), source, destination, operation, conflicts, exclusions.ToArray(), DateTimeOffset.UtcNow) { IncludeDestinationContents = operation == TransferOperation.Copy && includeDestinationContents };
            var intent = new ClientStorage.CloudBackupStopIntent(reviewed.Folder.Name, reviewed.DestinationPath, plan);
            ValidateCloudBackupStopIntent(intent);
            using var endpoints = await OpenTransferEndpointsAsync(plan, linked.Token);
            _storage.SaveCloudBackupStopIntent(intent);
            ReleaseCloudBackupRoot(intent.Name);
            await DisableReviewedBackupAsync(reviewed, linked.Token);
            await engine.CreateAsync(plan, linked.Token);
            _storage.ClearCloudBackupStopIntent();
            owner.QueueCloudTransferRun(plan.Id);
            return plan.Id;
        }
        finally { _cloudBackupStopGate.Release(); }
    }

    public async Task WaitForCloudTransferAsync(string id, CancellationToken cancellationToken = default)
    {
        if (_accountOwner is not null) { await _accountOwner.WaitForCloudTransferAsync(id, cancellationToken); return; }
        if (_cloudTransferRuns.TryGetValue(id, out var running)) await running.WaitAsync(cancellationToken);
        var job = CloudTransferJobs.Single(item => item.Plan.Id == id);
        if (job.State != TransferJobState.Completed) throw new IOException(job.Error ?? "Cloud transfer is " + job.State.ToString().ToLowerInvariant() + ". Existing Windows folder mapping was retained; finish the job in Activity before enabling this backup.");
    }

    private void ValidateCloudBackupStopIntent(ClientStorage.CloudBackupStopIntent intent)
    {
        TransferValidation.ValidatePlan(intent.Plan);
        var name = Core.Sync.PathRules.ValidateRelative(intent.Name);
        if (name.Contains('/') || intent.Plan.Source != GetB2TransferRoot(Settings.BucketId, Settings.BucketName, Settings.Prefix + name + "/") ||
            intent.Plan.Destination.Provider == "local" || !Path.IsPathFullyQualified(intent.RestorePath) ||
            IsNested(intent.RestorePath, Settings.RootPath) || IsNested(Settings.RootPath, intent.RestorePath))
            throw new IOException("The saved cloud backup stop does not match this account and Windows folder.");
    }

    private void ValidateNativeCloudMove(TransferLocation source, TransferOperation operation)
    {
        foreach (var profile in _backupProfiles.Values) profile.ValidateNativeCloudMove(source, operation);
        if (operation != TransferOperation.Move || !UsesBackupBucket(source)) return;
        static bool Overlaps(string first, string second) => first.StartsWith(second, StringComparison.Ordinal) || second.StartsWith(first, StringComparison.Ordinal);
        var nativePrefixes = Settings.CustomBackups.Select(folder => folder.Prefix).Prepend(Settings.Prefix).ToArray();
        if (!nativePrefixes.Any(prefix => Overlaps(source.Path, prefix))) return;
        var released = _storage.LoadCloudBackupRelinquishedRoots().Any(root => root.RootPath.Equals(Settings.RootPath, StringComparison.OrdinalIgnoreCase) &&
            source.Path.StartsWith(Settings.Prefix + root.RelativePath + "/", StringComparison.Ordinal) &&
            Settings.SelectedExclusions.Contains(new SelectedExclusion(root.RootPath, root.RelativePath, true)));
        if (!released) throw new IOException("This B2 source is still owned by folder sync. Choose Copy, or stop its folder backup and select a cloud destination there before moving these files.");
    }

    private void ReleaseCloudBackupRoot(string name)
    {
        var prior = _storage.LoadCloudBackupRelinquishedRoots();
        var existing = prior.SingleOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && item.RootPath.Equals(Settings.RootPath, StringComparison.OrdinalIgnoreCase));
        var exclusion = new SelectedExclusion(Settings.RootPath, name, true);
        var alreadyPresent = Settings.SelectedExclusions.Contains(exclusion);
        // Persist ownership before settings so a crash cannot start native sync on this source.
        if (existing is null) _storage.SaveCloudBackupRelinquishedRoots(prior.Append(new ClientStorage.CloudBackupRelinquishedRoot(name, Settings.RootPath, name, !alreadyPresent)).ToArray());
        if (!alreadyPresent)
        {
            Settings = Settings with { SelectedExclusions = Settings.SelectedExclusions.Append(exclusion).ToList() };
            _storage.SaveSettings(Settings); _engine?.Configure(Settings);
        }
    }

    private void RestoreReleasedCloudBackupRoots()
    {
        foreach (var root in _storage.LoadCloudBackupRelinquishedRoots().Where(root => root.RootPath.Equals(Settings.RootPath, StringComparison.OrdinalIgnoreCase)))
        {
            if (root.Name != root.RelativePath || root.RelativePath.Contains('/') || root.RelativePath.Contains('\\'))
                throw new InvalidDataException("The stopped cloud backup ownership record has an invalid folder.");
            if (Settings.Backups.Any(folder => folder.Name.Equals(root.Name, StringComparison.OrdinalIgnoreCase))) continue;
            ReleaseCloudBackupRoot(root.Name);
        }
    }

    private void ReclaimCloudBackupRoot(string name)
    {
        var roots = _storage.LoadCloudBackupRelinquishedRoots();
        var reclaim = roots.Where(root => root.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && root.RootPath.Equals(Settings.RootPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (reclaim.Length == 0) return;
        Settings = Settings with { SelectedExclusions = Settings.SelectedExclusions.Where(exclusion => !reclaim.Any(root => root.AddedExclusion &&
            exclusion == new SelectedExclusion(root.RootPath, root.RelativePath, true))).ToList() };
        _storage.SaveSettings(Settings);
        _storage.SaveCloudBackupRelinquishedRoots(roots.Except(reclaim).ToArray());
    }

    private void ValidateCloudBackupReclaim(string name)
    {
        var owner = _accountOwner ?? this;
        if (owner.BackupProfiles.Any(p => p != this && p.Settings.Backups.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))))
            throw new IOException("This Windows folder is already linked to another backup account. Stop its existing Windows folder backup before changing its account.");
        var prefix = Settings.Prefix + Core.Sync.PathRules.ValidateRelative(name) + "/";
        if (owner.CloudTransferJobs.Any(job => job.State != TransferJobState.Completed && job.Plan.Operation == TransferOperation.Move &&
            UsesBackupBucket(job.Plan.Source) &&
            (job.Plan.Source.Path.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(job.Plan.Source.Path, StringComparison.Ordinal))))
            throw new IOException("Finish the B2 move in Activity before enabling this backup again. Its recoverable move still owns the cloud source.");
    }

    private AppSettings PreserveReleasedCloudBackupRoots(AppSettings settings)
    {
        var selected = settings.SelectedExclusions.ToList();
        foreach (var root in _storage.LoadCloudBackupRelinquishedRoots().Where(root => root.RootPath.Equals(settings.RootPath, StringComparison.OrdinalIgnoreCase) &&
            !settings.Backups.Any(folder => folder.Name.Equals(root.Name, StringComparison.OrdinalIgnoreCase))))
        {
            selected.RemoveAll(item => item is not null && string.Equals(item.RootPath, root.RootPath, StringComparison.OrdinalIgnoreCase) && item.RelativePath == root.RelativePath && item.IsFolder);
            selected.Add(new(root.RootPath, root.RelativePath, true));
        }
        return settings with { SelectedExclusions = selected };
    }

    public Task PauseCloudTransferAsync(string id)
    {
        _userPausedCloudTransfers[id] = 0;
        _policyPausedCloudTransfers.TryRemove(id, out _);
        SaveCloudPolicyPauses();
        _globallyPausedCloudTransfers.TryRemove(id, out _);
        return _cloudTransferEngine?.PauseAsync(id) ?? Task.CompletedTask;
    }
    public async Task CancelCloudTransferAsync(string id)
    {
        _userPausedCloudTransfers[id] = 0;
        _policyPausedCloudTransfers.TryRemove(id, out _);
        SaveCloudPolicyPauses();
        _globallyPausedCloudTransfers.TryRemove(id, out _);
        try { if (_cloudTransferEngine is not null) await _cloudTransferEngine.CancelAsync(id); }
        finally { _userPausedCloudTransfers.TryRemove(id, out _); NotifyChanged(force: true); }
    }
    public async Task ResumeCloudTransferAsync(string id, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var job = CloudTransferJobs.SingleOrDefault(item => item.Plan.Id == id);
        if (job is null || job.State is TransferJobState.Completed or TransferJobState.Cancelled) return;
        CheckTransferConnectors(job.Plan.Source, job.Plan.Destination, job.Plan.Operation);
        ValidateNativeCloudMove(job.Plan.Source, job.Plan.Operation);
        if (UsesBackupAccount(job.Plan.Source) || UsesBackupAccount(job.Plan.Destination)) await GetBackupTransferSessionAsync(linked.Token);
        if (_cloudTransferRuns.TryGetValue(id, out var previous))
        {
            await previous.WaitAsync(linked.Token);
            RemoveCloudTransferRun(id, previous);
        }
        _userPausedCloudTransfers.TryRemove(id, out _);
        QueueCloudTransferRun(id, resume: true);
    }

    private void QueueCloudTransferRun(string id, bool resume = false)
    {
        lock (_cloudTransferRunGate)
        {
        if (_cloudTransferEngine is null || _cloudTransferRuns.ContainsKey(id)) return;
        if (_userPausedCloudTransfers.ContainsKey(id)) return;
        if (CloudTransferJobs.SingleOrDefault(job => job.Plan.Id == id)?.Plan is not { } plan) return;
        CheckTransferConnectors(plan.Source, plan.Destination, plan.Operation);
        ValidateNativeCloudMove(plan.Source, plan.Operation);
        var manuallyPaused = Interlocked.Read(ref _manualPauseUntilTicks) > DateTimeOffset.UtcNow.UtcTicks;
        var policyPauseReason = _cloudPauseReason(Settings);
        if (manuallyPaused || policyPauseReason is not null)
        {
            if (manuallyPaused) _globallyPausedCloudTransfers[id] = 0;
            else { _cloudPolicyPauseMessage = policyPauseReason; _policyPausedCloudTransfers[id] = 0; SaveCloudPolicyPauses(); }
            ObserveCloudControl(_cloudTransferEngine.PauseAsync(id));
            return;
        }
        var task = Task.Run(async () =>
        {
            try
            {
                if (resume) await _cloudTransferEngine.ResumeAsync(id, _lifetime.Token);
                else await _cloudTransferEngine.RunAsync(id, _lifetime.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, id, "Cloud transfer stopped: " + error.Message) { TransferJobId = id }); }
        });
        _cloudTransferRuns[id] = task;
        if (_policyPausedCloudTransfers.TryRemove(id, out _)) SaveCloudPolicyPauses();
        _ = task.ContinueWith(_ => { RemoveCloudTransferRun(id, task); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void RemoveCloudTransferRun(string id, Task expected)
    {
        lock (_cloudTransferRunGate)
            if (_cloudTransferRuns.TryGetValue(id, out var current) && ReferenceEquals(current, expected))
                _cloudTransferRuns.TryRemove(id, out _);
    }

    private void CloudTransferChanged(TransferJobSnapshot job)
    {
        if (job.Plan.IsFolderBackup && job.State == TransferJobState.Completed)
            _nextBackupCheck[job.Plan.Id] = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, Settings.PollSeconds));
        if (job.State == TransferJobState.Cancelled) _nextBackupCheck.TryRemove(job.Plan.Id, out _);
        if (job.State == TransferJobState.Completed && _policyPausedCloudTransfers.TryRemove(job.Plan.Id, out _)) SaveCloudPolicyPauses();
        if (job.State == TransferJobState.Cancelled)
        {
            if (_policyPausedCloudTransfers.TryRemove(job.Plan.Id, out _)) SaveCloudPolicyPauses();
            _displayJobs.TryRemove(job.Plan.Id, out _);
            _cloudTransferSnapshots.TryRemove(job.Plan.Id, out _);
            PublishAggregate();
            NotifyChanged(force: true);
            return;
        }
        _displayJobs[job.Plan.Id] = job;
        var live = job.State != TransferJobState.Completed;
        var state = job.State switch
        {
            TransferJobState.Attention => ClientState.Attention,
            TransferJobState.Paused or TransferJobState.Cancelled => ClientState.Paused,
            TransferJobState.Completed => ClientState.UpToDate,
            _ => ClientState.Syncing
        };
        var message = job.Error ?? (job.State == TransferJobState.Completed ? "Cloud transfer completed and verified" :
            job.State == TransferJobState.Discovering ? "Discovering cloud files" : "Cloud transfer " + job.State.ToString().ToLowerInvariant());
        if (job.State == TransferJobState.Paused && _policyPausedCloudTransfers.ContainsKey(job.Plan.Id) && _cloudPolicyPauseMessage is { } reason)
            message = reason;
        var kind = job.Plan.Destination.Provider == "local" ? ActivityKind.Download : ActivityKind.Upload;
        _cloudTransferSnapshots[job.Plan.Id] = new(state, message, live ? (int)Math.Min(int.MaxValue, job.QueuedFiles) : 0,
            TransferredBytes: live ? job.TransferredBytes : 0, TransferTotalBytes: live ? job.TotalBytes : 0)
        {
            TransferTotalKnown = job.DiscoveryComplete,
            UploadBytesPerSecond = live && kind == ActivityKind.Upload ? job.BytesPerSecond : 0,
            DownloadBytesPerSecond = live && kind == ActivityKind.Download ? job.BytesPerSecond : 0,
            ActiveTransfers = live ? job.Items.Count(item => item.State is TransferItemState.Transferring or TransferItemState.Verifying or TransferItemState.DeletingSource) : 0,
            QueuedTransfers = live ? (int)Math.Min(int.MaxValue, job.QueuedFiles) : 0,
            Transfers = live ? job.Items.Where(item => item.State is not (TransferItemState.Completed or TransferItemState.Skipped)).Select(item =>
                new TransferSnapshot(job.Plan.Id + ":" + item.Id, job.Plan.Source.DisplayName + " → " + job.Plan.Destination.DisplayName,
                    item.RelativePath, kind, job.State is TransferJobState.Paused or TransferJobState.Cancelled ? TransferPhase.Paused : item.State switch
                    {
                        TransferItemState.Verifying or TransferItemState.Verified or TransferItemState.DeletingSource => TransferPhase.Verifying,
                        TransferItemState.Transferring => kind == ActivityKind.Upload ? TransferPhase.Uploading : TransferPhase.Downloading,
                        TransferItemState.Attention => TransferPhase.Retrying,
                        _ => TransferPhase.Queued
                    }, item.Bytes, item.TotalBytes) { BytesPerSecond = item.BytesPerSecond }).ToArray() : []
        };
        PublishAggregate();
    }

    private void PauseAllCloudTransfers()
    {
        var jobs = CloudTransferJobs.Where(job => job.State is TransferJobState.Discovering or TransferJobState.Running).ToArray();
        foreach (var job in jobs) _globallyPausedCloudTransfers[job.Plan.Id] = 0;
        ObserveCloudControl(Task.WhenAll(jobs.Select(job => _cloudTransferEngine!.PauseAsync(job.Plan.Id))));
    }
    private void ResumeAllCloudTransfers(bool onlyGlobal = false)
    {
        var ids = onlyGlobal ? _globallyPausedCloudTransfers.Keys.ToArray() :
            CloudTransferJobs.Where(job => job.State == TransferJobState.Paused).Select(job => job.Plan.Id)
                .Concat(_globallyPausedCloudTransfers.Keys).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in ids)
        {
            _globallyPausedCloudTransfers.TryRemove(id, out _);
            ObserveCloudControl(ResumeCloudTransferAsync(id));
        }
    }
    private void ScheduleCloudTransferResume(TimeSpan? duration)
    {
        var generation = Interlocked.Increment(ref _cloudPauseGeneration);
        if (duration is not { } delay) return;
        ObserveCloudControl(Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _lifetime.Token);
                if (generation == Volatile.Read(ref _cloudPauseGeneration)) ResumeAllCloudTransfers(onlyGlobal: true);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        }));
    }
    private async Task RefreshCloudPausePolicyAsync()
    {
        if (_cloudTransferEngine is null || Interlocked.Exchange(ref _refreshingCloudPausePolicy, 1) != 0) return;
        try
        {
            if (!CloudTransferJobs.Any(job => job.State is TransferJobState.Discovering or TransferJobState.Running) && _policyPausedCloudTransfers.IsEmpty) return;
            if (_cloudPauseReason(Settings) is { } pauseReason)
            {
                _cloudPolicyPauseMessage = pauseReason;
                foreach (var job in CloudTransferJobs.Where(job => job.State is TransferJobState.Discovering or TransferJobState.Running))
                {
                    _policyPausedCloudTransfers[job.Plan.Id] = 0;
                    SaveCloudPolicyPauses();
                    await _cloudTransferEngine.PauseAsync(job.Plan.Id);
                }
            }
            else if (Interlocked.Read(ref _manualPauseUntilTicks) <= DateTimeOffset.UtcNow.UtcTicks)
            {
                foreach (var id in _policyPausedCloudTransfers.Keys)
                {
                    await ResumeCloudTransferAsync(id, _lifetime.Token);
                }
            }
        }
        finally { Interlocked.Exchange(ref _refreshingCloudPausePolicy, 0); }
    }
    private void ObserveCloudControl(Task task) => _ = task.ContinueWith(done =>
    {
        AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", "Cloud transfer control needs attention: " + done.Exception!.GetBaseException().Message));
    }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private void SaveCloudPolicyPauses()
    {
        lock (_cloudPolicyPauseStorageGate)
            _storage.SavePolicyPausedCloudTransfers(_policyPausedCloudTransfers.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    private sealed class UserCheckpointProtector : ITransferCheckpointProtector
    {
        // Published checkpoints use this DPAPI entropy; a cosmetic rename must not invalidate resumable jobs.
        public byte[] Protect(byte[] plaintext) => ProtectedData.Protect(plaintext, "CloudBay.TransferCheckpoint.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        public byte[] Unprotect(byte[] ciphertext) => ProtectedData.Unprotect(ciphertext, "CloudBay.TransferCheckpoint.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
    }
}
