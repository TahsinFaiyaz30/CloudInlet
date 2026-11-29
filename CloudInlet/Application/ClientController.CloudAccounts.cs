using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using CloudInlet.Core;
using CloudInlet.Core.OneDrive;
using CloudInlet.Connectors;
using System.Text.Json;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    private readonly ConcurrentDictionary<string, IOneDriveSession> _oneDriveClients = new(StringComparer.Ordinal);
    private readonly object _oneDriveVaultGate = new();
    public IReadOnlyList<ClientStorage.OneDriveConnection> OneDriveAccounts => _storage.LoadOneDriveConnections();

    private IOneDriveConnector OneDriveConnector => (IOneDriveConnector)Connectors.Provider("onedrive");

    public Task<OneDriveDeviceCode> BeginOneDriveSignInAsync(string clientId, string tenant = "common", CancellationToken cancellationToken = default)
    {
        var options = OneDriveSignInConfiguration.Resolve(clientId, tenant);
        return OneDriveConnector.BeginSignInAsync(options.ClientId, options.Tenant, cancellationToken);
    }

    public async Task<ClientStorage.OneDriveConnection> CompleteOneDriveSignInAsync(string clientId, string tenant,
        OneDriveDeviceCode code, CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var options = OneDriveSignInConfiguration.Resolve(clientId, tenant);
        var tokens = await OneDriveConnector.CompleteSignInAsync(options.ClientId, options.Tenant, code, operation.Token);
        var client = OpenOneDrive("", options.ClientId, options.Tenant, tokens);
        ConfigureOneDriveTransport(client, Settings);
        var drives = await client.ListDrivesAsync(operation.Token);
        var drive = drives.FirstOrDefault() ?? throw new IOException("This Microsoft account has no accessible OneDrive. Set up OneDrive and sign in again.");
        ClientStorage.OneDriveConnection profile;
        lock (_oneDriveVaultGate)
        {
            operation.Token.ThrowIfCancellationRequested();
            var accounts = _storage.LoadOneDriveConnections();
            var id = OneDriveAccountId(options.ClientId, drive.Id, accounts);
            profile = new(id, string.IsNullOrWhiteSpace(drive.Owner) ? drive.Name : drive.Owner, options.ClientId, options.Tenant, tokens);
            _storage.SaveOneDriveConnections(accounts.Where(item => item.Id != id).Append(profile).ToArray());
            _oneDriveClients.TryRemove(id, out _);
        }
        AddActivity(new(DateTimeOffset.UtcNow, Core.ActivityKind.Information, "", "Connected OneDrive · " + profile.Name));
        NotifyChanged();
        return profile;
    }

    internal static string OneDriveAccountId(string clientId, string driveId, IReadOnlyList<ClientStorage.OneDriveConnection> accounts)
    {
        string Key(string app) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(app + "|" + driveId)))[..24];
        var id = Key(clientId);
        if (clientId != OneDriveSignInConfiguration.DefaultClientId || accounts.Any(a => a.Id == id)) return id;

        // A user who reconnects the same verified primary drive keeps the ID in saved transfer jobs.
        var oldId = Key(OneDriveSignInConfiguration.PreviousClientId);
        return accounts.Any(a => a.Id == oldId && a.ClientId is
            OneDriveSignInConfiguration.PreviousClientId or OneDriveSignInConfiguration.DefaultClientId) ? oldId : id;
    }

    private IOneDriveSession GetOneDriveClient(string accountId)
    {
        if (Connectors.Issue("onedrive") is { } issue) throw new Core.Connectors.ConnectorUnavailableException(issue);
        lock (_oneDriveVaultGate)
        {
            if (_oneDriveClients.TryGetValue(accountId, out var existing)) return existing;
            var account = _storage.LoadOneDriveConnections().SingleOrDefault(item => item.Id == accountId)
                ?? throw new IOException("Reconnect the original OneDrive account to continue this transfer.");
            var client = OpenOneDrive(accountId, account.ClientId, account.Tenant, account.Tokens,
                (tokens, ct) =>
                {
                    lock (_oneDriveVaultGate)
                    {
                        ct.ThrowIfCancellationRequested();
                        var accounts = _storage.LoadOneDriveConnections().ToArray();
                        var index = Array.IndexOf(accounts, account);
                        if (index < 0) throw new IOException("The saved OneDrive connection changed while its session was refreshing. Reopen the connection to continue.");
                        accounts[index] = account with { Tokens = tokens };
                        _storage.SaveOneDriveConnections(accounts);
                        account = accounts[index];
                    }
                    return Task.CompletedTask;
                });
            ConfigureOneDriveTransport(client, Settings);
            _oneDriveClients[accountId] = client;
            return client;
        }
    }

    private IOneDriveSession OpenOneDrive(string id, string clientId, string tenant, OneDriveTokenSet tokens,
        Func<OneDriveTokenSet, CancellationToken, Task>? save = null) => (IOneDriveSession)OneDriveConnector.Open(
        new(id, _transferBandwidth, JsonSerializer.Serialize(tokens), save is null ? null :
            (value, ct) => save(JsonSerializer.Deserialize<OneDriveTokenSet>(value)!, ct),
            new Dictionary<string, string> { ["clientId"] = clientId, ["tenant"] = tenant }) { CreateHttpHandler = _connectorTransport });

    private static void ConfigureOneDriveTransport(IOneDriveSession client, AppSettings settings)
    {
        var limits = TransferLimits.For(settings);
        client.Configure(settings.UploadBytesPerSecond, settings.DownloadBytesPerSecond, limits.Uploads, limits.Downloads);
    }

    public Task<IReadOnlyList<OneDriveDrive>> GetOneDriveDrivesAsync(string accountId, CancellationToken cancellationToken = default) =>
        GetOneDriveClient(accountId).ListDrivesAsync(cancellationToken);

    public async Task<TransferLocation> GetOneDriveRootAsync(string accountId, string driveId, CancellationToken cancellationToken = default)
    {
        var root = await GetOneDriveClient(accountId).GetRootAsync(driveId, cancellationToken);
        var account = OneDriveAccounts.Single(item => item.Id == accountId);
        return new("onedrive", accountId, driveId, root.Id, "", "OneDrive · " + account.Name);
    }

    public TransferLocation GetB2TransferRoot(string bucketId, string bucketName, string prefix = "") =>
        new("b2", Settings.AccountId, bucketId, "", Core.Sync.PathRules.NormalizePrefix(prefix), "Backblaze B2 · " + bucketName);

    public TransferLocation GetBackupTransferLocation(string name)
    {
        var folder = Settings.Backups.Single(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return GetB2TransferRoot(Settings.BucketId, Settings.BucketName,
            Settings.Prefix + Path.GetRelativePath(Settings.RootPath, folder.DestinationPath).Replace('\\', '/') + "/");
    }
}
