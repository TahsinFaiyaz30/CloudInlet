using CloudInlet.Core.Transfers;

namespace CloudInlet.Connectors;

/// <summary>A provider-authorized HTTPS GET for one immutable file version. The URL is a bearer secret.</summary>
public sealed record WebReadGrant(Uri Url, string Version, DateTimeOffset ExpiresAt);

/// <summary>Optional support for web access without transferring the provider account credential.</summary>
public interface IWebReadGrantEndpoint
{
    Task<WebReadGrant> CreateReadGrantAsync(TransferEntry reviewed, DateTimeOffset requestedExpiry, CancellationToken token);
}

/// <summary>Connector-owned provisioning for an independently reachable gateway or a supported hosted protocol.</summary>
public sealed record WebLiveBinding(string Protocol, string? Gateway, System.Text.Json.JsonElement? Settings);
/// <summary>Optional connector-owned guidance and consent for an existing, less narrowly scoped storage key.</summary>
public sealed record WebSetupAdvice(string Description, bool CredentialsOptional = false, string? ParentScopeField = null, string? ParentScopeLabel = null);
public interface IWebLiveConnector
{
    IReadOnlyList<ConnectorField> WebFields { get; }
    WebSetupAdvice? SetupAdvice => null;
    /// <summary>Upgrade an existing scope without issuing fresh credentials or extending its lifetime.</summary>
    Task<WebLiveBinding> UpdateWebAsync(TransferLocation location, WebLiveBinding existing, CancellationToken token) =>
        Task.FromResult(existing);
    Task<WebLiveBinding> ConfigureWebAsync(TransferLocation location, IReadOnlyDictionary<string, string> fields,
        bool writable, DateTimeOffset? expiresAt, CancellationToken token);
}

/// <summary>Optionally subscribe a storage location to a signed CloudInlet notification receiver.</summary>
public interface IWebNotificationConnector
{
    Task EnableNotificationsAsync(TransferLocation location, Uri receiver, string signingSecret, CancellationToken token);
}
