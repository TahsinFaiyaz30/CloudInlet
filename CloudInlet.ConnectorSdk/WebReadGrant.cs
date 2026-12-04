using CloudInlet.Core.Transfers;

namespace CloudInlet.Connectors;

/// <summary>A provider-authorized HTTPS GET for one immutable file version. The URL is a bearer secret.</summary>
public sealed record WebReadGrant(Uri Url, string Version, DateTimeOffset ExpiresAt);

/// <summary>Optional support for web access without transferring the provider account credential.</summary>
public interface IWebReadGrantEndpoint
{
    Task<WebReadGrant> CreateReadGrantAsync(TransferEntry reviewed, DateTimeOffset requestedExpiry, CancellationToken token);
}
