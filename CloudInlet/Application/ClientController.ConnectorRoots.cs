using System.Collections.Concurrent;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows;
using CloudInlet.Windows.CloudFiles;

namespace CloudInlet.Application;

internal sealed record ConnectorRootPlan(string Id, string Path, TransferLocation Location, string StorageIdentity,
    string Container, string Prefix, bool Stopping = false, string? PreparedRegistration = null);

public sealed partial class ClientController
{
    private sealed record ConnectorRootRuntime(SyncEngine Engine, WindowsPlaceholderService Native, IDisposable? Session);
    private readonly SemaphoreSlim _connectorRootGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ConnectorRootRuntime> _connectorRoots = new();
    private readonly ConcurrentDictionary<string, SyncSnapshot> _connectorSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private volatile ConnectorRootPlan[] _connectorRootPlans = [];
    private string ConnectorRootFile => Path.Combine(_storage.DirectoryPath, "connector-sync-roots.json");
    internal IReadOnlyList<ConnectorRootPlan> ConnectorRoots => _connectorRootPlans;
    internal SyncSnapshot? ConnectorRootStatus(string path) => _connectorSnapshots.GetValueOrDefault(path);
    internal ConnectorRootPlan? ConnectorRootFor(ActivityLocation location) => _connectorRootPlans.FirstOrDefault(r =>
        string.Equals(r.Path, location.RootPath, StringComparison.OrdinalIgnoreCase) && r.Container == location.BucketId && r.Prefix == location.Prefix);
    private void CheckConnectorRootOverlap(string path, string storageIdentity, string prefix)
    {
        if ((_accountOwner ?? this).ConnectorRoots.Any(r => IsNested(path, r.Path) || IsNested(r.Path, path) || r.StorageIdentity == storageIdentity &&
            (r.Prefix.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(r.Prefix, StringComparison.Ordinal))))
            throw new IOException("An existing Windows sync folder uses this local or cloud location.");
    }

    private void LoadConnectorRoots()
    {
        try
        {
            if (File.Exists(ConnectorRootFile))
                _connectorRootPlans = JsonSerializer.Deserialize<ConnectorRootPlan[]>(File.ReadAllBytes(ConnectorRootFile))
                    ?? throw new InvalidDataException("Invalid Windows sync folder settings.");
            if (_connectorRootPlans.Any(p => !Guid.TryParseExact(p.Id, "N", out _) || !Path.IsPathFullyQualified(p.Path)))
                throw new InvalidDataException("Invalid Windows sync folder identity.");
        }
        catch (Exception e) when (e is IOException or JsonException or ArgumentException)
        {
            _connectorRootPlans = [];
            _connectorRootLoadError = "Windows sync folders need recovery. " + e.Message;
            _connectorSnapshots["Windows sync"] = new(ClientState.Attention, _connectorRootLoadError);
        }
    }
    private string? _connectorRootLoadError;
    private void SaveConnectorRoots(ConnectorRootPlan[] plans)
    {
        if (_connectorRootLoadError is not null) throw new IOException(_connectorRootLoadError);
        ClientStorage.AtomicWrite(ConnectorRootFile, JsonSerializer.SerializeToUtf8Bytes(plans));
        _connectorRootPlans = plans;
        NotifyChanged();
    }

    internal async Task AddConnectorRootAsync(string path, TransferLocation location, CancellationToken ct)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        ValidatePersonalRoot(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The selected Windows folder is unavailable.");
        using var mapping = await LockFolderMappingsAsync(ct);
        await _connectorRootGate.WaitAsync(ct);
        try
        {
            var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, ct);
            try
            {
                if (session is not IWindowsSyncConnector connector) throw new NotSupportedException("This connector does not provide Windows sync.");
                var binding = await connector.OpenWindowsSyncAsync(location, ct);
                if (string.IsNullOrWhiteSpace(binding.StorageIdentity) || string.IsNullOrWhiteSpace(binding.Container) ||
                    PathRules.NormalizePrefix(binding.Prefix) != binding.Prefix) throw new InvalidDataException("Invalid Windows sync binding.");
                var plan = new ConnectorRootPlan(Guid.NewGuid().ToString("N"), path, location, binding.StorageIdentity, binding.Container, binding.Prefix);
                ValidateConnectorRoot(plan);
                WindowsPlaceholderService.ValidateRoot(path, RootIdentity(plan), true);
                SaveConnectorRoots([.. _connectorRootPlans, plan]);
                await StartConnectorRootAsync(plan, binding, owner, ct);
                owner = null;
            }
            finally { owner?.Dispose(); }
        }
        finally { _connectorRootGate.Release(); }
    }

    private static string RootIdentity(ConnectorRootPlan plan) => "connector-sync-v1|" + plan.Id;
    private void ValidateConnectorRoot(ConnectorRootPlan plan)
    {
        static bool PrefixOverlap(string a, string b) => a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
        var others = _connectorRootPlans.Where(p => p.Id != plan.Id).ToArray();
        var paths = others.Select(p => p.Path).Concat(BackupProfiles.Where(p => p.Settings.IsConfigured)
            .SelectMany(p => p.Settings.CustomBackups.Select(f => f.SourcePath).Prepend(p.Settings.RootPath)))
            .Concat(CloudTransferJobs.Where(j => j.Plan.IsFolderBackup).Select(j => j.Plan.Source.Path));
        if (paths.Any(p => IsNested(p, plan.Path) || IsNested(plan.Path, p))) throw new IOException("Another backup already uses this Windows folder.");
        if (others.Any(p => p.StorageIdentity == plan.StorageIdentity && p.Container == plan.Container && PrefixOverlap(p.Prefix, plan.Prefix)))
            throw new IOException("Another Windows sync folder already uses this cloud location.");
        foreach (var p in BackupProfiles.Where(p => p.Settings.IsConfigured))
        {
            var s = p.Settings;
            if (WebStorageScope.Id(WindowsBackupConnector, s.AccountId, s.BucketId) == plan.StorageIdentity &&
                s.CustomBackups.Select(f => f.Prefix).Prepend(s.Prefix).Any(prefix => PrefixOverlap(prefix, plan.Prefix)))
                throw new IOException("The cloud location already belongs to a Windows backup.");
        }
    }
    private async Task StartConnectorRootAsync(ConnectorRootPlan plan, WindowsSyncBinding binding, IDisposable? owner, CancellationToken ct)
    {
        if (!Directory.Exists(plan.Path)) throw new DirectoryNotFoundException("The Windows sync folder is unavailable.");
        if (binding.StorageIdentity != plan.StorageIdentity || binding.Container != plan.Container || binding.Prefix != plan.Prefix)
            throw new IOException("The connector returned a different storage location. Reconnect the original account.");
        var settings = ConnectorSettings(plan);
        PathRules.ValidateSettings(settings);
        var native = new WindowsPlaceholderService();
        var manifest = new SyncManifest(Path.Combine(_storage.DirectoryPath, "State", "connector-" + plan.Id + ".sqlite"));
        SyncEngine? engine = null;
        try
        {
            if (binding.Store is IBackupSession session)
                session.ConfigureResumableUploads(Path.Combine(_storage.DirectoryPath, "State", "connector-" + plan.Id, "Parts"));
            native.ConfigureTransferLimits(TransferLimits.For(settings).Downloads);
            await native.ConnectAsync(plan.Path, RootIdentity(plan), (file, offset, count, stream, token) =>
                HydrateTrackedAsync(binding.Store, file, plan.Prefix, plan.Location.DisplayName, offset, count, stream, token,
                    new(plan.Path, null, "", plan.Container, plan.Prefix), Web.ActivityFor(plan.Location, plan.Prefix)), ct, manifest.PrepareForNewRegistration, true);
            var live = Web.ActivityFor(plan.Location, plan.Prefix);
            engine = new SyncEngine(binding.Store, native, manifest, settings, Path.Combine(_storage.DirectoryPath, "Recovery", plan.Id),
                live.Events(evt => AddActivity(evt with { Location = new(plan.Path, null, evt.Path, plan.Container, plan.Prefix) })),
                live.Status(state => { _connectorSnapshots[plan.Path] = state; PublishAggregate(); }),
                () => SystemIntegration.GetPauseReason(Settings), plan.Location.DisplayName, binding.Feed ?? Web.ChangeFeed(plan.Location));
            if (plan.Stopping) engine.Pause(); else ApplyManualPause(engine);
            engine.Start();
            _connectorRoots[plan.Id] = new(engine, native, owner);
        }
        catch { if (engine is not null) await engine.DisposeAsync(); await native.DisposeAsync(); throw; }
    }
    private AppSettings ConnectorSettings(ConnectorRootPlan plan) => Settings with
    {
        RootPath = plan.Path,
        AccountId = plan.Location.AccountId,
        BucketId = plan.Container,
        BucketName = plan.Location.DisplayName,
        KeyId = plan.Location.Provider,
        Prefix = plan.Prefix,
        Backups = [],
        CustomBackups = [],
        RootBindings = []
    };

    private async Task RecoverConnectorRootsAsync(CancellationToken ct)
    {
        var plans = _connectorRootPlans;
        if (!plans.Any(p => p.Stopping || !_connectorRoots.ContainsKey(p.Id)) || !await _connectorRootGate.WaitAsync(0, ct)) return;
        try
        {
            foreach (var p in _connectorRootPlans)
            {
                if (!p.Stopping && _connectorRoots.ContainsKey(p.Id)) continue;
                try
                {
                    if (p.PreparedRegistration is null && !_connectorRoots.ContainsKey(p.Id))
                    {
                        ValidateConnectorRoot(p);
                        var (session, owner) = await OpenTransferSessionAsync(p.Location.Provider, p.Location.AccountId, ct);
                        try
                        {
                            if (session is not IWindowsSyncConnector connector) throw new IOException("The installed connector cannot open this Windows sync folder.");
                            await StartConnectorRootAsync(p, await connector.OpenWindowsSyncAsync(p.Location, ct), owner, ct);
                            owner = null;
                        }
                        finally { owner?.Dispose(); }
                    }
                    if (p.Stopping) await FinishStoppingRootAsync(p, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                { _connectorSnapshots[p.Path] = new(ClientState.Attention, e.Message); PublishAggregate(); }
            }
        }
        finally { _connectorRootGate.Release(); }
    }

    internal async Task StopConnectorRootAsync(string id, CancellationToken ct)
    {
        await _connectorRootGate.WaitAsync(ct);
        try
        {
            var plan = _connectorRootPlans.Single(p => p.Id == id) with { Stopping = true };
            SaveConnectorRoots(_connectorRootPlans.Select(p => p.Id == id ? plan : p).ToArray());
            if (_connectorRoots.ContainsKey(id) || plan.PreparedRegistration is not null) await FinishStoppingRootAsync(plan, ct);
        }
        finally { _connectorRootGate.Release(); }
        await RecoverConnectorRootsAsync(ct);
    }
    private async Task FinishStoppingRootAsync(ConnectorRootPlan plan, CancellationToken ct)
    {
        if (_connectorRoots.TryGetValue(plan.Id, out var runtime))
        {
            await runtime.Engine.QuiesceAsync(ct);
            await runtime.Native.PrepareForUnregisterAsync(ct);
            plan = plan with { PreparedRegistration = runtime.Native.RegistrationId ?? throw new IOException("The folder has no Windows registration.") };
            SaveConnectorRoots(_connectorRootPlans.Select(p => p.Id == plan.Id ? plan : p).ToArray());
            await CloseConnectorRootAsync(plan.Id);
        }
        if (plan.PreparedRegistration != WindowsPlaceholderService.GetRegistrationId(RootIdentity(plan), true))
            throw new IOException("The Windows sync registration changed during removal.");
        if (WindowsPlaceholderService.ValidateRoot(plan.Path, RootIdentity(plan), true) is not null)
            _unregisterSyncRoot(plan.PreparedRegistration);
        SaveConnectorRoots(_connectorRootPlans.Where(p => p.Id != plan.Id).ToArray());
        _connectorSnapshots.TryRemove(plan.Path, out _);
        PublishAggregate();
    }
    private async Task CloseConnectorRootAsync(string id)
    {
        if (!_connectorRoots.TryRemove(id, out var r)) return;
        try { await r.Engine.DisposeAsync(); }
        finally { try { await r.Native.DisposeAsync(); } finally { r.Session?.Dispose(); } }
    }
    private async Task CloseConnectorRootsAsync()
    {
        await _connectorRootGate.WaitAsync();
        try { foreach (var id in _connectorRoots.Keys) await CloseConnectorRootAsync(id); }
        finally { _connectorRootGate.Release(); }
    }
}
