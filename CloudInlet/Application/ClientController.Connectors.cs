using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    internal sealed record ServiceViews(string Installed = "List", string Gallery = "Cards");
    private string ServiceViewsFile => Path.Combine(_storage.DirectoryPath, "connector-views.json");
    internal ServiceViews LoadServiceViews()
    {
        try { return JsonSerializer.Deserialize<ServiceViews>(File.ReadAllBytes(ServiceViewsFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    internal void SaveServiceViews(ServiceViews views) =>
        ClientStorage.AtomicWrite(ServiceViewsFile, JsonSerializer.SerializeToUtf8Bytes(views));

    private readonly Func<HttpMessageHandler>? _connectorTransport;
    public ConnectorManager Connectors { get; }

    internal static string ProfileConnectorDirectory => UpdateInstallation.IsPackaged
            ? Path.Combine(global::Windows.Storage.ApplicationData.Current.LocalFolder.Path, "ProviderPacks", BuildInfo.Flavor)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudInlet", "ProviderPacks", BuildInfo.Flavor);
    internal static ConnectorManager ProfileConnectorManager => ProfileConnectors.Value;
    private static readonly Lazy<ConnectorManager> ProfileConnectors = new(() => CreateManager(ProfileConnectorDirectory));

    internal static ConnectorManager OpenConnectors(string state)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var subpath = BuildInfo.Flavor == "Debug" ? Path.Combine("Debug", "Client") : "Client";
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(state));
        if (new[] { "CloudBay", "CloudInlet" }.Any(product =>
            path.Equals(Path.Combine(local, product, subpath), StringComparison.OrdinalIgnoreCase))) return ProfileConnectors.Value;
        return CreateManager(Path.Combine(path, "Connectors"));
    }

    private static ConnectorManager CreateManager(string folder)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "connector-source.json");
        return new(folder, File.Exists(source) ? ConnectorFormat.Parse<ConnectorSource>(File.ReadAllBytes(source)) : null);
    }

    private const string WindowsBackupConnector = "b2";
    internal static IBackupSession OpenBackup(ConnectorManager connectors, TransferBandwidthBudget? bandwidth = null, string? accountId = null, Func<HttpMessageHandler>? transport = null) =>
        connectors.Provider(WindowsBackupConnector).Open(new(accountId ?? "", bandwidth ?? new()) { CreateHttpHandler = transport }) as IBackupSession ??
        throw new InvalidDataException("The installed Backblaze connector lacks the folder backup contract.");

    public string[] RequiredConnectors(params string[] additional)
    {
        var ids = new HashSet<string>(additional);
        ids.UnionWith(ConnectorRoots.Select(r=>r.Location.Provider));
        if (BackupProfiles.Any(p => p.Settings.IsConfigured || File.Exists(Path.Combine(p._storage.DirectoryPath, "credentials.dpapi")))) ids.Add("b2");
        try { if (OneDriveAccounts.Count > 0) ids.Add("onedrive"); }
        catch (Exception e) when (e is CryptographicException or IOException or JsonException)
        { ids.Add("onedrive"); }
        var custom = Path.Combine(_storage.DirectoryPath, "ConnectorAccounts");
        if (Directory.Exists(custom))
            foreach (var file in Directory.EnumerateFiles(custom, "*.dpapi")) ids.Add(Path.GetFileNameWithoutExtension(file));
        foreach (var job in CloudTransferJobs.Where(j => j.Plan.IsFolderBackup || j.State is not (TransferJobState.Completed or TransferJobState.Cancelled)))
        { ids.Add(job.Plan.Source.Provider); ids.Add(job.Plan.Destination.Provider); }
        if (_storage.LoadCloudBackupStopIntent() is { } stop)
        { ids.Add(stop.Plan.Source.Provider); ids.Add(stop.Plan.Destination.Provider); }
        return ids.Where(id => id != "local" && Connectors.Issue(id) is not null).Order().ToArray();
    }

    public string? ConnectorInUse(string id)
    {
        if (_driveSelections.Values.Any(d => d.Location.Provider == id && d.Issue is null))
            return "Eject its virtual drives before changing this connector.";
        if (ConnectorRoots.Any(r=>r.Location.Provider==id)) return "Stop its Windows sync folders before removing this connector.";
        if (id == "b2" && (_operations.CurrentCount == 0 || _cloudTransferProviderGate.CurrentCount == 0))
            return "Wait for the current connection or folder operation to finish.";
        if (id == "b2" && (_backupProfiles.Values.Any(p => p.Settings.IsConfigured) || _cloud is not null || _placeholders is not null || Settings.IsConfigured && HasRegisteredBackupRoot() ||
            Settings.Backups.Count > 0 || Settings.CustomBackups.Count > 0))
            return "This connector owns a configured Windows sync root. Review the folder backup and disconnect the root before removing or disabling its connector.";
        if (CloudTransferJobs.Any(j => j.Plan.IsFolderBackup && j.Plan.Destination.Provider == id))
            return "Stop the scheduled folder backups using this connector before disabling or removing it.";
        if (_cloudTransferRuns.Keys.Any(key => CloudTransferJobs.Any(j => j.Plan.Id == key &&
            (j.Plan.Source.Provider == id || j.Plan.Destination.Provider == id))))
            return "Pause the transfers using this connector before changing it.";
        return null;
    }
    private bool HasRegisteredBackupRoot()
    {
        if (Settings.RootBindings.Count > 0) return true;
        var identity = Settings.AccountId + ":" + Settings.BucketId + ":" + Settings.Prefix;
        var registration = Windows.CloudFiles.WindowsPlaceholderService.GetRegistrationId(identity,
            Core.Sync.SyncRootMigrationIdentity.IsCanonical(Settings, Settings.RootPath));
        return global::Windows.Storage.Provider.StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(root =>
            root.Id == registration || Path.GetFullPath(root.Path.Path).Equals(Path.GetFullPath(Settings.RootPath), StringComparison.OrdinalIgnoreCase));
    }
    public void ChangeConnector(string id, string action)
    {
        Connectors.Change(id, action, ConnectorInUse);
        AccountsChanged();
    }
    private void CheckTransferConnectors(TransferLocation source, TransferLocation destination, TransferOperation operation)
    {
        var missing = new[] { source.Provider, destination.Provider }.Distinct().Where(id => id != "local" && Connectors.Issue(id) is not null).ToArray();
        if (missing.Length > 0) throw new ConnectorUnavailableException("Install required connectors: " + string.Join(", ", missing) + ".");
        void Require(string id, ConnectorCapabilities flags)
        {
            if (id != "local" && !Connectors.Provider(id).Capabilities.HasFlag(flags))
                throw new InvalidOperationException($"{id} does not support the requested operation ({flags}).");
        }
        Require(source.Provider, ConnectorCapabilities.Read | (operation == TransferOperation.Move ? ConnectorCapabilities.DeleteExactVersion : 0));
        Require(destination.Provider, ConnectorCapabilities.Write | ConnectorCapabilities.Verify);
    }

    private DateTimeOffset _nextConnectorCheck, _nextConnectorNoticeCheck;
    public string[] AvailableConnectorUpdates(bool automatic)
    {
        var state = Connectors.Snapshot;
        var ids = new List<string>();
        var offers = Connectors.Offers.ToLookup(o => o.Manifest.Id);
        foreach (var (id, installed) in state.Installed)
        {
            if (!installed.Enabled || installed.Current.Source == ConnectorManager.Local || automatic && !installed.Automatic) continue;
            var current = installed.Current;
            if (!offers[id].Any(o => o.Source == current.Source && o.Manifest.PublicKey == current.Manifest.PublicKey &&
                ConnectorFormat.VersionOf(o.Manifest.Version) > ConnectorFormat.VersionOf(current.Manifest.Version))) continue;
            try
            {
                var plan = Connectors.Plan([id], update: true);
                if (plan.Ordered.Any(o => o.Manifest.Id == id && o.Hash != installed.Current.Hash) &&
                    (!automatic || plan.Ordered.All(o => state.Installed.TryGetValue(o.Manifest.Id, out var i) && i.Enabled && i.Automatic)))
                    ids.Add(id);
            }
            catch (InvalidDataException) { /* Individual incompatible versions remain visible for manual review. */ }
        }
        return ids.ToArray();
    }

    public async Task CheckAutomaticConnectorsAsync(CancellationToken token)
    {
        var state = Connectors.Snapshot;
        var install = state.Automatic && state.Installed.Values.Any(i => i.Enabled && i.Automatic && i.Current.Source != ConnectorManager.Local);
        if (!install && (!(Settings.Notifications.Enabled && Settings.Notifications.ConnectorUpdates) ||
            !state.Installed.Values.Any(i => i.Enabled && i.Current.Source != ConnectorManager.Local))) return;
        var now = DateTimeOffset.UtcNow;
        if (now < (install ? _nextConnectorCheck : _nextConnectorNoticeCheck)) return;
        _nextConnectorNoticeCheck = now.AddHours(6);
        if (install) _nextConnectorCheck = _nextConnectorNoticeCheck;
        try
        {
            await Connectors.RefreshAsync(token);
            var ids = install && Connectors.Snapshot.Automatic ? AvailableConnectorUpdates(true) : [];
            if (ids.Length > 0)
            {
                var plan = Connectors.Plan(ids, update: true);
                var delivery = await StoreConnectorDelivery.ReviewAsync(plan, 0, token);
                var files = await delivery.AcquireAsync(plan, false, token);
                await Connectors.InstallAsync(plan, token, automatic: true, storeFiles: files);
            }
            await RefreshWebBindingsAsync(token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Error, "", "Connector update needs attention: " + e.Message)); }
    }

    private readonly object _connectorVaultGate = new();
    private string VaultPath(string id)
    {
        if (!ConnectorFormat.ValidId(id)) throw new InvalidDataException("Invalid connector account identity.");
        return Path.Combine(_storage.DirectoryPath, "ConnectorAccounts", id + ".dpapi");
    }
    private static byte[] AccountEntropy(string id) => Encoding.UTF8.GetBytes("CloudInlet.ConnectorAccounts.v1|" + id);
    private ConnectorAccount[] ReadAccounts(string id)
    {
        var path = VaultPath(id);
        if (!File.Exists(path)) return [];
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), AccountEntropy(id), DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<ConnectorAccount[]>(bytes) ?? throw new InvalidDataException("Connector accounts could not be read."); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private void SaveAccount(string id, ConnectorAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.Id) || account.Id.Length > 1024 || string.IsNullOrWhiteSpace(account.Name) || account.Credential is null)
            throw new InvalidDataException("The connector returned incomplete account information.");
        lock (_connectorVaultGate)
        {
            var accounts = ReadAccounts(id).Where(a => a.Id != account.Id).Append(account).ToArray();
            WriteAccounts(id, accounts);
        }
    }
    private void WriteAccounts(string id, ConnectorAccount[] accounts)
    {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(accounts);
            try
            {
                var path = VaultPath(id);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                ClientStorage.AtomicWrite(path, ProtectedData.Protect(bytes, AccountEntropy(id), DataProtectionScope.CurrentUser));
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public IReadOnlyList<(string Id, string Name)> CustomAccounts(string id)
    {
        lock (_connectorVaultGate)
            return ReadAccounts(id).Select(a => (a.Id, id == "b2" ? B2AccountName(a) : a.Name)).ToArray();
    }
    private string B2AccountName(ConnectorAccount account)
    {
        // Older transfer connections used "account ID · last six key ID characters".
        // Use known mount names without changing the vault or assuming the key is
        // restricted to those buckets. Explicit account aliases still take priority.
        if (string.IsNullOrEmpty(account.PhysicalAccountId)) return account.Name;
        var prefix = account.PhysicalAccountId + " · ";
        if (!account.Name.StartsWith(prefix, StringComparison.Ordinal) ||
            account.Name.Length - prefix.Length is < 1 or > 6) return account.Name;
        var suffix = account.Name[prefix.Length..];
        var locations = VirtualDrives.Select(d => d.Location)
            .Where(l => l.Provider == "b2" && l.AccountId == account.Id)
            .Select(l => l.DisplayName).Distinct().Take(2).ToArray();
        return locations.Length == 0 ? $"Key ending in {suffix}" : $"{string.Join(", ", locations)} · …{suffix}";
    }
    internal IReadOnlyList<(string Id, string Name)> ServiceAccounts(ConnectorManifest manifest) => AvailableAccounts(manifest)
        .Select(a => (a.Id, Name: AccountLabel(manifest.Id, a.Id, a.Name)))
        .OrderByDescending(a => a.Id == DefaultAccount(manifest.Id)).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    private IReadOnlyList<(string Id, string Name)> AvailableAccounts(ConnectorManifest manifest) => manifest.Id switch
    {
        "b2" => BackupProfiles.Where(p => p.Settings.IsConfigured).Select(p => (Id: p.BackupAccountId, Name: p.Settings.BucketName))
            .Concat(manifest.Capabilities.HasFlag(ConnectorCapabilities.AccountSetup) ? CustomAccounts(manifest.Id) : [])
            .DistinctBy(a => a.Id).ToArray(),
        "onedrive" => OneDriveAccounts.Select(a => (a.Id, a.Name)).ToArray(),
        _ when manifest.Capabilities.HasFlag(ConnectorCapabilities.AccountSetup) => CustomAccounts(manifest.Id),
        _ => [("default", manifest.Name)]
    };
    public async Task ConnectCustomAccountAsync(string id, IReadOnlyDictionary<string, string> values, CancellationToken token)
    {
        var setup = (IConnectorAccountSetup)Connectors.Provider(id);
        var account = await setup.ConnectAsync(values, new("", _transferBandwidth) { CreateHttpHandler = _connectorTransport }, token);
        token.ThrowIfCancellationRequested();
        SaveAccount(id, account);
        AccountsChanged();
    }
    internal string SavedB2BucketName(string account)
    {
        lock (_connectorVaultGate)
            return ReadAccounts("b2").SingleOrDefault(a => a.Id == account && a.PreferredContainerId is not null)?.Name ?? "";
    }

    internal TransferLocation? PreferredDriveRoot(string provider, string account, IReadOnlyList<TransferLocation> roots)
    {
        string? preferred;
        lock (_connectorVaultGate)
            preferred = ReadAccounts(provider).SingleOrDefault(a => a.Id == account)?.PreferredContainerId;
        return preferred is null ? null : roots.FirstOrDefault(root => root.Provider == provider &&
            root.AccountId == account && root.ContainerId == preferred);
    }

    internal async Task SaveB2TransferAccountAsync(string? existingId, string keyId, string key, CancellationToken token,
        string bucketName = "")
    {
        var fields = new Dictionary<string, string> { ["keyId"] = keyId, ["applicationKey"] = key };
        await _accountEdit.WaitAsync(token);
        try
        {
            var connector = Connectors.Provider("b2");
            var setup = (IConnectorAccountSetup)connector;
            var verified = await setup.ConnectAsync(fields, new("", _transferBandwidth) { CreateHttpHandler = _connectorTransport }, token);
            if (existingId is not null)
            {
                ConnectorAccount saved;
                lock (_connectorVaultGate) saved = ReadAccounts("b2").Single(a => a.Id == existingId);
                if (saved.PhysicalAccountId != verified.PhysicalAccountId || string.IsNullOrWhiteSpace(verified.PhysicalAccountId))
                    throw new IOException("This key belongs to a different account. Use Add another account.");
                if (saved.Id != verified.Id && ConnectorFormat.VersionOf(Connectors.Snapshot.Installed["b2"].Current.Manifest.Version) < new Version(1, 0, 4))
                    throw new IOException("Update the B2 connector to rotate the key for this saved transfer account.");
            }

            // Resolve the bucket before modifying the vault. A transfer-only key
            // needs no backup permissions, local folder or registered sync root.
            using var session = (IBackupSession)await connector.OpenAsync(new(verified.Id, _transferBandwidth, verified.Credential)
                { CreateHttpHandler = _connectorTransport }, token);
            var buckets = await session.ListBucketsAsync(token);
            bucketName = bucketName.Trim();
            var selected = bucketName.Length > 0
                ? buckets.SingleOrDefault(b => b.Name == bucketName)
                    ?? throw new IOException("This application key cannot access that bucket. Check the bucket name or leave it blank.")
                : buckets.Count == 1 ? buckets[0] : null;
            var label = selected?.Name ?? (buckets.Count switch
            {
                0 => "B2 key ending in " + keyId[^Math.Min(6, keyId.Length)..],
                2 => $"{buckets[0].Name}, {buckets[1].Name}",
                _ => $"{buckets[0].Name} and {buckets.Count - 1} more"
            });
            lock (_connectorVaultGate)
            {
                token.ThrowIfCancellationRequested();
                if (existingId is not null && !ReadAccounts("b2").Any(a => a.Id == existingId))
                    throw new IOException("This account was disconnected. Add it again.");
                SaveAccount("b2", verified with { Id = existingId ?? verified.Id, Name = label, PreferredContainerId = selected?.Id });
            }
            AccountsChanged();
        }
        finally { _accountEdit.Release(); }
    }

    private Task<IConnectorSession> OpenConnectorAccountAsync(string id, string account, CancellationToken token)
    {
        var connector = Connectors.Provider(id);
        ConnectorAccount? saved;
        lock (_connectorVaultGate) saved = ReadAccounts(id).SingleOrDefault(a => a.Id == account);
        if (saved is null && (connector.Capabilities.HasFlag(ConnectorCapabilities.AccountSetup) || account != "default"))
            throw new IOException("Reconnect the original account before resuming this transfer.");
        return connector.OpenAsync(new(account, _transferBandwidth, saved?.Credential, (value, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            lock (_connectorVaultGate)
            {
                var current = ReadAccounts(id).SingleOrDefault(a => a.Id == account);
                if (current != saved) throw new IOException("This connection changed. Open the account again.");
                var refreshed = saved is null ? new ConnectorAccount(account, account, value) : saved with { Credential = value };
                SaveAccount(id, refreshed);
                saved = refreshed;
            }
            return Task.CompletedTask;
        }, id == "b2" && saved?.PhysicalAccountId is { } physical ? new Dictionary<string, string> { ["physicalAccountId"] = physical } : null)
        { CreateHttpHandler = _connectorTransport }, token);
    }
    public Task<IReadOnlyList<TransferLocation>> CustomRootsAsync(string id, string account, CancellationToken ct) =>
        GetTransferRootsAsync(id, account, ct);

    public async Task<IReadOnlyList<TransferLocation>> GetTransferRootsAsync(string id, string account, CancellationToken ct)
    {
        var (session, owner) = await OpenTransferSessionAsync(id, account, ct);
        using var lifetime = owner;
        if (session is null) throw new ArgumentException("Choose a cloud service to list its roots.", nameof(id));
        var roots = await session.GetRootsAsync(account, ct);
        foreach (var root in roots)
        {
            TransferValidation.ValidateLocation(root);
            if (root.Provider != id || root.AccountId != account) throw new InvalidDataException("The connector returned a root for another account.");
        }
        return roots;
    }
}
