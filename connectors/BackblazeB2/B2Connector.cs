using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudInlet.Core.B2;

public sealed class B2Connector : IProviderConnector, IConnectorAccountSetup
{
    public string Id => "b2";
    public ConnectorCapabilities Capabilities => ConnectorCapabilities.Browse | ConnectorCapabilities.Read |
        ConnectorCapabilities.Write | ConnectorCapabilities.DeleteExactVersion | ConnectorCapabilities.Verify |
        ConnectorCapabilities.ResumableUpload | ConnectorCapabilities.ObjectKeys | ConnectorCapabilities.Checksums |
        ConnectorCapabilities.ServerCopy | ConnectorCapabilities.FolderBackup | ConnectorCapabilities.AccountSetup | ConnectorCapabilities.Purge |
        ConnectorCapabilities.WebReadGrant | ConnectorCapabilities.WindowsSync;
    public IReadOnlyList<ConnectorField> Fields { get; } =
        [new("name", "Account label (optional)"), new("keyId", "Application key ID"), new("applicationKey", "Application key", true)];

    public Task<ConnectorAccount> ConnectAsync(IReadOnlyDictionary<string, string> values, CancellationToken token) =>
        ConnectAsync(values, new("", new()), token);

    public async Task<ConnectorAccount> ConnectAsync(IReadOnlyDictionary<string, string> values, ConnectorContext context, CancellationToken token)
    {
        var keyId = values.GetValueOrDefault("keyId")?.Trim();
        var key = values.GetValueOrDefault("applicationKey")?.Trim();
        if (string.IsNullOrEmpty(keyId) || string.IsNullOrEmpty(key)) throw new ArgumentException("Enter the B2 application key ID and application key.");
        var credentials = new B2Credentials(keyId, key);
        using var store = (B2CloudStore)Open(context);
        var account = await store.ConnectAsync(credentials, token).ConfigureAwait(false);
        var label = values.GetValueOrDefault("name")?.Trim();
        var defaultLabel = account.AccountId + " · " + keyId[^Math.Min(6, keyId.Length)..];
        return new(ConnectionId(account.AccountId, keyId), string.IsNullOrEmpty(label) ? defaultLabel : label, JsonSerializer.Serialize(credentials))
            { PhysicalAccountId = account.AccountId };
    }

    private static string ConnectionId(string account, string keyId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + ":" + keyId))).ToLowerInvariant();

    public IConnectorSession Open(ConnectorContext context)
    {
        var store = new B2CloudStore(context.CreateHttpHandler?.Invoke(), bandwidthBudget: context.Bandwidth);
        if (!string.IsNullOrEmpty(context.AccountId)) store.BindTransferConnection(context.AccountId);
        return store;
    }

    public async Task<IConnectorSession> OpenAsync(ConnectorContext context, CancellationToken token)
    {
        var credentials = JsonSerializer.Deserialize<B2Credentials>(context.Credential ?? "null")
            ?? throw new IOException("Reconnect the selected Backblaze B2 account.");
        var store = (B2CloudStore)Open(context);
        try
        {
            var account = await store.ConnectAsync(credentials, token).ConfigureAwait(false);
            if (context.Options?.GetValueOrDefault("physicalAccountId") is { } expected
                ? expected != account.AccountId
                : context.AccountId != ConnectionId(account.AccountId, credentials.KeyId) && context.AccountId != account.AccountId)
                throw new IOException("The saved key belongs to a different Backblaze B2 connection.");
            return store;
        }
        catch { store.Dispose(); throw; }
    }
}

public sealed partial class B2CloudStore : IBackupSession, IConnectorFolderScope, IWebLiveConnector, IWebNotificationConnector, IWindowsSyncConnector
{
    private string? _transferConnection;
    internal string TransferConnectionId => _transferConnection ?? TransferAccountId;
    internal void BindTransferConnection(string id) => _transferConnection = id;
    internal bool CanCopyFrom(string account, string bucket, string key)
    {
        var auth = Current;
        return account == auth.Account.AccountId && auth.Account.Capabilities.Contains("readFiles") &&
            (auth.AllowedBuckets is null || auth.AllowedBuckets.Any(b => b.Id == bucket)) &&
            key.StartsWith(auth.Account.AllowedNamePrefix ?? "", StringComparison.Ordinal);
    }
    public async Task<(CloudAccount Account, CloudBucket Bucket)> ConnectBackupAsync(B2Credentials credentials, string bucketName,
        string prefix, CancellationToken ct)
    {
        var account = await ConnectAsync(credentials, ct);
        var required = new[] { "listFiles", "readFiles", "writeFiles" };
        if (required.Any(capability => !account.Capabilities.Contains(capability)))
            throw new IOException("This application key needs listFiles, readFiles, and writeFiles access to the selected B2 bucket.");
        var bucket = (await ListBucketsAsync(ct)).SingleOrDefault(b => b.Name == bucketName)
            ?? throw new IOException("The application key cannot access that bucket. Check its bucket restriction and List All Bucket Names permission.");
        if (account.AllowedNamePrefix is { Length: > 0 } allowed && !prefix.StartsWith(allowed, StringComparison.Ordinal))
            throw new IOException("The selected cloud folder is outside the application key's permitted file prefix.");
        BindSyncTrash(bucket.Id, prefix);
        return (account, bucket);
    }
    public async Task<IReadOnlyList<TransferLocation>> GetRootsAsync(string accountId, CancellationToken token)
    {
        if (accountId != TransferConnectionId) throw new IOException("The requested buckets belong to a different B2 connection.");
        var prefix = Current.Account.AllowedNamePrefix ?? "";
        var folder = prefix[..(prefix.LastIndexOf('/') + 1)];
        return (await ListBucketsAsync(token)).Select(b => new TransferLocation("b2", accountId, b.Id, "", folder,
            folder == prefix ? b.Name : $"{b.Name} · keys beginning with {prefix}")).ToArray();
    }
    internal string TransferListingPrefix(string folder)
    {
        // B2 can grant a filename prefix such as "logs/run-". Preserve the filenames relative to "logs/".
        var allowed = Current.Account.AllowedNamePrefix ?? "";
        return folder == allowed[..(allowed.LastIndexOf('/') + 1)] ? allowed : folder;
    }
    public Task<TransferFolderScope> GetFolderScopeAsync(TransferLocation location, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (location.Provider != "b2" || location.AccountId != TransferConnectionId)
            throw new InvalidDataException("The selected B2 location belongs to another account.");
        var folder = location.Path.Length == 0 ? "" : location.Path.TrimEnd('/') + "/";
        ValidateAccess(location.ContainerId, TransferListingPrefix(folder), "listFiles");
        return Task.FromResult(new TransferFolderScope(TransferAccountId, location.Path, CaseSensitive: true) { IsFixedPrefix = true });
    }
    public async Task<WindowsSyncBinding> OpenWindowsSyncAsync(TransferLocation location, CancellationToken token)
    {
        var scope = await GetFolderScopeAsync(location, token);
        var prefix = CloudInlet.Core.Sync.ConnectorPaths.NormalizePrefix(scope.Path);
        foreach (var capability in new[] { "listFiles", "readFiles", "writeFiles" })
            ValidateAccess(location.ContainerId, prefix, capability);
        BindSyncTrash(location.ContainerId, prefix);
        return new(WindowsSyncBinding.IdentityFor(location.Provider,TransferAccountId,location.ContainerId), location.ContainerId, prefix, this);
    }
    public ITransferEndpoint OpenEndpoint(TransferLocation location) => new B2TransferEndpoint(this, location);
}
