using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Connectors;

[Flags]
public enum ConnectorCapabilities
{
    None = 0, Browse = 1, Read = 2, Write = 4, DeleteExactVersion = 8, Verify = 16,
    ResumableUpload = 32, ServerCopy = 64, FolderBackup = 128, ObjectKeys = 256,
    HierarchicalFolders = 512, Checksums = 1024, AccountSetup = 2048, Purge = 4096, WebReadGrant = 8192,
    WebConditionalEdit = 16384, WebOrganize = 32768, WindowsSync = 65536
}

/// <summary>One account's protected credential and settings. The host owns persistence and aggregate limits.</summary>
public sealed record ConnectorContext(string AccountId, TransferBandwidthBudget Bandwidth, string? Credential = null,
    Func<string, CancellationToken, Task>? SaveCredential = null, IReadOnlyDictionary<string, string>? Options = null)
{
    /// <summary>Optional host-supplied transport for isolated tests, proxies or diagnostics.</summary>
    public Func<HttpMessageHandler>? CreateHttpHandler { get; init; }
}

public interface IProviderConnector
{
    string Id { get; }
    ConnectorCapabilities Capabilities { get; }
    IConnectorSession Open(ConnectorContext context);
    /// <summary>Open an account session, including any connector-specific credential verification.</summary>
    Task<IConnectorSession> OpenAsync(ConnectorContext context, CancellationToken token) => Task.FromResult(Open(context));
}

public interface IConnectorSession
{
    Task<IReadOnlyList<TransferLocation>> GetRootsAsync(string accountId, CancellationToken cancellationToken);
    ITransferEndpoint OpenEndpoint(TransferLocation location);
}

/// <summary>Describes a selected folder's physical namespace for transfers within one container.
/// Use an empty account scope for containers shared between logins.</summary>
public sealed record TransferFolderScope(string AccountScope, string Path, bool CaseSensitive = false)
{
    /// <summary>True for literal object-key prefixes. Renaming a folder cannot redirect a running endpoint.</summary>
    public bool IsFixedPrefix { get; init; }
}

public interface IConnectorFolderScope
{
    Task<TransferFolderScope> GetFolderScopeAsync(TransferLocation location, CancellationToken token);
}

/// <summary>Explicit cloud-only removal of a previewed current version. Never delete a directory recursively.</summary>
public interface IConnectorPurgeEndpoint
{
    bool SupportsFolderMarkers => false;
    Task PurgeAsync(TransferEntry reviewed, CancellationToken token);
}

/// <summary>Opt-in permanent removal. List immutable versions newest first per path. Delete only the reviewed version without revealing an older one.</summary>
public interface IConnectorVersionPurgeEndpoint
{
    Task<TransferDiscoveryPage> DiscoverVersionsAsync(string? cursor, CancellationToken token);
    Task PurgeVersionAsync(TransferEntry reviewed, CancellationToken token);
}

/// <summary>A component exports a contract agreed with its dependent. Components have no accounts or transfer endpoints.</summary>
public interface IConnectorComponent { }

public sealed record ConnectorField(string Id, string Label, bool Secret = false);
public sealed record ConnectorAccount(string Id, string Name, string Credential)
{
    /// <summary>Physical account shared by independently scoped credentials, when the provider supports them.</summary>
    public string? PhysicalAccountId { get; init; }
    /// <summary>Optional picker hint. Only applies if the container is still returned by this account.</summary>
    public string? PreferredContainerId { get; init; }
}

/// <summary>Optional interactive account setup. The host renders the fields and protects the resulting opaque credential.</summary>
public interface IConnectorAccountSetup
{
    IReadOnlyList<ConnectorField> Fields { get; }
    Task<ConnectorAccount> ConnectAsync(IReadOnlyDictionary<string, string> values, CancellationToken token);
    Task<ConnectorAccount> ConnectAsync(IReadOnlyDictionary<string, string> values, ConnectorContext context, CancellationToken token) =>
        ConnectAsync(values, token);
}
