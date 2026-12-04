using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudInlet.Connectors;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Transfers;

namespace CloudInlet.WebGateway;

internal sealed class GatewaySettings
{
    public required string WorkspaceId { get; init; }
    public required string ConnectionId { get; init; }
    public required string ApiOrigin { get; init; }
    public required string WebOrigin { get; init; }
    public required string ListenOrigin { get; init; }
    public required string RegistryDirectory { get; init; }
    public required TransferLocation Location { get; init; }
    public string? CredentialFile { get; init; }
    public Dictionary<string, string> Options { get; init; } = [];
    public int MaxEntries { get; init; } = 20000;
    public int MaxConcurrentRequests { get; init; } = 12;
    public string? OfficialSourceFile { get; init; }
    public bool AllowRestore { get; init; }
    public bool AllowEdit { get; init; }
    public bool AllowFileManagement { get; init; }
    public string? TrashKeyPrefix { get; init; }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static GatewaySettings Load(string path)
    {
        var settings = JsonSerializer.Deserialize<GatewaySettings>(File.ReadAllBytes(path), Json)
            ?? throw new InvalidDataException("The gateway configuration is empty.");
        foreach (var address in new[] { settings.ApiOrigin, settings.WebOrigin, settings.ListenOrigin })
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Query.Length > 0 ||
                uri.Fragment.Length > 0 || uri.AbsolutePath != "/" ||
                (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)))
                throw new InvalidDataException("Set each origin to an HTTPS origin or a loopback HTTP origin.");
        }
        var location = settings.Location;
        if (string.IsNullOrWhiteSpace(settings.WorkspaceId) || string.IsNullOrWhiteSpace(settings.ConnectionId) ||
            location is null || !ConnectorFormat.ValidId(location.Provider) || string.IsNullOrWhiteSpace(location.AccountId) ||
            string.IsNullOrWhiteSpace(location.ContainerId) || string.IsNullOrWhiteSpace(location.DisplayName) ||
            location.FolderId is null || location.Path is null || settings.Options is null ||
            !Path.IsPathFullyQualified(settings.RegistryDirectory) ||
            (settings.CredentialFile is not null && !Path.IsPathFullyQualified(settings.CredentialFile)) ||
            (settings.OfficialSourceFile is not null && !Path.IsPathFullyQualified(settings.OfficialSourceFile)) ||
            settings.MaxEntries is < 1 or > 50000 || settings.MaxConcurrentRequests is < 1 or > 64)
            throw new InvalidDataException("Check the gateway identity, absolute paths, location, and inventory limits.");
        if (settings.TrashKeyPrefix is { } prefix)
        {
            if (!prefix.StartsWith(GatewayRecovery.FolderPrefix(location.Path), StringComparison.Ordinal))
                throw new InvalidDataException("The trash key prefix must be inside the approved location.");
            if (prefix.Length > 0) GatewayInventory.ValidatePath(prefix.TrimEnd('/'));
        }
        return settings;
    }

    public ConnectorManager CreateManager()
    {
        var official = OfficialSourceFile ?? Path.Combine(AppContext.BaseDirectory, "official-source.json");
        return new(RegistryDirectory, ConnectorFormat.Parse<ConnectorSource>(File.ReadAllBytes(official)));
    }

    private byte[] Entropy() => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new[] { "CloudInlet.WebGateway.v1", WorkspaceId, ConnectionId, Location.Provider, Location.AccountId }));

    public string? ReadCredential()
    {
        if (CredentialFile is null) return null;
        var clear = ProtectedData.Unprotect(File.ReadAllBytes(CredentialFile), Entropy(), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public Task SaveCredentialAsync(string value, CancellationToken ct)
    {
        if (CredentialFile is null) throw new InvalidDataException("Set an absolute credentialFile for this connector.");
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 * 1024)
            throw new InvalidDataException("The connector credential must contain between 1 and 1048576 characters.");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(CredentialFile)!);
        var clear = Encoding.UTF8.GetBytes(value);
        var temp = CredentialFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var cipher = ProtectedData.Protect(clear, Entropy(), DataProtectionScope.CurrentUser);
            using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                target.Write(cipher);
                target.Flush(true);
            }
            File.Move(temp, CredentialFile, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(temp);
        }
        return Task.CompletedTask;
    }

    public async Task<(IConnectorSession Session, ConnectorCapabilities Capabilities)> OpenSession(CancellationToken ct)
    {
        var connector = CreateManager().Provider(Location.Provider);
        if (!connector.Capabilities.HasFlag(ConnectorCapabilities.Read))
            throw new InvalidDataException("The selected connector cannot read files.");
        var session = await connector.OpenAsync(new(Location.AccountId, new(), ReadCredential(),
            CredentialFile is null ? null : SaveCredentialAsync, Options), ct);
        return (session, connector.Capabilities);
    }
}
