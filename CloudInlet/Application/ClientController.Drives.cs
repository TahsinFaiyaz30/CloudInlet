using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows.Drives;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    internal const ConnectorCapabilities DriveCapabilities = ConnectorCapabilities.Browse | ConnectorCapabilities.Read;
    internal sealed record DriveSelection(char Letter, TransferLocation Location, string Account,
        bool Writable = false, string? Issue = null, bool Connecting = false, string? Label = null);
    internal sealed record DrivePlan(char Letter, TransferLocation Location, bool AllowChanges, string? Mapping = null)
    {
        public string? Label { get; init; }
    }
    private sealed record Mount(DriveRuntime Host, IDisposable? Session);
    private readonly SemaphoreSlim _driveGate = new(1, 1);
    private readonly ConcurrentDictionary<char, DriveSelection> _driveSelections = new();
    private readonly Dictionary<char, Mount> _mounts = new();
    private readonly Dictionary<char, DrivePlan> _drivePlans = new();
    private int _restoreStarted;
    private Task _driveRecovery = Task.CompletedTask;
    private string DriveFile => Path.Combine(_storage.DirectoryPath, "virtual-drives.dat");
    internal string? DriveSettingsError { get; private set; }
    internal DriveSelection[] VirtualDrives => _driveSelections.Values.OrderBy(x => x.Letter).ToArray();

    // An explicit drive name wins. Otherwise follow the account's current name,
    // even for plans that were saved before the account was renamed.
    internal string DriveDisplayLabel(TransferLocation location, string? label = null) =>
        ConnectorDrive.DisplayLabel(location with
        {
            DisplayName = AccountLabel(location.Provider, location.AccountId, location.DisplayName)
        }, label);

    private async Task RefreshAccountDrivesAsync(string provider, string account)
    {
        await _driveGate.WaitAsync(_lifetime.Token);
        try
        {
            foreach (var drive in VirtualDrives.Where(d => d.Location.Provider == provider && d.Location.AccountId == account))
            {
                _driveSelections[drive.Letter] = drive with
                {
                    Account = AccountLabel(provider, account, drive.Location.DisplayName)
                };
                if (_mounts.TryGetValue(drive.Letter, out var mount))
                    await mount.Host.RefreshLabelAsync(DriveDisplayLabel(drive.Location, drive.Label), _lifetime.Token);
            }
        }
        finally { _driveGate.Release(); NotifyChanged(); }
    }

    internal char[] FreeDriveLetters() => "DEFGHIJKLMNOPQRSTUVWXYZ"
        .Where(c => !_driveSelections.ContainsKey(c) && DriveRuntime.IsAvailable(c)).ToArray();

    internal async Task<bool> IsDriveConnectedAsync(char letter, CancellationToken token)
    {
        await _driveGate.WaitAsync(token);
        try { return _mounts.TryGetValue(letter, out var mount) && await Task.Run(() => mount.Host.Connected, token); }
        finally { _driveGate.Release(); }
    }

    private void EnsureDrivesClosed(string provider, string account)
    {
        foreach (var drive in _driveSelections.Values)
            if (drive.Location.Provider == provider && drive.Location.AccountId == account)
                throw new IOException($"Eject {drive.Letter}: in Storage before disconnecting this account.");
    }

    private static void ValidateDrivePlan(DrivePlan plan)
    {
        if (plan is null || plan.Letter is < 'D' or > 'Z') throw new IOException("Choose a drive letter from D to Z.");
        TransferValidation.ValidateLocation(plan.Location);
        if (plan.Location.Provider == "local") throw new IOException("Choose a connected cloud location.");
        if (Core.Sync.ConnectorPaths.IsExcluded(plan.Location.Path, Array.Empty<string>()))
            throw new IOException("Choose a folder outside CloudInlet's reserved storage.");
    }

    // Keep only references to existing connector accounts, never their credentials.
    internal static void WriteDrivePlans(string path, DrivePlan[] plans)
    {
        foreach (var plan in plans) ValidateDrivePlan(plan);
        if (plans.Select(p => p.Letter).Distinct().Count() != plans.Length)
            throw new InvalidDataException("Each virtual drive needs its own letter.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(plans);
        ClientStorage.AtomicWrite(path, ProtectedData.Protect(bytes, "CloudInlet.Drives.v1"u8.ToArray(), DataProtectionScope.CurrentUser));
    }

    private void LoadDrivePlans()
    {
        if (!File.Exists(DriveFile)) return;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(DriveFile), "CloudInlet.Drives.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
            var plans = JsonSerializer.Deserialize<DrivePlan[]>(bytes) ?? throw new InvalidDataException();
            foreach (var plan in plans) ValidateDrivePlan(plan);
            if (plans.Select(p => p.Letter).Distinct().Count() != plans.Length) throw new InvalidDataException();
            foreach (var plan in plans)
            {
                _drivePlans.Add(plan.Letter, plan);
                _driveSelections[plan.Letter] = new(plan.Letter, plan.Location, plan.Location.Provider, Connecting: true, Label: plan.Label);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            DriveSettingsError = "Saved drives could not be read. CloudInlet kept your original drive settings.";
        }
    }

    private void StartDriveRecovery()
    {
        if (_accountOwner is not null || Interlocked.Exchange(ref _restoreStarted, 1) != 0) return;
        var pending = VirtualDrives.Where(drive => drive.Connecting).ToArray();
        if (pending.Length == 0) return;
        _driveRecovery = Task.Run(async () =>
        {
            foreach (var drive in pending)
            {
                if (_lifetime.IsCancellationRequested) break;
                try { await RetryDriveAsync(drive.Letter, _lifetime.Token); }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { break; }
                catch (Exception) { /* RetryDriveAsync leaves the cause and reconnect action in Storage. */ }
            }
        });
    }

    internal async Task RetryDriveAsync(char letter, CancellationToken token)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _driveGate.WaitAsync(operation.Token);
        try
        {
            if (!_drivePlans.TryGetValue(letter, out var plan) || _mounts.ContainsKey(letter)) return;
            _driveSelections[letter] = new(letter, plan.Location, plan.Location.Provider, Connecting: true, Label: plan.Label);
            NotifyChanged();
            try
            {
                if (plan.Mapping is not null)
                    await Task.Run(() => DriveRuntime.ReleasePreviousMapping(letter, plan.Mapping), operation.Token);
                await ConnectDriveAsync(plan, operation.Token);
            }
            catch (Exception error)
            {
                var reason = error is OperationCanceledException ? "Connection cancelled." :
                    !DriveRuntime.IsAvailable(letter) ? "Letter in use. Remove this drive and choose another letter." :
                    "Couldn’t reconnect. Check the account and network, then retry.";
                _driveSelections[letter] = new(letter, plan.Location, plan.Location.Provider, Issue: reason, Label: plan.Label);
                throw;
            }
        }
        finally { _driveGate.Release(); NotifyChanged(); }
    }

    internal async Task MountDriveAsync(char letter, TransferLocation location, CancellationToken token, bool allowChanges = true, string? label = null)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _driveGate.WaitAsync(operation.Token);
        try
        {
            if (DriveSettingsError is not null) throw new IOException(DriveSettingsError);
            if (_driveSelections.ContainsKey(letter)) throw new IOException("This drive letter is already assigned.");
            var plan = new DrivePlan(letter, location, allowChanges)
            {
                Label = string.IsNullOrWhiteSpace(label) ? null : ConnectorDrive.DisplayLabel(location, label)
            };
            ValidateDrivePlan(plan);
            try { await ConnectDriveAsync(plan, operation.Token); }
            catch { _driveSelections.TryRemove(letter, out _); throw; }
        }
        finally { _driveGate.Release(); NotifyChanged(); }
    }

    private async Task ConnectDriveAsync(DrivePlan plan, CancellationToken token)
    {
        var (letter, location, allowChanges, _) = plan;
        if (!DriveRuntime.IsAvailable(letter)) throw new IOException("Choose an available drive letter from D to Z.");
        var provider = Connectors.AvailableProviders(DriveCapabilities).SingleOrDefault(p => p.Id == location.Provider)
            ?? throw new IOException("Choose a connected service that supports browsing and reading files.");
        var account = ServiceAccounts(provider).SingleOrDefault(a => a.Id == location.AccountId);
        if (account.Id is null) throw new IOException("Reconnect the selected account in Cloud services.");
        var writable = allowChanges && provider.Capabilities.HasFlag(ConnectorDrive.WriteCapabilities);
        _driveSelections[letter] = new(letter, location, account.Name, Connecting: true, Label: plan.Label);
        var (connector, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, token, isolated: true);
        DriveRuntime? host = null;
        try
        {
            var endpoint = connector?.OpenEndpoint(location) ?? throw new IOException("Choose a connected cloud location.");
            if (endpoint.Location != location) throw new IOException("The selected cloud location changed. Select it again.");
            // Only object stores with a scoped Trash implementation need this optional
            // binding. No Windows registration, backup, watcher or placeholder is created.
            WindowsSyncBinding? objects = null;
            if (writable && provider.Capabilities.HasFlag(ConnectorCapabilities.ObjectKeys) && connector is IWindowsSyncConnector storage)
            {
                try { objects = await storage.OpenWindowsSyncAsync(location, token); }
                catch (UnauthorizedAccessException) { writable = false; }
                if (objects is not null && (objects.Container != location.ContainerId ||
                    objects.Prefix != Core.Sync.ConnectorPaths.NormalizePrefix(location.Path)))
                    throw new IOException("The connector selected a different storage location.");
            }
            string? work = null;
            if (writable && objects is not null)
            {
                var scope = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { letter.ToString(),
                    location.Provider, location.AccountId, location.FolderId, objects.StorageIdentity, objects.Container, objects.Prefix }));
                work = Path.Combine(_storage.DirectoryPath, "State", "DriveWork", Convert.ToHexString(scope));
                if (objects.Store is IBackupSession session)
                    session.ConfigureResumableUploads(Path.Combine(work, "Parts"));
            }
            var live = Web.ActivityFor(location, location.Path);
            var drive = new ConnectorDrive(endpoint, writable ? provider.Capabilities : DriveCapabilities,
                () => Settings.PermanentlyDeleteCloudHistory, objects, () => connector.OpenEndpoint(location),
                DriveDisplayLabel(location, plan.Label))
            {
                WorkDirectory = work,
                DeletionFinished = live.Events(AddActivity),
                DeletionChanged = (id, snapshot) =>
                {
                    if (snapshot is not null) live.Observe(snapshot);
                    var key = "drive:" + id.ToString("N");
                    if (snapshot is null) _cloudTransferSnapshots.TryRemove(key, out _);
                    else _cloudTransferSnapshots[key] = snapshot with { Message = $"{letter}: {snapshot.Message}" };
                    PublishAggregate();
                }
            };
            host = await Task.Run(() => DriveRuntime.MountAsync(letter, drive, token), token);
            token.ThrowIfCancellationRequested();
            plan = plan with { Mapping = host.Mapping };
            WriteDrivePlans(DriveFile, [.. _drivePlans.Values.Where(p => p.Letter != letter), plan]);
            _drivePlans[letter] = plan;
            _mounts.Add(letter, new(host, owner));
            _driveSelections[letter] = new(letter, location, account.Name, writable, Label: plan.Label);
        }
        catch
        {
            try { if (host is not null) await host.DisposeAsync(); }
            finally { owner?.Dispose(); }
            throw;
        }
    }

    internal async Task EjectDriveAsync(char letter)
    {
        await _driveGate.WaitAsync();
        try
        {
            if (!_drivePlans.TryGetValue(letter, out var plan)) return;
            if (_mounts.TryGetValue(letter, out var mount))
            {
                await mount.Host.EjectAsync();
                _mounts.Remove(letter);
                mount.Session?.Dispose();
            }
            try { WriteDrivePlans(DriveFile, _drivePlans.Values.Where(p => p.Letter != letter).ToArray()); }
            catch
            {
                _driveSelections[letter] = new(letter, plan.Location, plan.Location.Provider, Issue: "Couldn’t save the change. Try removing this drive again.", Label: plan.Label);
                throw;
            }
            _drivePlans.Remove(letter);
            _driveSelections.TryRemove(letter, out _);
        }
        finally { _driveGate.Release(); NotifyChanged(); }
    }

    private async Task EjectAllDrivesAsync()
    {
        await _driveRecovery;
        await _driveGate.WaitAsync();
        try
        {
            foreach (var mount in _mounts.Values)
            {
                try { await mount.Host.DisposeAsync(); }
                catch (Exception e) { System.Diagnostics.Trace.TraceWarning("Virtual drive disconnect failed (0x{0:X8}).", e.HResult); }
                finally { mount.Session?.Dispose(); }
            }
            _mounts.Clear();
            _driveSelections.Clear();
        }
        finally { _driveGate.Release(); }
    }
}
