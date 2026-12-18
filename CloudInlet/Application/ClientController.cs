using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using CloudInlet.Core;
using CloudInlet.Connectors;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Sync;
using CloudInlet.Windows;
using CloudInlet.Windows.CloudFiles;
using Microsoft.Win32;

namespace CloudInlet.Application;

/// <summary>Only supplied fields change. Account identity and backup ownership are managed by their lifecycle operations.</summary>
public sealed record PreferenceUpdate
{
    public bool? StartAtSignIn { get; init; }
    public bool? FilesOnDemand { get; init; }
    public bool? PauseOnMetered { get; init; }
    public bool? PauseOnBatterySaver { get; init; }
    public int? UploadConcurrency { get; init; }
    public int? DownloadConcurrency { get; init; }
    public UploadMode? UploadMode { get; init; }
    public long? UploadBytesPerSecond { get; init; }
    public long? DownloadBytesPerSecond { get; init; }
    public bool? ReviewRemoteChanges { get; init; }
    public bool? PermanentlyDeleteCloudHistory { get; init; }
    public int? PollSeconds { get; init; }
    public string? Theme { get; init; }
    public CloudInlet.Core.Notifications.NotificationPreferences? Notifications { get; init; }
    public IReadOnlyList<string>? Exclusions { get; init; }
    public IReadOnlyList<SelectedExclusion>? SelectedExclusions { get; init; }
    public IReadOnlyList<GuidedExclusion>? GuidedExclusions { get; init; }
    public IReadOnlyList<string>? DisabledLegacyExclusions { get; init; }
}

public sealed partial class ClientController : IAsyncDisposable
{
    private readonly ClientStorage _storage;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly SemaphoreSlim _windowsFolderGate = new(1, 1);
    private sealed class FolderLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
    private async Task<IDisposable> LockFolderMappingsAsync(CancellationToken token)
    {
        var gate = (_accountOwner ?? this)._windowsFolderGate;
        await gate.WaitAsync(token);
        return new FolderLease(gate);
    }
    private readonly Action<string> _unregisterSyncRoot;
    private readonly bool _manageStartup;
    private readonly Func<AppSettings, string?> _cloudPauseReason;
    private readonly CancellationTokenSource _lifetime = new();
    private IBackupSession? _cloud;
    private WindowsPlaceholderService? _placeholders;
    private SyncEngine? _engine;
    private readonly Task _reconnectLoop;
    private readonly Task _transferPulse;
    private CancellationTokenSource? _transferMaintenanceCancellation;
    private Task? _transferMaintenance;
    private bool _disconnecting;
    private volatile bool _maintenance;
    private readonly ConcurrentDictionary<string, CustomRuntime> _customRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SyncSnapshot> _customSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TransferSnapshot> _hydrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TransferSpeedMeter> _hydrationSpeeds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _hydrationFinalizations = new(StringComparer.Ordinal);
    private readonly TransferSpeedMeter _nativeDownloadSpeed = new();
    private long _nativeDownloadPayload;
    private SyncSnapshot _rootSnapshot = new(ClientState.NotConnected, "Open Cloud services to get started.");
    private readonly object _changedGate = new();
    private readonly object _aggregateGate = new();
    private string? _settingsRecoveryError;
    internal string? SettingsRecoveryError => _settingsRecoveryError;
    internal bool SettingsLoaded { get; }
    private long _lastChange;
    private long _manualPauseUntilTicks;
    public AppSettings Settings { get; private set; } = new();
    public SyncSnapshot Snapshot { get; private set; } = new(ClientState.NotConnected, "Open Cloud services to get started.");
    public bool IsTransferPauseActive => Interlocked.Read(ref _manualPauseUntilTicks) > DateTimeOffset.UtcNow.UtcTicks ||
        Snapshot.State == ClientState.Paused;
    public IReadOnlyList<ActivityEvent> Activity => _storage.Activity;
    public string DiagnosticsPath => _storage.DiagnosticsPath;
    public event EventHandler? Changed;

    public ClientController(ClientStorage? storage = null, Action<string>? unregisterSyncRoot = null, bool manageStartup = true,
        Func<AppSettings, string?>? cloudPauseReason = null, ConnectorManager? connectors = null,
        Func<HttpMessageHandler>? connectorTransport = null, string? backupProfileId = null, ClientController? accountOwner = null)
    {
        _storage = storage ?? new();
        _backupProfileId = backupProfileId;
        _accountOwner = accountOwner;
        _transferBandwidth = accountOwner?._transferBandwidth ?? new();
        _connectorTransport = connectorTransport;
        Connectors = connectors ?? OpenConnectors(_storage.DirectoryPath);
        _unregisterSyncRoot = unregisterSyncRoot ?? global::Windows.Storage.Provider.StorageProviderSyncRootManager.Unregister;
        _manageStartup = manageStartup;
        _cloudPauseReason = cloudPauseReason ?? SystemIntegration.GetPauseReason;
        try
        {
            var saved = _storage.LoadSettings();
            PathRules.ValidateSettings(saved);
            Settings = saved;
            SettingsLoaded = true;
            RecoverBackupIntent();
            RecoverAccountDisconnectIntent();
        }
        catch (Exception error)
        {
            _settingsRecoveryError = error.Message;
            // A damaged recovery journal does not invalidate saved preferences.
            // Keep the validated snapshot visible while writes remain blocked.
            Snapshot = new(ClientState.Attention, "Settings need recovery: " + error.Message);
            _storage.Log(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", Snapshot.Message));
        }
        if (accountOwner is null) { InitializeCloudTransfers(); LoadBackupProfiles(); LoadConnectorRoots(); LoadDrivePlans(); }
        else if (_settingsRecoveryError is null)
        {
            try { InitializeBackupOwnership(); }
            catch (Exception error) { _settingsRecoveryError = error.Message; SetStatus(new(ClientState.Attention, error.Message)); }
        }
        _reconnectLoop = Task.Run(ReconnectAsync);
        _transferPulse = Task.Run(RefreshTransferSpeedsAsync);
    }

    public async Task StartAsync()
    {
        if (_settingsRecoveryError is null && _pendingDisconnectMode is null) StartDriveRecovery();
        await RecoverConnectorRootsAsync(_lifetime.Token);
        foreach (var profile in _backupProfiles.Values.Where(p => p.Settings.IsConfigured))
            await profile.StartAsync();
        if (_pendingDisconnectMode is { } pendingMode)
        {
            if (pendingMode != DisconnectMode.DisconnectOnly && Connectors.Issue("b2") is { } reason)
            { SetStatus(new(ClientState.Paused, reason)); return; }
            await DisconnectAsync(pendingMode, _lifetime.Token);
            return;
        }
        await _operations.WaitAsync(_lifetime.Token);
        try
        {
            EnsureSettingsHealthy();
            if (_disconnecting) return;
            if (!Settings.IsConfigured) { await ReadStartupPreferenceAsync(); return; }
            if (_engine is not null)
            {
                foreach (var folder in Settings.CustomBackups.Where(folder => !_customRoots.ContainsKey(folder.Name)))
                {
                    try { await OpenCustomRootAsync(folder, _lifetime.Token); }
                    catch (Exception error) { _customSnapshots[folder.Name] = new(ClientState.Attention, error.Message); PublishAggregate(); }
                }
                return;
            }
            var credentials = _storage.LoadCredentials();
            if (credentials is null) throw new InvalidDataException("Enter your B2 application key to reconnect this account.");
            if (Connectors.Issue("b2") is { } missing) { SetStatus(new(ClientState.Paused, missing)); return; }
            await ReadStartupPreferenceAsync();
            await OpenConnectionAsync(credentials, Settings, _lifetime.Token);
        }
        catch (Exception error) { await CloseConnectionAsync(); SetStatus(new(ClientState.Attention, error.Message)); }
        finally
        {
            _operations.Release();
            ObserveCloudControl(RecoverCloudTransfersAsync(_lifetime.Token));
        }
    }

    private async Task ReconnectAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _lifetime.Token);
                await RecoverConnectorRootsAsync(_lifetime.Token);
                if (Settings.IsConfigured && !_disconnecting && (_engine is null || _customRoots.Count < Settings.CustomBackups.Count)) await StartAsync();
                if (!_disconnecting)
                {
                    await RecoverCloudTransfersAsync(_lifetime.Token);
                    if (_accountOwner is null)
                    {
                        try { RunDueFolderBackups(DateTimeOffset.UtcNow); }
                        catch (Exception error) { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", "Folder backup check: " + error.Message)); }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private void RecoverBackupIntent()
    {
        if (_storage.LoadBackupIntent() is not { } pending) return;
        var folder = pending.Folder;
        if (!PathRules.FullPath(Settings.RootPath, folder.Name).Equals(folder.DestinationPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The interrupted backup does not match this sync folder.");
        var livePath = KnownFolderBackup.GetPath(folder.Name);
        var restorePath = pending.Enable ? folder.OriginalPath : pending.RestorePath ?? folder.OriginalPath;
        if (!Path.IsPathFullyQualified(restorePath) || IsNested(restorePath, Settings.RootPath) || IsNested(Settings.RootPath, restorePath))
            throw new InvalidDataException("The interrupted backup has an invalid restore location. Its journal was retained.");
        var backups = Settings.Backups.Where(b => b.Name != folder.Name).ToList();
        if (livePath.Equals(folder.DestinationPath, StringComparison.OrdinalIgnoreCase)) backups.Add(folder);
        else if (!livePath.Equals(restorePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Another app changed an interrupted system folder backup. Original journal retained for recovery.");
        var recovered = Settings with { Backups = backups };
        _storage.SaveSettings(recovered);
        Settings = recovered;
        _storage.ClearBackupIntent();
        _storage.Log(new(DateTimeOffset.UtcNow, ActivityKind.Backup, folder.Name, "Recovered the Windows folder mapping after an interrupted backup operation."));
    }

    public async Task ConnectAsync(string keyId, string applicationKey, string bucketName, string rootPath,
        string prefix, CancellationToken cancellationToken = default, string? expectedPhysicalAccount = null)
    {
        EnsureSettingsHealthy();
        if (_pendingDisconnectMode is not null) throw new IOException("Finish the pending account disconnect before changing this connection. Choose Disconnect only to retain local files without downloading.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = operation.Token;
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(applicationKey) || string.IsNullOrWhiteSpace(bucketName))
            throw new ArgumentException("Enter the B2 key ID, application key, and bucket name.");
        rootPath = Path.GetFullPath(rootPath);
        prefix = PathRules.NormalizePrefix(prefix);
        await _operations.WaitAsync(cancellationToken);
        IBackupSession? verified = null;
        if (_accountOwner is not null && !Settings.IsConfigured) Settings = SharedBackupPreferences(Settings, _accountOwner.Settings);
        var previous = Settings;
        B2Credentials? previousCredentials = null;
        var replacing = false;
        var pausedForReconnect = new List<string>();
        try
        {
            var settings = Settings with { KeyId = keyId.Trim(), BucketName = bucketName.Trim(), RootPath = rootPath, Prefix = prefix };
            PathRules.ValidateSettings(settings);
            if ((Settings.Backups.Count > 0 || Settings.CustomBackups.Count > 0) && (!Settings.RootPath.Equals(settings.RootPath, StringComparison.OrdinalIgnoreCase) || Settings.BucketName != settings.BucketName || Settings.Prefix != settings.Prefix))
                throw new IOException("Stop system folder backups before changing the account, bucket, prefix, or sync folder.");
            var credentials = new B2Credentials(settings.KeyId, applicationKey);
            verified = OpenBackup(Connectors, _transferBandwidth, transport: _connectorTransport);
            var (account, bucket) = await verified.ConnectBackupAsync(credentials, settings.BucketName, settings.Prefix, cancellationToken);
            var expected = expectedPhysicalAccount ?? (Settings.IsConfigured ? Settings.AccountId : _backupProfileId is not null ? Settings.PreviousBackupAccountId : null);
            if (expected is not null && account.AccountId != expected)
                throw new IOException("This key belongs to another B2 account. Choose Add account to connect it separately.");
            if (Settings.IsConfigured && (Settings.Backups.Count > 0 || Settings.CustomBackups.Count > 0) &&
                Settings.BucketId != bucket.Id)
                throw new IOException("This bucket has a different identity. Stop its existing folder backups before choosing a new bucket.");
            foreach (var other in (_accountOwner ?? this).BackupProfiles.Where(p => p != this && p.Settings.IsConfigured &&
                p.Settings.AccountId == account.AccountId && p.Settings.BucketId == bucket.Id))
                if (Core.Transfers.TransferValidation.FoldersOverlap(other.Settings.Prefix, settings.Prefix, true))
                    throw new IOException("Another backup account already syncs this B2 bucket and prefix. Choose a separate prefix or edit the saved account.");
            ValidatePersonalRoot(settings.RootPath);
            settings = settings with { AccountId = account.AccountId, BucketId = bucket.Id };
            WindowsPlaceholderService.ValidateRoot(Path.TrimEndingDirectorySeparator(settings.RootPath),
                account.AccountId + ":" + bucket.Id + ":" + settings.Prefix, SyncRootMigrationIdentity.IsCanonical(settings, settings.RootPath));
            if (previous.IsConfigured) previousCredentials = _storage.LoadCredentials();
            await ResetB2CloudTransferConnectionAsync(pausedForReconnect, cancellationToken);
            replacing = true;
            await CloseConnectionAsync();
            var ready = verified;
            verified = null;
            await OpenConnectionAsync(credentials, settings, cancellationToken, ready);
            _storage.SaveCredentials(credentials);
            _storage.SaveSettings(Settings);
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, "", "Connected to Backblaze B2"));
        }
        catch (Exception error)
        {
            if (replacing)
            {
                await CloseConnectionAsync();
                Settings = previous;
                if (previousCredentials is not null)
                {
                    _storage.SaveCredentials(previousCredentials);
                    _storage.SaveSettings(previous);
                    try { await OpenConnectionAsync(previousCredentials, previous, _lifetime.Token); }
                    catch (Exception recovery) { SetStatus(new(ClientState.Attention, "Reconnect the saved account: " + recovery.Message)); }
                }
                else { _storage.ClearCredentials(); }
            }
            if (_engine is null) SetStatus(new(ClientState.Attention, error.Message));
            throw;
        }
        finally
        {
            verified?.Dispose();
            _operations.Release();
            if (_engine is not null) ResumeB2TransfersAfterReconnect(pausedForReconnect);
        }
    }

    private static bool IsFolderArtworkError(Exception error) => error is IOException or UnauthorizedAccessException or
        System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception or ArgumentException;

    private async Task RefreshRootArtworkAsync(string root, string? icon, CancellationToken ct)
    {
        try { await FolderAppearance.SetRootIconAsync(root, icon, ct); }
        catch (Exception error) when (IsFolderArtworkError(error))
        { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, "", "The Explorer folder icon could not be refreshed.")); }
    }

    private async Task OpenConnectionAsync(B2Credentials credentials, AppSettings settings, CancellationToken ct, IBackupSession? verified = null)
    {
        SetStatus(new(ClientState.Connecting, "Connecting to Backblaze B2"));
        var cloud = verified ?? OpenBackup(Connectors, _transferBandwidth, transport: _connectorTransport);
        WindowsPlaceholderService? placeholders = null;
        try
        {
            ConfigureTransport(cloud, settings);
            cloud.ConfigureResumableUploads(Path.Combine(_storage.DirectoryPath, "Uploads"));
            cloud.Diagnostic += (_, message) => AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, "", message));
            ValidatePersonalRoot(settings.RootPath);
            if (verified is null)
            {
                var verifiedAccount = await cloud.ConnectBackupAsync(credentials, settings.BucketName, settings.Prefix, ct);
                settings = settings with { AccountId = verifiedAccount.Account.AccountId, BucketId = verifiedAccount.Bucket.Id };
            }
            CheckConnectorRootOverlap(settings.RootPath,WebStorageScope.Id(WindowsBackupConnector,settings.AccountId,settings.BucketId),settings.Prefix);
            // Each account/root/prefix retains its own baseline across registration loss.
            var stateName = SyncRootMigrationIdentity.StateName(settings, settings.RootPath, settings.Prefix);
            var manifest = new SyncManifest(Path.Combine(_storage.DirectoryPath, "State", stateName + ".sqlite"));
            string? explorerIcon = null;
            try
            {
                var artwork = Connectors.Snapshot.Installed.GetValueOrDefault(WindowsBackupConnector)?.Current.Manifest.LogoPng;
                explorerIcon = await ExplorerRootIcon.CreateAsync(Path.Combine(_storage.DirectoryPath, "ExplorerIcons"),
                    Path.Combine(AppContext.BaseDirectory, "Assets", "CloudInlet-256.png"), artwork, ct);
            }
            catch (Exception error) when (IsFolderArtworkError(error))
            { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, "", "The Explorer connector badge could not be loaded.")); }
            placeholders = new WindowsPlaceholderService();
            placeholders.ConfigureTransferLimits(TransferLimits.For(settings).Downloads);
            await placeholders.ConnectAsync(settings.RootPath, settings.AccountId + ":" + settings.BucketId + ":" + settings.Prefix,
                async (file, offset, length, destination, token) =>
                {
                    await HydrateTrackedAsync(cloud, file, settings.Prefix, BuildInfo.ProductName, offset, length, destination, token,
                        new(settings.RootPath, null, "", settings.BucketId, settings.Prefix),
                        Web.ActivityFor(GetB2TransferRoot(settings.BucketId, settings.BucketName), settings.Prefix,
                            loc => loc.AccountId == settings.AccountId || UsesBackupBucket(loc)));
                }, ct, manifest.PrepareForNewRegistration, SyncRootMigrationIdentity.IsCanonical(settings, settings.RootPath), explorerIcon);
            _cloud = cloud; _placeholders = placeholders; Settings = settings;
            if (explorerIcon is not null)
                await RefreshRootArtworkAsync(settings.RootPath, explorerIcon, ct);
            foreach (var folder in settings.Backups)
            {
                try { await Task.Run(() => FolderAppearance.EnsureKnownFolderAsync(folder, ct), ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, folder.Name, "Folder appearance could not be refreshed. Your backup data was retained.")); }
            }
            try { await cloud.CleanupAbandonedUploadsAsync(ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, "", "Pending upload cleanup will retry when B2 is available.")); }
            var live = Web.ActivityFor(GetB2TransferRoot(settings.BucketId, settings.BucketName), settings.Prefix,
                loc => loc.AccountId == settings.AccountId || UsesBackupBucket(loc));
            _engine = new SyncEngine(cloud, placeholders, manifest, settings,
                Path.Combine(_storage.DirectoryPath, "Recovery"),
                live.Events(value => AddActivity(value with { Location = new(settings.RootPath, null, value.Path, settings.BucketId, settings.Prefix) })),
                live.Status(SetStatus),
                () => SystemIntegration.GetPauseReason(Settings), BuildInfo.ProductName, Web.ChangeFeed(GetB2TransferRoot(settings.BucketId, settings.BucketName)));
            foreach (var folder in settings.CustomBackups)
            {
                try { await OpenCustomRootAsync(folder, ct); }
                catch (Exception error)
                {
                    _customSnapshots[folder.Name] = new(ClientState.Attention, error.Message);
                    AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, folder.Name, "Custom folder backup could not start: " + error.Message));
                }
            }
            if (_disconnecting) _engine.Pause(); else ApplyManualPause(_engine);
            _engine.Start();
            _transferMaintenanceCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _transferMaintenance = Task.Run(() => MaintainUploadCheckpointsAsync(cloud, _transferMaintenanceCancellation.Token));
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            if (placeholders is not null) await placeholders.DisposeAsync();
            cloud.Dispose(); throw;
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        EnsureSettingsHealthy();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = operation.Token;
        PathRules.ValidateSettings(settings);
        await _operations.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Settings.RootPath != settings.RootPath || Settings.Prefix != settings.Prefix ||
                Settings.BucketId != settings.BucketId || Settings.KeyId != settings.KeyId ||
                Settings.BucketName != settings.BucketName || Settings.AccountId != settings.AccountId)
                throw new IOException("Use account setup to change the connection or sync folder.");
            if (!Settings.Backups.SequenceEqual(settings.Backups) || !Settings.CustomBackups.SequenceEqual(settings.CustomBackups))
                throw new IOException("Folder backup changed while these settings were open. Reload settings and use folder backup controls to change those folders.");
            await SavePreferenceUpdateAsync(new()
            {
                StartAtSignIn = settings.StartAtSignIn, FilesOnDemand = settings.FilesOnDemand,
                PauseOnMetered = settings.PauseOnMetered, PauseOnBatterySaver = settings.PauseOnBatterySaver,
                UploadConcurrency = settings.UploadConcurrency, UploadBytesPerSecond = settings.UploadBytesPerSecond,
                DownloadConcurrency = settings.DownloadConcurrency, UploadMode = settings.UploadMode,
                DownloadBytesPerSecond = settings.DownloadBytesPerSecond, PollSeconds = settings.PollSeconds, ReviewRemoteChanges = settings.ReviewRemoteChanges, PermanentlyDeleteCloudHistory = settings.PermanentlyDeleteCloudHistory,
                Theme = settings.Theme, Notifications = settings.Notifications, Exclusions = settings.Exclusions.ToArray(),
                DisabledLegacyExclusions = settings.DisabledLegacyExclusions.ToArray(),
                SelectedExclusions = settings.SelectedExclusions.ToArray(), GuidedExclusions = settings.GuidedExclusions.ToArray()
            });
        }
        finally { _operations.Release(); }
    }

    /// <summary>Atomically merges preference changes with the latest lifecycle state, without reconnecting native roots.</summary>
    public async Task<AppSettings> UpdatePreferencesAsync(PreferenceUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        EnsureSettingsHealthy();
        // The caller may edit its UI collection while this update waits behind a backup operation.
        update = update with { Exclusions = update.Exclusions?.ToArray(), DisabledLegacyExclusions = update.DisabledLegacyExclusions?.ToArray(),
            SelectedExclusions = update.SelectedExclusions?.ToArray(),
            GuidedExclusions = update.GuidedExclusions?.ToArray() };
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _operations.WaitAsync(operation.Token);
        try
        {
            operation.Token.ThrowIfCancellationRequested();
            var saved = await SavePreferenceUpdateAsync(update);
            foreach (var profile in _backupProfiles.Values.Where(p => p.Settings.IsConfigured))
                await profile.UpdatePreferencesAsync(update with { StartAtSignIn = null, SelectedExclusions = null, Theme = null, Notifications = null }, operation.Token);
            return saved;
        }
        finally { _operations.Release(); }
    }

    private static AppSettings SharedBackupPreferences(AppSettings account, AppSettings global) => account with
    {
        FilesOnDemand = global.FilesOnDemand, PauseOnMetered = global.PauseOnMetered, PauseOnBatterySaver = global.PauseOnBatterySaver,
        UploadConcurrency = global.UploadConcurrency, DownloadConcurrency = global.DownloadConcurrency, UploadMode = global.UploadMode,
        UploadBytesPerSecond = global.UploadBytesPerSecond, DownloadBytesPerSecond = global.DownloadBytesPerSecond, PollSeconds = global.PollSeconds, ReviewRemoteChanges = global.ReviewRemoteChanges, PermanentlyDeleteCloudHistory = global.PermanentlyDeleteCloudHistory,
        Exclusions = global.Exclusions.ToList(), DisabledLegacyExclusions = global.DisabledLegacyExclusions.ToList(),
        GuidedExclusions = global.GuidedExclusions.ToList()
    };

    private async Task<AppSettings> SavePreferenceUpdateAsync(PreferenceUpdate update)
    {
        var previous = Settings;
        var settings = previous with
        {
            StartAtSignIn = update.StartAtSignIn ?? previous.StartAtSignIn,
            FilesOnDemand = update.FilesOnDemand ?? previous.FilesOnDemand,
            PauseOnMetered = update.PauseOnMetered ?? previous.PauseOnMetered,
            PauseOnBatterySaver = update.PauseOnBatterySaver ?? previous.PauseOnBatterySaver,
            UploadConcurrency = update.UploadConcurrency ?? previous.UploadConcurrency,
            DownloadConcurrency = update.DownloadConcurrency ?? previous.DownloadConcurrency,
            UploadMode = update.UploadMode ?? previous.UploadMode,
            UploadBytesPerSecond = update.UploadBytesPerSecond ?? previous.UploadBytesPerSecond,
            DownloadBytesPerSecond = update.DownloadBytesPerSecond ?? previous.DownloadBytesPerSecond,
            PollSeconds = update.PollSeconds ?? previous.PollSeconds,
            ReviewRemoteChanges = update.ReviewRemoteChanges ?? previous.ReviewRemoteChanges,
            PermanentlyDeleteCloudHistory = update.PermanentlyDeleteCloudHistory ?? previous.PermanentlyDeleteCloudHistory,
            Theme = update.Theme ?? previous.Theme,
            Notifications = update.Notifications ?? previous.Notifications,
            Exclusions = update.Exclusions?.ToList() ?? previous.Exclusions,
            DisabledLegacyExclusions = update.DisabledLegacyExclusions?.ToList() ?? previous.DisabledLegacyExclusions,
            SelectedExclusions = update.SelectedExclusions?.ToList() ?? previous.SelectedExclusions,
            GuidedExclusions = update.GuidedExclusions?.ToList() ?? previous.GuidedExclusions
        };
        settings = PreserveReleasedCloudBackupRoots(settings);
        PathRules.ValidateSettings(settings);
        var transferChanged = previous.UploadConcurrency != settings.UploadConcurrency || previous.DownloadConcurrency != settings.DownloadConcurrency || previous.UploadMode != settings.UploadMode ||
            previous.UploadBytesPerSecond != settings.UploadBytesPerSecond || previous.DownloadBytesPerSecond != settings.DownloadBytesPerSecond;
        // Bandwidth is applied by the shared transport; changing it should not schedule another file scan.
        // Concurrency also changes the engine's parallel work scheduling.
        var syncChanged = previous.UploadConcurrency != settings.UploadConcurrency || previous.DownloadConcurrency != settings.DownloadConcurrency || previous.UploadMode != settings.UploadMode || previous.FilesOnDemand != settings.FilesOnDemand ||
            previous.PauseOnMetered != settings.PauseOnMetered || previous.PauseOnBatterySaver != settings.PauseOnBatterySaver ||
            previous.ReviewRemoteChanges != settings.ReviewRemoteChanges || previous.PermanentlyDeleteCloudHistory != settings.PermanentlyDeleteCloudHistory || previous.PollSeconds != settings.PollSeconds || !previous.Exclusions.SequenceEqual(settings.Exclusions) ||
            !previous.DisabledLegacyExclusions.SequenceEqual(settings.DisabledLegacyExclusions) ||
            !previous.SelectedExclusions.SequenceEqual(settings.SelectedExclusions) || !previous.GuidedExclusions.SequenceEqual(settings.GuidedExclusions);
        var startupChanged = previous.StartAtSignIn != settings.StartAtSignIn;
        if (!transferChanged && !syncChanged && !startupChanged && previous.Theme == settings.Theme && previous.Notifications == settings.Notifications) return previous;

        if (startupChanged && _manageStartup && UpdateInstallation.IsPackaged)
        {
            var startup = await global::Windows.ApplicationModel.StartupTask.GetAsync(BuildInfo.StartupTaskId);
            var wasEnabled = startup.State is global::Windows.ApplicationModel.StartupTaskState.Enabled or global::Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
            await ConfigureStartupAsync(settings.StartAtSignIn, userRequested: true);
            try { _storage.SaveSettings(settings); }
            catch
            {
                await ConfigureStartupAsync(wasEnabled);
                throw;
            }
        }
        else if (startupChanged && _manageStartup)
        {
            // Restore the actual registry value, including its type, if the durable settings write fails.
            // Recreating it from the old preference could overwrite a startup entry changed outside the app.
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            var previousStartup = new[] { BuildInfo.StartupRegistryName, BuildInfo.LegacyStartupRegistryName }.Select(name =>
            {
                var existed = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
                return (Name: name, Existed: existed,
                    Value: existed ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null,
                    Kind: existed ? key.GetValueKind(name) : RegistryValueKind.String);
            }).ToArray();
            try
            {
                await ConfigureStartupAsync(settings.StartAtSignIn);
                _storage.SaveSettings(settings);
            }
            catch (Exception error)
            {
                try
                {
                    foreach (var registration in previousStartup)
                    {
                        if (registration.Existed) key.SetValue(registration.Name, registration.Value!, registration.Kind);
                        else key.DeleteValue(registration.Name, throwOnMissingValue: false);
                    }
                }
                catch (Exception rollback)
                {
                    throw new IOException("Preferences could not be saved, and Windows startup could not be restored. Check the Windows startup setting.",
                        new AggregateException(error, rollback));
                }
                throw;
            }
        }
        else _storage.SaveSettings(settings);

        Settings = settings;
        if (transferChanged)
        {
            var limits = TransferLimits.For(settings);
            _cloudTransferEngine?.ConfigureWorkers(Math.Max(limits.Uploads, limits.Downloads));
            _transferBandwidth.ConfigureRequestLimits(limits.Uploads, limits.Downloads);
            _transferBandwidth.Configure(settings.UploadBytesPerSecond, settings.DownloadBytesPerSecond);
            if (_cloud is { } cloud) ConfigureTransport(cloud, settings);
            if (_cloudTransferB2 is { } transferCloud) ConfigureTransport(transferCloud, settings);
            foreach (var client in _oneDriveClients.Values) ConfigureOneDriveTransport(client, settings);
            var downloadWorkers = TransferLimits.For(settings).Downloads;
            _placeholders?.ConfigureTransferLimits(downloadWorkers);
            foreach (var runtime in _customRoots.Values) runtime.Placeholders.ConfigureTransferLimits(downloadWorkers);
        }
        if (syncChanged)
        {
            _engine?.Configure(settings);
            foreach (var runtime in _customRoots.Values) runtime.Engine.Configure(CustomSettings(runtime.Folder));
            foreach(var plan in ConnectorRoots)
                if (_connectorRoots.TryGetValue(plan.Id,out var runtime)) runtime.Engine.Configure(ConnectorSettings(plan));
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return settings;
    }

    public async Task SetBackupAsync(string name, bool enabled, CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = operation.Token;
        using var mapping = await LockFolderMappingsAsync(cancellationToken);
        await _operations.WaitAsync(cancellationToken);
        try
        {
            if (!Settings.IsConfigured || _engine is null) throw new IOException("Connect your B2 account before enabling system folder backup.");
            var current = Settings.Backups.SingleOrDefault(b => b.Name == name);
            if ((current is not null) == enabled) return;
            if (enabled) ValidateCloudBackupReclaim(name);
            var systemSource = enabled ? KnownFolderBackup.GetPath(name) : current!.DestinationPath;
            if (Settings.CustomBackups.Any(folder => IsNested(folder.SourcePath, systemSource)))
                throw new IOException("A custom backup is inside this system folder. Stop that custom backup before changing the Windows folder location.");
            _maintenance = true;
            await _engine.QuiesceAsync(cancellationToken);
            var folders = Settings.Backups.ToList();
            if (enabled)
            {
                // Persist intent before Windows redirection so an interrupted operation can be recovered.
                var intent = new BackupFolder(name, KnownFolderBackup.GetPath(name), PathRules.FullPath(Settings.RootPath, name));
                _storage.SaveBackupIntent(intent, true);
                var folder = await Task.Run(() => KnownFolderBackup.EnableAsync(name, Settings.RootPath, cancellationToken), cancellationToken);
                folders.Add(folder);
                Settings = Settings with { Backups = folders };
                _storage.SaveSettings(Settings);
                ReclaimCloudBackupRoot(name);
                _storage.ClearBackupIntent();
            }
            else
            {
                _storage.SaveBackupIntent(current!, false);
                await Task.Run(() => KnownFolderBackup.DisableAsync(current!, cancellationToken), cancellationToken);
                folders.Remove(current!);
                Settings = Settings with { Backups = folders };
                _storage.SaveSettings(Settings);
                _storage.ClearBackupIntent();
            }
            _engine.Configure(Settings);
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Backup, name, enabled ? "System folder backup enabled" : "System folder restored to its local location. Cloud copy retained.")
            { Location = MainActivityLocation(name) });
        }
        finally { EndMaintenance(resume: true); _operations.Release(); }
    }

    private AppSettings CustomSettings(CustomBackupFolder folder) => Settings with
    { RootPath = folder.SourcePath, Prefix = folder.Prefix, Backups = [], CustomBackups = [] };
    private static bool IsNested(string path, string parent) => Path.GetFullPath(path).Equals(Path.GetFullPath(parent), StringComparison.OrdinalIgnoreCase) ||
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private CustomRuntime GetCustom(string name) => _customRoots.TryGetValue(name, out var runtime) ? runtime :
        throw new IOException("This custom backup is unavailable. Check its folder location and reconnect.");

    private async Task OpenCustomRootAsync(CustomBackupFolder folder, CancellationToken ct)
    {
        if (_cloud is null) throw new IOException("Connect your B2 account first.");
        if (!Directory.Exists(folder.SourcePath)) throw new DirectoryNotFoundException("The custom backup folder is unavailable. No deletions were sent to B2.");
        ValidatePersonalRoot(folder.SourcePath);
        CheckConnectorRootOverlap(folder.SourcePath,WebStorageScope.Id(WindowsBackupConnector,Settings.AccountId,Settings.BucketId),folder.Prefix);
        // Retain declined legacy namespaces and reopen explicitly migrated ones using the saved prefix.
        if (!PathRules.IsValidCustomBackupPrefix(Settings.Prefix, folder.Name, folder.Prefix)) throw new InvalidDataException("Custom backup settings contain an unexpected cloud prefix.");
        var placeholders = new WindowsPlaceholderService();
        placeholders.ConfigureTransferLimits(TransferLimits.For(Settings).Downloads);
        try
        {
            var cloud = _cloud;
            var activitySettings = Settings;
            var identity = Settings.AccountId + "|" + Settings.BucketId + "|" + folder.Prefix + "|" + folder.SourcePath.ToUpperInvariant();
            var stateName = SyncRootMigrationIdentity.StateName(Settings, folder.SourcePath, folder.Prefix);
            var manifest = new SyncManifest(Path.Combine(_storage.DirectoryPath, "State", stateName + ".sqlite"));
            await placeholders.ConnectAsync(folder.SourcePath, Settings.AccountId + ":" + Settings.BucketId + ":" + folder.Prefix,
                async (file, offset, length, destination, token) =>
                {
                    await HydrateTrackedAsync(cloud, file, folder.Prefix, folder.Name, offset, length, destination, token,
                        new(folder.SourcePath, folder.Name, "", activitySettings.BucketId, folder.Prefix),
                        Web.ActivityFor(GetB2TransferRoot(activitySettings.BucketId, activitySettings.BucketName), folder.Prefix,
                            loc => loc.AccountId == activitySettings.AccountId || UsesBackupBucket(loc)));
                }, ct, manifest.PrepareForNewRegistration, SyncRootMigrationIdentity.IsCanonical(Settings, folder.SourcePath));
            var live = Web.ActivityFor(GetB2TransferRoot(activitySettings.BucketId, activitySettings.BucketName), folder.Prefix,
                loc => loc.AccountId == activitySettings.AccountId || UsesBackupBucket(loc));
            var engine = new SyncEngine(cloud, placeholders, manifest, CustomSettings(folder),
                Path.Combine(_storage.DirectoryPath, "Recovery", folder.Name),
                live.Events(value => AddActivity(value with { Path = folder.Name + "/" + value.Path,
                    Location = new(folder.SourcePath, folder.Name, value.Path, activitySettings.BucketId, folder.Prefix) })),
                live.Status(value => { _customSnapshots[folder.Name] = value; PublishAggregate(); }),
                () => SystemIntegration.GetPauseReason(Settings), folder.Name, Web.ChangeFeed(GetB2TransferRoot(Settings.BucketId, Settings.BucketName)));
            if (!_customRoots.TryAdd(folder.Name, new(folder, placeholders, engine)))
                throw new IOException("A custom backup with this name is already active.");
            try { if (_disconnecting) engine.Pause(); else ApplyManualPause(engine); engine.Start(); }
            catch { _customRoots.TryRemove(folder.Name, out _); await engine.DisposeAsync(); throw; }
        }
        catch { await placeholders.DisposeAsync(); throw; }
    }

    public async Task AddCustomBackupAsync(string sourcePath, string name, CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = operation.Token;
        name = PathRules.ValidateRelative(name.Trim());
        if (name.Contains('/') || name.Length > 64 || name.StartsWith(".cloudbay", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".cloudinlet", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a backup name of at most 64 characters without path separators.");
        sourcePath = Path.GetFullPath(sourcePath);
        ValidatePersonalRoot(sourcePath);
        using var mapping = await LockFolderMappingsAsync(cancellationToken);
        await _operations.WaitAsync(cancellationToken);
        try
        {
            EnsureConnected();
            if (Settings.CustomBackups.Any(folder => folder.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new IOException("A backup with this name already exists.");
            foreach (var other in (_accountOwner ?? this).BackupProfiles.Where(p => p != this && p.Settings.IsConfigured))
                if (other.Settings.CustomBackups.Select(f => f.SourcePath).Prepend(other.Settings.RootPath)
                    .Any(path => IsNested(sourcePath, path) || IsNested(path, sourcePath)))
                    throw new IOException("This local folder is already used by another backup account.");
            var folder = new CustomBackupFolder(name, sourcePath, Settings.Prefix + ".cloudinlet-backups/" + name + "/");
            // Save intent first: a crash after registration will reconnect the same source and prefix.
            var previous = Settings;
            Settings = Settings with { CustomBackups = [..Settings.CustomBackups, folder] };
            _storage.SaveSettings(Settings);
            try { await OpenCustomRootAsync(folder, cancellationToken); }
            catch { Settings = previous; _storage.SaveSettings(Settings); throw; }
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Backup, name, "Custom folder backup enabled in its existing Windows location.")
            { Location = new(sourcePath, name, "", Settings.BucketId, folder.Prefix) });
        }
        finally { _operations.Release(); }
    }

    public async Task RemoveCustomBackupAsync(string name, CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cancellationToken = operation.Token;
        await _operations.WaitAsync(cancellationToken);
        try
        {
            if (!_customRoots.ContainsKey(name))
            {
                var folder = Settings.CustomBackups.SingleOrDefault(folder => folder.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new IOException("This custom backup is no longer configured.");
                await OpenCustomRootAsync(folder, cancellationToken);
            }
            var root = GetCustom(name);
            _maintenance = true;
            await root.Engine.QuiesceAsync(cancellationToken);
            await root.Placeholders.PrepareForUnregisterAsync(cancellationToken);
            var registration = root.Placeholders.RegistrationId;
            await root.Engine.DisposeAsync(); await root.Placeholders.DisposeAsync();
            _customRoots.TryRemove(name, out _); _customSnapshots.TryRemove(name, out _);
            try { if (registration is not null) _unregisterSyncRoot(registration); }
            catch (Exception error)
            {
                _customSnapshots[name] = new(ClientState.Attention, "Stopping this backup needs a retry: " + error.Message);
                PublishAggregate();
                throw;
            }
            Settings = Settings with { CustomBackups = Settings.CustomBackups.Where(folder => !folder.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList() };
            _storage.SaveSettings(Settings);
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Backup, name, "Custom backup stopped. All local files and B2 versions were retained."));
            PublishAggregate();
        }
        finally { EndMaintenance(resume: true); _operations.Release(); }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default) => DisconnectAsync(DisconnectMode.DisconnectOnly, cancellationToken);

    public void Pause(TimeSpan? duration = null)
    {
        foreach (var profile in _backupProfiles.Values) profile.Pause(duration);
        Interlocked.Exchange(ref _manualPauseUntilTicks, duration.HasValue ? (DateTimeOffset.UtcNow + duration.Value).UtcTicks : long.MaxValue);
        _engine?.Pause(duration); foreach (var root in _customRoots.Values) root.Engine.Pause(duration);
        foreach (var root in _connectorRoots.Values) root.Engine.Pause(duration);
        PauseAllCloudTransfers();
        ScheduleCloudTransferResume(duration);
        NotifyChanged();
    }
    public void Resume()
    {
        foreach (var profile in _backupProfiles.Values) profile.Resume();
        if (_pendingDisconnectMode is not null)
        {
            SetStatus(new(ClientState.Attention, "Finish the pending account disconnect before resuming native sync."));
            return;
        }
        Interlocked.Exchange(ref _manualPauseUntilTicks, 0);
        Interlocked.Increment(ref _cloudPauseGeneration);
        ResumeAllCloudTransfers();
        NotifyChanged();
        if (_maintenance) return;
        _engine?.Resume(); foreach (var root in _customRoots.Values) root.Engine.Resume();
        foreach (var root in _connectorRoots.Values) root.Engine.Resume();
    }
    private bool ApplyManualPause(SyncEngine engine)
    {
        var until = Interlocked.Read(ref _manualPauseUntilTicks);
        var remaining = until - DateTimeOffset.UtcNow.UtcTicks;
        if (until == long.MaxValue) { engine.Pause(); return true; }
        if (remaining > 0) { engine.Pause(TimeSpan.FromTicks(remaining)); return true; }
        return false;
    }
    private void EndMaintenance(bool resume)
    {
        if (!_maintenance) return;
        _maintenance = false;
        foreach (var engine in _customRoots.Values.Select(root => root.Engine).Prepend(_engine).OfType<SyncEngine>())
            if (!ApplyManualPause(engine) && resume) engine.Resume();
    }
    private IEnumerable<SyncEngine> SyncEngines => BackupProfiles.SelectMany(p =>
        p._customRoots.Values.Select(r => r.Engine).Prepend(p._engine).OfType<SyncEngine>()
            .Concat(p._connectorRoots.Values.Select(r => r.Engine)));

    // Keep actionable items available even when many successes rotate the history log.
    private readonly ConcurrentDictionary<Guid, ActivityEvent> _activeIssues = new();
    private int _eventsUntilCleanup = 512;
    internal IReadOnlyDictionary<Guid, ActivityEvent> ActiveSyncIssues()
    {
        var result = new Dictionary<Guid, ActivityEvent>();
        foreach (var engine in SyncEngines)
        {
            if (engine.PendingReviewId is { } review && _activeIssues.TryGetValue(review, out var item))
                result[review] = item;
            if (engine.IsPaused) continue;
            foreach (var id in engine.PendingRetryIds)
                if (_activeIssues.TryGetValue(id, out var issue)) result[id] = issue;
        }
        return result;
    }

    internal bool RetryActivity(Guid id) => SyncEngines.Any(engine => engine.Retry(id));

    internal IEnumerable<(SyncEngine Engine, string Relative)> LocalOnlyItems() =>
        SyncEngines.SelectMany(engine => engine.LocalOnly.Select(relative => (engine, relative)));

    internal IEnumerable<Guid> PendingLocalCopyDecisions() =>
        SyncEngines.Where(engine => !engine.IsPaused).Select(engine => engine.PendingLocalCopyDecision).OfType<Guid>();

    internal IReadOnlyList<(SyncEngine Engine, SyncEngine.DeletionReview Review)> PendingDeletionReviews() =>
        SyncEngines
            .Select(engine => (Engine: engine, Review: engine.CaptureDeletionReview()))
            .Where(item => item.Review is not null).Select(item => (item.Engine, item.Review!)).ToArray();

    public Task SyncNowAsync() => _pendingDisconnectMode is not null
        ? Task.FromException(new IOException("Finish the pending account disconnect before syncing this account."))
        : Task.WhenAll(new[] { _engine?.SyncNowAsync(_lifetime.Token) ?? Task.CompletedTask }
        .Concat(_customRoots.Values.Select(root => root.Engine.SyncNowAsync(_lifetime.Token)))
        .Concat(_connectorRoots.Values.Select(root => root.Engine.SyncNowAsync(_lifetime.Token)))
        .Concat(_backupProfiles.Values.Where(p => p.Settings.IsConfigured).Select(p => p.SyncNowAsync())));
    public void LaunchFolder(string? backupName = null) => SystemIntegration.OpenFolder(backupName is null ? Settings.RootPath : GetCustom(backupName).Folder.SourcePath);
    public Task<IReadOnlyList<CloudObject>> GetVersionsAsync(string relativePath, string? backupName = null)
    {
        EnsureConnected();
        PathRules.ValidateRelative(relativePath.Replace('\\', '/'));
        var prefix = backupName is null ? Settings.Prefix : GetCustom(backupName).Folder.Prefix;
        return _cloud!.VersionsAsync(Settings.BucketId, prefix + relativePath.Replace('\\', '/'), _lifetime.Token);
    }
    public async Task RestoreVersionAsync(CloudObject version, string? backupName = null)
    {
        EnsureConnected();
        var settings = Settings;
        var folder = backupName is null ? null : GetCustom(backupName).Folder;
        var prefix = folder?.Prefix ?? settings.Prefix;
        var relative = PathRules.FromKey(version.Key, prefix);
        await _cloud!.RestoreAsync(settings.BucketId, version, _lifetime.Token);
        AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Restore, version.Key, "A previous B2 version was restored")
        { Location = new(folder?.SourcePath ?? settings.RootPath, folder?.Name, relative, settings.BucketId, prefix) });
        var engine = backupName is null ? _engine! : GetCustom(backupName).Engine;
        await engine.RefreshPathsAsync([relative], _lifetime.Token);
    }
    public Task SetPinAsync(string relativePath, PinMode mode, string? backupName = null)
    {
        EnsureConnected(); var root = backupName is null ? null : GetCustom(backupName);
        return (root?.Placeholders ?? _placeholders!).SetPinAsync(PathRules.FullPath(root?.Folder.SourcePath ?? Settings.RootPath, relativePath.Replace('\\', '/')), mode, _lifetime.Token);
    }
    public Task FreeSpaceAsync(string relativePath, string? backupName = null)
    {
        EnsureConnected(); var root = backupName is null ? null : GetCustom(backupName);
        return (root?.Placeholders ?? _placeholders!).FreeSpaceAsync(PathRules.FullPath(root?.Folder.SourcePath ?? Settings.RootPath, relativePath.Replace('\\', '/')), _lifetime.Token);
    }
    private void EnsureConnected()
    { if (_cloud is null || _placeholders is null) throw new IOException("Connect your B2 account first."); }
    private Task ConfigureStartupAsync(bool enabled, bool userRequested = false)
    {
        return _manageStartup ? SystemIntegration.ConfigureStartupAsync(enabled, userRequested) : Task.CompletedTask;
    }

    private async Task ReadStartupPreferenceAsync()
    {
        if (!_manageStartup) return;
        try
        {
            // The installer, Task Manager, or Windows Settings may have changed
            // this choice while CloudBay was closed. Startup reads that choice;
            // only an explicit preference change writes it back to Windows.
            var enabled = await SystemIntegration.IsStartupEnabledAsync();
            if (Settings.StartAtSignIn == enabled) return;
            var settings = Settings with { StartAtSignIn = enabled };
            if (_settingsRecoveryError is null) _storage.SaveSettings(settings);
            Settings = settings;
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        { _storage.Log(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", "Windows startup could not be read: " + error.Message)); }
    }

    private void EnsureSettingsHealthy()
    {
        if (_settingsRecoveryError is not null)
            throw new IOException("Settings are read-only until recovery is complete. " + _settingsRecoveryError +
                " Review the saved files in " + _storage.DirectoryPath + " before restarting CloudInlet.");
    }
    private static void ValidatePersonalRoot(string sourcePath)
    {
        var protectedLocations = new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) };
        if (protectedLocations.Any(path => path.Length > 0 && (IsNested(sourcePath, path) || IsNested(path, sourcePath))))
            throw new IOException("Choose a personal data folder. Windows, installed programs, and the live application profile require a system backup tool.");
    }
    private void SetStatus(SyncSnapshot value) { _rootSnapshot = value; PublishAggregate(); }
    private void PublishAggregate()
    {
        lock (_aggregateGate)
        {
        var hydrations = _hydrations.Values.Select(item => item with
        {
            BytesPerSecond = item.Phase == TransferPhase.Downloading && _hydrationSpeeds.TryGetValue(item.Id, out var speed)
                ? speed.BytesPerSecond : 0
        }).ToArray();
        var all = _customSnapshots.Select(pair => (Name: pair.Key, Snapshot: pair.Value))
            .Concat(_connectorSnapshots.Select(pair => (Name: pair.Key, Snapshot: pair.Value)))
            .Concat(_backupProfiles.Values.Where(p => p.Settings.IsConfigured).Select(p => (Name: p.Settings.BucketName, Snapshot: p.Snapshot)))
            .Concat(_cloudTransferSnapshots.Select(pair => (Name: "Cloud transfer", Snapshot: pair.Value)))
            .Prepend((Name: "", Snapshot: _rootSnapshot)).ToArray();
        static int Rank(ClientState state) => state switch { ClientState.Attention => 6, ClientState.Offline => 5,
            ClientState.Connecting => 4, ClientState.Syncing => 3, ClientState.Paused => 2, ClientState.NotConnected => 0, _ => 1 };
        var selected = all.MaxBy(item => Rank(item.Snapshot.State));
        var deletions = all.Select(item => item.Snapshot.DeletionItem).OfType<TransferSnapshot>()
            .Concat(all.SelectMany(item => item.Snapshot.AdditionalDeletions)).ToArray();
        var message = selected.Snapshot.Message;
        var reviewed = all.Where(item => item.Snapshot.Message.StartsWith("Review required:", StringComparison.Ordinal)).ToArray();
        var pending = all.Sum(item => item.Snapshot.Pending);
        if (reviewed.Length > 0)
        {
            pending = reviewed.Sum(item => item.Snapshot.Pending);
            message = $"Review required: {pending:N0} {(pending == 1 ? "change" : "changes")} in {reviewed.Length:N0} sync {(reviewed.Length == 1 ? "folder" : "folders")} awaiting approval.";
        }
        else if (selected.Name.Length > 0) message = selected.Name + ": " + message;
        var previous = Snapshot;
        Snapshot = selected.Snapshot with { Message = message, Pending = pending,
            FileCount = all.Sum(item => item.Snapshot.FileCount), CloudBytes = all.Sum(item => item.Snapshot.CloudBytes),
            LocalBytes = all.Sum(item => item.Snapshot.LocalBytes),
            TransferTotalBytes = all.Sum(item => item.Snapshot.TransferTotalBytes) + hydrations.Sum(item => item.TotalBytes),
            TransferredBytes = all.Sum(item => item.Snapshot.TransferredBytes) + hydrations.Sum(item => item.Bytes),
            TransferTotalKnown = all.All(item => item.Snapshot.TransferTotalKnown),
            UploadBytesPerSecond = all.Sum(item => item.Snapshot.UploadBytesPerSecond),
            DownloadBytesPerSecond = all.Sum(item => item.Snapshot.DownloadBytesPerSecond) +
                (hydrations.Any(item => item.Phase == TransferPhase.Downloading) ? _nativeDownloadSpeed.BytesPerSecond : 0),
            Transfers = deletions.Concat(hydrations).Concat(all.SelectMany(item => item.Snapshot.Transfers))
                .OrderBy(item => item.Phase is TransferPhase.Queued or TransferPhase.Paused or TransferPhase.Retrying ? 1 : 0).Take(256).ToArray(),
            ActiveTransfers = deletions.Length + all.Sum(item => item.Snapshot.ActiveTransfers) + hydrations.Count(item => item.Phase != TransferPhase.Queued),
            QueuedTransfers = all.Sum(item => item.Snapshot.QueuedTransfers) + hydrations.Count(item => item.Phase == TransferPhase.Queued) };
        if (_hydrations.Count > 0 && Snapshot.State is not (ClientState.Attention or ClientState.Offline or ClientState.Paused))
            Snapshot = Snapshot with { State = ClientState.Syncing, Message = "Downloading your files" };
        NotifyChanged(previous.State != Snapshot.State || previous.Pending != Snapshot.Pending);
        }
    }
    private void NotifyChanged(bool force = true)
    {
        lock (_changedGate)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!force && System.Diagnostics.Stopwatch.GetElapsedTime(_lastChange, now) < TimeSpan.FromMilliseconds(250)) return;
            _lastChange = now;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private void AddActivity(ActivityEvent value)
    {
        if (value.SyncActionId is { } id)
        {
            if (Interlocked.Decrement(ref _eventsUntilCleanup) <= 0)
            {
                Interlocked.Exchange(ref _eventsUntilCleanup, 256);
                var previous = _activeIssues.Keys;
                var current = SyncEngines.SelectMany(e => e.PendingRetryIds.Append(e.PendingReviewId ?? Guid.Empty)).ToHashSet();
                foreach (var old in previous)
                    if (!current.Contains(old)) _activeIssues.TryRemove(old, out _);
            }
            _activeIssues[id] = value;
        }
        if (!_storage.Log(value)) return;
        _accountOwner?.AddActivity(value);
        NotifyChanged();
    }
    private ActivityLocation MainActivityLocation(string relativePath)
    {
        var settings = Settings;
        return new(settings.RootPath, null, relativePath, settings.BucketId, settings.Prefix);
    }
    private static void ConfigureTransport(IBackupSession cloud, AppSettings settings)
    {
        var limits = TransferLimits.For(settings);
        cloud.Configure(settings.UploadBytesPerSecond, settings.DownloadBytesPerSecond, limits.Uploads, limits.Downloads);
    }

    private async Task HydrateTrackedAsync(ICloudStore cloud, CloudObject file, string prefix, string rootName,
        long offset, long length, Stream destination, CancellationToken token, ActivityLocation? location, WebWorkspace.ActivityPublisher live)
    {
        var relative = destination is HydrationStream { RelativePath: { Length: > 0 } currentPath }
            ? currentPath : file.Key.StartsWith(prefix, StringComparison.Ordinal) ? file.Key[prefix.Length..] : file.Key;
        location = location is null ? null : location with { RelativePath = relative };
        using var control = new CloudOperationControl(token);
        token = control.Token;

        var id = "hydrate|" + rootName + "|" + file.FileId + "|" + Guid.NewGuid().ToString("N");
        var speed = new TransferSpeedMeter();
        long previousBytes = 0;
        void PublishHydration()
        {
            if (_hydrations.TryGetValue(id, out var current)) live.Publish(current);
            PublishAggregate();
        }
        control.Changed += PublishHydration;
        _hydrationSpeeds[id] = speed;
        _hydrations[id] = new(id, rootName, relative, ActivityKind.Download, TransferPhase.Queued, 0, length) { LocalRoot = location?.RootPath, Control = control };
        PublishHydration();
        var admitted = false;
        var awaitingValidation = destination is HydrationStream;
        if (destination is HydrationStream native)
        {
            // Monitor before transport starts: a failed transport checksum can trigger
            // a successful CFAPI restart. Only the service's final validation outcome
            // decides whether this attempt is completed, cancelled, or a real error.
            var completion = FinalizeNativeHydrationAsync(id, rootName, relative, length, native.ValidationCompletion, location, live);
            _hydrationFinalizations[id] = completion;
            _ = completion.ContinueWith(_ => _hydrationFinalizations.TryRemove(id, out var removed),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        try
        {
            await TransferResources.NativeHydration.WaitAsync(token);
            admitted = true;
            await control.WaitAsync(token);
            await cloud.DownloadAsync(file, destination, offset, length, new HydrationProgress(control, value =>
            {
                var previous = Interlocked.Exchange(ref previousBytes, value.Bytes);
                if (value.IsBaseline)
                {
                    speed.Reset(value.Bytes);
                    lock (_aggregateGate)
                        if (_nativeDownloadPayload == 0) _nativeDownloadSpeed.Reset(0);
                }
                else
                {
                    speed.Sample(value.Bytes);
                    lock (_aggregateGate)
                    {
                        _nativeDownloadPayload += Math.Max(0, value.Bytes - previous);
                        _nativeDownloadSpeed.Sample(_nativeDownloadPayload);
                    }
                }
                _hydrations[id] = new(id, rootName, relative, ActivityKind.Download, TransferPhase.Downloading,
                    value.Bytes, value.TotalBytes) { LocalRoot = location?.RootPath, Control = control };
                PublishHydration();
            }), token);
            _hydrations[id] = new(id, rootName, relative, ActivityKind.Download, TransferPhase.Verifying, length, length) { LocalRoot = location?.RootPath };
            PublishHydration();
            // Return to CFAPI so it can persist and validate the assembled cache; the
            // independent monitor keeps its row visible through ACK without a deadlock.
            if (!awaitingValidation)
            {
                live.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Download, relative, ""));
                AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Download, rootName + "/" + relative, "Downloaded on demand", length)
                { Location = location });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            live.Cancelled(relative);
            throw;
        }
        catch (Exception error)
        {
            if (!awaitingValidation) live.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Error, relative, ""));
            if (!awaitingValidation)
                AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, rootName + "/" + relative, error.Message) { Location = location });
            throw;
        }
        finally
        {
            if (admitted) TransferResources.NativeHydration.Release();
            if (!awaitingValidation)
            {
                _hydrationSpeeds.TryRemove(id, out _);
                _hydrations.TryRemove(id, out _); PublishAggregate();
            }
        }
    }
    private async Task FinalizeNativeHydrationAsync(string id, string rootName, string relative, long length, Task validation,
        ActivityLocation? location, WebWorkspace.ActivityPublisher live)
    {
        try
        {
            await validation.ConfigureAwait(false);
            live.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Download, relative, ""));
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Download, rootName + "/" + relative, "Downloaded on demand", length)
            { Location = location });
        }
        catch (OperationCanceledException) { live.Cancelled(relative); }
        catch (Exception error)
        {
            live.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Error, relative, ""));
            AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, rootName + "/" + relative, error.Message) { Location = location });
        }
        finally
        {
            _hydrationSpeeds.TryRemove(id, out _);
            _hydrations.TryRemove(id, out _);
            PublishAggregate();
        }
    }
    private sealed class HydrationProgress(CloudOperationControl control, Action<TransferProgress> report)
        : IProgress<TransferProgress>, ICloudOperationCheckpoint
    {
        public ValueTask WaitAsync(CancellationToken token) => control.WaitAsync(token);
        private long _last;
        public void Report(TransferProgress value)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (value.Bytes != 0 && value.Bytes != value.TotalBytes &&
                System.Diagnostics.Stopwatch.GetElapsedTime(Interlocked.Read(ref _last), now) < TimeSpan.FromMilliseconds(250)) return;
            Interlocked.Exchange(ref _last, now);
            report(value);
        }
    }
    private async Task MaintainUploadCheckpointsAsync(IBackupSession cloud, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromHours(6), token);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
                operation.CancelAfter(TimeSpan.FromMinutes(2));
                try { await cloud.CleanupAbandonedUploadsAsync(operation.Token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception)
                { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Information, "", "Pending upload cleanup will retry when B2 is available.")); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshTransferSpeedsAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _lifetime.Token);
                ObserveCloudControl(RefreshCloudPausePolicyAsync());
                if (Snapshot.ActiveTransfers == 0) continue;
                _engine?.RefreshTransferStatus();
                foreach (var runtime in _customRoots.Values) runtime.Engine.RefreshTransferStatus();
                if (!_hydrations.IsEmpty) PublishAggregate();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task CloseConnectionAsync()
    {
        _transferMaintenanceCancellation?.Cancel();
        if (_transferMaintenance is not null) await _transferMaintenance;
        _transferMaintenance = null;
        _transferMaintenanceCancellation?.Dispose(); _transferMaintenanceCancellation = null;
        foreach (var runtime in _customRoots.Values)
        { await runtime.Engine.DisposeAsync(); await runtime.Placeholders.DisposeAsync(); }
        _customRoots.Clear(); _customSnapshots.Clear();
        if (_engine is not null) { await _engine.DisposeAsync(); _engine = null; }
        if (_placeholders is not null) { await _placeholders.DisposeAsync(); _placeholders = null; }
        await Task.WhenAll(_hydrationFinalizations.Values);
        _hydrationFinalizations.Clear();
        _cloud?.Dispose(); _cloud = null;
        _hydrations.Clear(); _hydrationSpeeds.Clear();
        Interlocked.Exchange(ref _nativeDownloadPayload, 0); _nativeDownloadSpeed.Reset(0);
    }
    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await EjectAllDrivesAsync();
        await _reconnectLoop;
        await CloseConnectorRootsAsync();
        if (_cloudTransferEngine is not null) await _cloudTransferEngine.DisposeAsync();
        await Task.WhenAll(_cloudTransferRuns.Values);
        foreach (var profile in _backupProfiles.Values)
        {
            profile.Changed -= BackupProfileChanged;
            await profile.DisposeAsync();
        }
        _cloudTransferB2?.Dispose();
        _engine?.Pause();
        foreach (var root in _customRoots.Values) { root.Engine.Pause(); await root.Placeholders.DisconnectAsync(); }
        if (_placeholders is not null) await _placeholders.DisconnectAsync();
        await _transferPulse;
        await _operations.WaitAsync();
        try { await CloseConnectionAsync(); }
        finally { _operations.Release(); _operations.Dispose(); _lifetime.Dispose(); }
    }
    private sealed record CustomRuntime(CustomBackupFolder Folder, WindowsPlaceholderService Placeholders, SyncEngine Engine);
}
