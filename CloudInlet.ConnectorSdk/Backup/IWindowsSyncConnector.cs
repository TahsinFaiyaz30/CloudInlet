using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Connectors;

/// <summary>Maps a location selected through the connector's own account picker into a Windows sync root.
/// StorageIdentity and the normalized Prefix must identify the same storage after reconnecting.
/// The account session owns the store for the lifetime of the root. An optional change feed can come from either.</summary>
public sealed record WindowsSyncBinding(string StorageIdentity, string Container, string Prefix, ICloudStore Store, ICloudChangeFeed? Feed = null)
{
    public static string IdentityFor(string provider, string physicalAccount, string container) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new[] { provider, physicalAccount, container }))).ToLowerInvariant();
}

public interface IWindowsSyncConnector
{
    Task<WindowsSyncBinding> OpenWindowsSyncAsync(TransferLocation location, CancellationToken token);
}
