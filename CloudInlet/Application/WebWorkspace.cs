using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed record WebFolder(TransferLocation Location, string RequestId, string? ConnectionId);
internal sealed record WebProfile(string WebOrigin, string ApiOrigin, byte[] OwnerKey, string? WorkspaceId, List<WebFolder> Folders,
    bool SetupComplete = false);
internal sealed record WebDestination(string? ConnectionId, string? Storage, string Path, bool Reveal, bool WholeBucket)
{
    internal static WebDestination ForBackup(IEnumerable<WebFolder> folders, Func<TransferLocation, bool> belongs,
        string storage, string path, bool reveal, bool wholeBucket)
    {
        var matches = folders.Where(f => f.ConnectionId is not null && belongs(f.Location))
            .Select(f => (f.ConnectionId, Prefix: f.Location.Path.Trim('/')))
            .Where(f => f.Prefix.Length == 0 || path == f.Prefix || path.StartsWith(f.Prefix + "/", StringComparison.Ordinal));
        var match = (wholeBucket ? matches.OrderBy(f => f.Prefix.Length) : matches.OrderByDescending(f => f.Prefix.Length)).FirstOrDefault();
        if (match.ConnectionId is null) return new(null, storage, path, reveal, wholeBucket);
        var relative = wholeBucket ? "" : path[match.Prefix.Length..].TrimStart('/');
        return new(match.ConnectionId, null, relative, reveal && relative.Length > 0, wholeBucket);
    }
}
internal sealed record WebAccessMode(string Mode, string? Username);
internal sealed record WebDevice(string Id, string Name, JsonElement Created, [property: JsonPropertyName("last_used")] JsonElement LastUsed, JsonElement Revoked)
{
    public bool IsRevoked => Revoked.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False) &&
        !(Revoked.ValueKind == JsonValueKind.Number && Revoked.TryGetInt64(out var flag) && flag == 0);
}
internal sealed record WebFile(string Id, string Path, long Size, string Version, bool Directory, DateTimeOffset Modified,
    string? Url, DateTimeOffset? ExpiresAt);

internal sealed partial class WebWorkspace(string directory, HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly byte[] Entropy = "CloudInlet.WebWorkspace.v1"u8.ToArray();
    private readonly string _path = Path.Combine(directory, "web-workspace.dpapi");
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal bool HasSavedProfile => File.Exists(_path);

    internal WebProfile? Load()
    {
        if (!File.Exists(_path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
        try
        {
            var profile = JsonSerializer.Deserialize<WebProfile>(plain, Json);
            if (profile is null || profile.OwnerKey is not { Length: 32 } || profile.Folders is null ||
                profile.WorkspaceId is not null && !ValidId(profile.WorkspaceId)) throw new InvalidDataException("Invalid saved web workspace.");
            return profile;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void Save(WebProfile profile)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(profile, Json);
        try { ClientStorage.AtomicWrite(_path, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static bool ValidId(string id) => id.Length == 32 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal static string Origin(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0 || uri.AbsolutePath != "/")
            throw new ArgumentException("Enter the trusted website origin, including https:// and without a path. HTTP is available on loopback for local development.");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal static byte[] Derive(ReadOnlySpan<byte> context, byte[] key)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(context);
        hash.AppendData(key);
        return hash.GetHashAndReset();
    }
    internal static string Proof(byte[] key) => Base64Url(Derive("CloudInlet owner v1\n"u8, key));

    internal async Task<Uri> CreatePairingAsync(CancellationToken token)
    {
        var profile = ReadyProfile();
        var key = RandomNumberGenerator.GetBytes(32);
        var vaultKey = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new { key = Base64Url(vaultKey) }, Json);
        try
        {
            using var request = Authorized(profile, HttpMethod.Post, "/api/pairings");
            request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, proof = Base64Url(Derive("CloudInlet pair v1\n"u8, key)), box = Seal(key, plain) });
            var id = await SendForIdAsync(request, token);
            return new Uri(profile.WebOrigin + "/?workspace=" + profile.WorkspaceId + "#pair=" + id + "." + Base64Url(key));
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(vaultKey); }
    }

    internal async Task<Uri> OpenInBrowserAsync(string? connectionId, bool pair, CancellationToken token, WebDestination? destination = null)
    {
        var profile = ReadyProfile();
        if (connectionId is not null && (!ValidId(connectionId) || !profile.Folders.Any(folder => folder.ConnectionId == connectionId)))
            throw new ArgumentException("Choose a published location in this workspace.", nameof(connectionId));
        var target = new UriBuilder(profile.WebOrigin)
        {
            Query = "workspace=" + profile.WorkspaceId + (connectionId is null ? "" : "&location=" + connectionId)
        };
        var fragment = new List<string>();
        if (pair) fragment.Add((await CreatePairingAsync(token)).Fragment[1..]);
        if (destination is not null)
        {
            if (destination.Storage is not null) fragment.Add("storage=" + destination.Storage);
            if (destination.Path.Length > 0) fragment.Add((destination.Reveal ? "reveal=" : "folder=") + Uri.EscapeDataString(destination.Path));
            if (destination.WholeBucket && destination.Storage is not null) fragment.Add("root=1");
        }
        target.Fragment = string.Join("&", fragment);
        return target.Uri;
    }

    private WebProfile ReadyProfile()
    {
        var profile = Load();
        return profile is { WorkspaceId: not null } ? profile : throw new InvalidOperationException("Finish web workspace setup first.");
    }
    private static HttpRequestMessage Authorized(WebProfile profile, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, profile.ApiOrigin + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Proof(profile.OwnerKey));
        return request;
    }
    internal async Task<WebDevice[]> DevicesAsync(CancellationToken token)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Get, "/api/devices?workspaceId=" + profile.WorkspaceId);
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Device lookup returned HTTP {(int)response.StatusCode}.");
        return (await response.Content.ReadFromJsonAsync<DeviceList>(cancellationToken: token))?.Devices
            ?? throw new InvalidDataException("The web service returned an invalid device list.");
    }
    private sealed record DeviceList(WebDevice[] Devices);
    internal async Task RevokeDeviceAsync(string id, CancellationToken token)
    {
        if (!ValidId(id)) throw new ArgumentException("Invalid device identity.");
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Delete, "/api/devices/" + id + "?workspaceId=" + profile.WorkspaceId);
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Device removal returned HTTP {(int)response.StatusCode}.");
    }

    internal async Task<WebAccessMode> AccessModeAsync(CancellationToken token)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Get, "/api/access-mode?workspaceId=" + profile.WorkspaceId);
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Access mode lookup returned HTTP {(int)response.StatusCode}.");
        var access = await response.Content.ReadFromJsonAsync<WebAccessMode>(cancellationToken: token);
        return access is { Mode: "pairing" or "password" } ? access : throw new InvalidDataException("Invalid workspace access mode.");
    }

    internal async Task SetAccessModeAsync(string? username, string? password, CancellationToken token)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, password is null ? HttpMethod.Put : HttpMethod.Post,
            password is null ? "/api/access-mode" : "/api/account");
        if (password is null)
            request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, mode = "pairing" });
        else
        {
            username = ValidatePasswordLogin(username, password);
            var salt = RandomNumberGenerator.GetBytes(16);
            var input = Encoding.UTF8.GetBytes(password);
            var vaultKey = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
            var plain = JsonSerializer.SerializeToUtf8Bytes(new { key = Base64Url(vaultKey) }, Json);
            try
            {
                var keys = await Task.Run(() => Rfc2898DeriveBytes.Pbkdf2(input, salt, 600_000, HashAlgorithmName.SHA256, 64), token);
                try { request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, username, salt = Base64Url(salt),
                    loginProof = Base64Url(keys[..32]), box = Seal(keys.AsSpan(32), plain) }); }
                finally { CryptographicOperations.ZeroMemory(keys); }
            }
            finally { CryptographicOperations.ZeroMemory(input); CryptographicOperations.ZeroMemory(vaultKey); CryptographicOperations.ZeroMemory(plain); }
        }
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) throw new InvalidOperationException("This username is already registered.");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Access mode update returned HTTP {(int)response.StatusCode}.");
        if (!profile.SetupComplete)
        {
            await _gate.WaitAsync(token);
            try { Save(ReadyProfile() with { SetupComplete = true }); }
            finally { _gate.Release(); }
        }
    }

    internal static string ValidatePasswordLogin(string? username, string password)
    {
        username = username?.Trim().ToLowerInvariant();
        if (username is null || username.Length is < 3 or > 64 || !char.IsAsciiLetterOrDigit(username[0]) ||
            !username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            throw new ArgumentException("Use 3–64 letters, numbers, periods, underscores or hyphens for the username.");
        if (password.Length is < 12 or > 1024) throw new ArgumentException("Use a password of 12–1,024 characters.");
        return username;
    }

    internal async Task<WebProfile> EnrollAsync(string web, string api, CancellationToken token)
    {
        web = Origin(web);
        api = string.IsNullOrWhiteSpace(api) ? web : Origin(api);
        await _gate.WaitAsync(token);
        try
        {
            var profile = Load();
            if (profile is not null && (profile.WebOrigin != web || profile.ApiOrigin != api))
            {
                if (profile.WorkspaceId is not null) throw new InvalidOperationException("The workspace belongs to another site.");
                profile = null; // A mistyped origin must never receive a key registered with the corrected site.
            }
            profile ??= new(web, api, RandomNumberGenerator.GetBytes(32), null, []);
            if (profile.WorkspaceId is not null) return profile;
            Save(profile);
            using var request = new HttpRequestMessage(HttpMethod.Post, api + "/api/workspaces")
                { Content = JsonContent.Create(new { proof = Proof(profile.OwnerKey) }) };
            var id = await SendForIdAsync(request, token);
            profile = profile with { WorkspaceId = id };
            Save(profile);
            return profile;
        }
        finally { _gate.Release(); }
    }

    internal async Task PublishAsync(TransferLocation location, IReadOnlyList<WebFile> entries, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var profile = Load() ?? throw new InvalidOperationException("Set up CloudInlet Web first.");
            if (profile.WorkspaceId is null) throw new InvalidOperationException("Finish web workspace setup first.");
            var index = profile.Folders.FindIndex(f => SameLocation(f.Location, location));
            var retryingCreate = index >= 0 && profile.Folders[index].ConnectionId is null;
            if (index < 0)
            {
                index = profile.Folders.Count;
                profile.Folders.Add(new(location, Base64Url(RandomNumberGenerator.GetBytes(24)), null));
                Save(profile);
            }
            var folder = profile.Folders[index];
            var expiresAt = entries.Min(f => f.ExpiresAt);
            if (expiresAt <= DateTimeOffset.UtcNow) throw new IOException("A grant expired during preparation. Select a smaller folder and try again.");
            var name = location.Path.Trim('/').Split('/').LastOrDefault();
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { name = string.IsNullOrWhiteSpace(name) ? location.DisplayName : name,
                mode = "direct", entries, expiresAt }, Json);
            string box;
            var vaultKey = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
            try { box = Seal(vaultKey, payload); }
            finally { CryptographicOperations.ZeroMemory(payload); CryptographicOperations.ZeroMemory(vaultKey); }
            var id = await SaveConnectionAsync(profile, folder.ConnectionId, folder.RequestId, box, token);
            profile.Folders[index] = folder with { ConnectionId = id, Location = location };
            Save(profile);
            // The first POST may have succeeded before its acknowledgement was lost.
            // Its idempotent replay identifies that connection; PUT the newly prepared grants.
            if (retryingCreate) await SaveConnectionAsync(profile, id, folder.RequestId, box, token);
        }
        finally { _gate.Release(); }
    }

    private async Task<string> SaveConnectionAsync(WebProfile profile, string? connectionId, string requestId, string box, CancellationToken token)
    {
        using var request = Authorized(profile, connectionId is null ? HttpMethod.Post : HttpMethod.Put,
            connectionId is null ? "/api/connections" : "/api/connections/" + connectionId);
        request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, mode = "direct", box });
        if (connectionId is null) request.Headers.Add("Idempotency-Key", requestId);
        var id = await SendForIdAsync(request, token);
        if (connectionId is not null && id != connectionId) throw new InvalidDataException("The API returned another connection.");
        return id;
    }

    internal static bool SameLocation(TransferLocation a, TransferLocation b) =>
        a.Provider == b.Provider && a.AccountId == b.AccountId && a.ContainerId == b.ContainerId && a.FolderId == b.FolderId && a.Path == b.Path;

    internal static string Seal(ReadOnlySpan<byte> key, byte[] plain)
    {
        if (plain.Length > 1_499_972) throw new InvalidDataException("This folder exceeds the encrypted catalog size limit. Select a smaller folder.");
        var envelope = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(envelope.AsSpan(0, 12), plain, envelope.AsSpan(12, plain.Length), envelope.AsSpan(12 + plain.Length), "CloudInlet vault v1"u8);
        return Base64Url(envelope);
    }

    private async Task<string> SendForIdAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"The workspace API returned HTTP {(int)response.StatusCode}. Check the configured address and try again.");
        var id = (await response.Content.ReadFromJsonAsync<ApiId>(cancellationToken: token))?.Id;
        return id is not null && ValidId(id) ? id : throw new InvalidDataException("The workspace API returned an invalid identifier.");
    }
    private sealed record ApiId(string Id);
}
