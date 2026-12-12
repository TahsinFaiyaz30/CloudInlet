using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed record WebFolder(TransferLocation Location, string RequestId, string? ConnectionId, bool Live = false, string? Protocol = null, string? ConnectorVersion = null, bool Writable = false, DateTimeOffset? Until = null, string? Binding = null, bool Notifications = false);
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
internal sealed record WebPairingStatus(string State, string? RequestId = null,
    string? Device = null, string? System = null, string? Browser = null, string? Ip = null, DateTimeOffset? RequestedAt = null,
    string? DeviceName = null, string? Model = null, string? Language = null, string? TimeZone = null,
    WebPairingStatus[]? Requests = null, string? WinnerId = null, string? Method = null, string? Username = null)
{
    internal WebPairingStatus[] Candidates => Requests ?? (State is "requested" or "withdrawn" ? [this] : []);
}
internal sealed record WebPairingAttempt(string Site, string Code, DateTimeOffset ExpiresAt, WebPairingStatus Request,
    string Outcome, DateTimeOffset UpdatedAt, string? DeviceId = null)
{
    internal string Result => Outcome is "Requested" or "Approved" && DateTimeOffset.UtcNow >= ExpiresAt ? "Interrupted" : Outcome;
    internal string Method => Request.Username is not null ? "Password" : Request.Method == "qr" ? "QR code" : "One-time code";
    internal string? PasswordResult => Request.Username is null ? null : Request.State == "failed" ? "Password did not match" : "Password matched";
    internal string DisplayCode => Code.Length != 10 ? "" : DateTimeOffset.UtcNow >= ExpiresAt || Outcome is "Paired" or "Declined" or "Cancelled"
        ? Code.Insert(5, " ") : "Hidden until expiry";
}

internal sealed record PairingHistoryEntry(WebPairingAttempt Attempt, string? Access)
{
    internal string Name => Attempt.Request.DeviceName ?? Attempt.Request.Browser ?? "Browser";
    internal DateTimeOffset Requested => (Attempt.Request.RequestedAt ?? Attempt.UpdatedAt).ToLocalTime();
    internal bool Accepted => Attempt.Outcome == "Paired" || Access is "Active" or "Revoked";
    internal string Result => Accepted ? "Approved" : Attempt.Result;
    internal bool CanRevoke => Access == "Active" && Attempt.DeviceId is not null;

    // A device id is issued for the winner only. Labels, IPs and pairing codes
    // can all be shared by more than one browser and must never identify a grant.
    internal static PairingHistoryEntry Resolve(WebPairingAttempt item, IReadOnlyDictionary<string, WebDevice>? devices)
    {
        if (item.DeviceId is not { } id || item.Outcome is not ("Paired" or "Approved")) return new(item, null);
        if (devices is null) return new(item, "Access unknown");
        if (devices.TryGetValue(id, out var device)) return new(item, device.IsRevoked ? "Revoked" : "Active");
        return new(item, item.Outcome == "Paired" ? "Access ended" : null);
    }

    internal bool Matches(string search, string result, string device, DateTimeOffset? from, DateTimeOffset? to, string method = "All methods")
    {
        if (result != "All results" && result != Result && result != Access ||
            device != "All devices" && device != Attempt.Request.Device ||
            method != "All methods" && method != Attempt.Method ||
            from is { } start && Requested.Date < start.Date || to is { } end && Requested.Date > end.Date) return false;
        if (string.IsNullOrWhiteSpace(search)) return true;
        var r = Attempt.Request;
        var fields = string.Join(' ', Name, r.Device, r.Model, r.System, r.Ip, r.Browser, r.Language, r.TimeZone, Attempt.Site,
            Result, Access, Attempt.Method, r.Username, Attempt.PasswordResult, Attempt.DisplayCode, Attempt.DisplayCode.Replace(" ", ""),
            $"{Requested:G} {Requested:yyyy-MM-dd} {Attempt.UpdatedAt.ToLocalTime():G} {Attempt.ExpiresAt.ToLocalTime():G}");
        return search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(word => fields.Contains(word, StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed record WebPairingCode(string Id, string Code, Uri Website, DateTimeOffset ExpiresAt, string Invitation)
{
    internal string QrPayload => Website.AbsoluteUri + "#ci-pair=" + Invitation;
    public override string ToString() => $"Pairing for {Website.Authority}, expires {ExpiresAt}";
}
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

    private bool? _configured;
    private static bool HasLocations(WebProfile? profile) => profile is { WorkspaceId: not null, SetupComplete: true } &&
        profile.Folders.Any(folder => folder.ConnectionId is not null);
    internal bool IsConfigured => _configured ??= HasLocations(Load());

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
        try { ClientStorage.AtomicWrite(_path, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser)); _configured = HasLocations(profile); }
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

    // A local, per-workspace record of requests this PC received. Never serialize
    // the pairing proof, encrypted library key, browser receipt or device token.
    private string HistoryDirectory()
    {
        var profile = ReadyProfile();
        var identity = SHA256.HashData(Encoding.UTF8.GetBytes(profile.ApiOrigin + "\n" + profile.WorkspaceId));
        return Path.Combine(Path.GetDirectoryName(_path)!, "pairing-history", Convert.ToHexString(identity));
    }

    private static string HistoryPath(string folder, WebPairingStatus request)
    {
        if (request.RequestId is not { } id || !ValidId(id) || request.RequestedAt is null || request.Requests is not null)
            throw new InvalidDataException("Invalid access history record.");
        return Path.Combine(folder, $"{request.RequestedAt.Value.UtcTicks:D19}-{id}.dpapi");
    }

    internal void RecordPairing(WebPairingCode pairing, WebPairingStatus request, string outcome) =>
        SaveAttempt(HistoryDirectory(), new(pairing.Website.Authority, pairing.Code, pairing.ExpiresAt, request,
            outcome, DateTimeOffset.UtcNow, outcome is "Paired" or "Approved" ? pairing.Id : null));

    private static void SaveAttempt(string folder, WebPairingAttempt attempt)
    {
        var path = HistoryPath(folder, attempt.Request);
        Directory.CreateDirectory(folder);
        var plain = JsonSerializer.SerializeToUtf8Bytes(attempt, Json);
        try
        {
            var bytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal void DeleteHistoryEntries(IEnumerable<WebPairingAttempt> reviewed)
    {
        var folder = HistoryDirectory();
        foreach (var item in reviewed) File.Delete(HistoryPath(folder, item.Request));
    }

    private sealed record SignInBatch(bool Available, WebPairingStatus[] Events);

    internal async Task<bool> ImportSignInsAsync(CancellationToken token)
    {
        var profile = ReadyProfile();
        var folder = HistoryDirectory();
        var site = new Uri(profile.WebOrigin).Authority;
        string? previous = null;
        while (true)
        {
            using var request = Authorized(profile, HttpMethod.Get, "/api/sign-in-history?workspaceId=" + profile.WorkspaceId);
            using var response = await http.SendAsync(request, token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
            response.EnsureSuccessStatusCode();
            var batch = await response.Content.ReadFromJsonAsync<SignInBatch>(cancellationToken: token);
            if (batch is not { Events.Length: <= 100 }) throw new InvalidDataException("Invalid sign-in history.");
            if (!batch.Available) return false;
            if (batch.Events.Length == 0) return true;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            await Task.Run(() =>
            {
                foreach (var item in batch.Events)
                {
                    token.ThrowIfCancellationRequested();
                    if (item is not { State: "failed" or "signedin" or "blocked", Username.Length: >= 3 and <= 64 } ||
                        !item.Username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ||
                        !ValidBrowser(item) || !ids.Add(item.RequestId!) || item.RequestId == previous)
                        throw new InvalidDataException("Invalid sign-in event.");
                    var outcome = item.State switch { "signedin" => "Paired", "blocked" => "Blocked", _ => "Failed" };
                    SaveAttempt(folder, new(site, "", default, item, outcome, item.RequestedAt!.Value,
                        item.State == "signedin" ? item.RequestId : null));
                }
            }, token);
            // Confirmation only follows a successful local write. Replaying the same event
            // after a lost response overwrites that event, never a different request.
            using var ack = Authorized(profile, HttpMethod.Post, "/api/sign-in-history/received");
            ack.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, ids });
            using var received = await http.SendAsync(ack, token);
            received.EnsureSuccessStatusCode();
            if (batch.Events.Length < 100) return true;
            previous = batch.Events[0].RequestId;
        }
    }

    internal IEnumerable<WebPairingAttempt> PairingHistory()
    {
        var folder = HistoryDirectory();
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.dpapi").OrderDescending(StringComparer.Ordinal))
        {
            WebPairingAttempt? item;
            try
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                try { item = JsonSerializer.Deserialize<WebPairingAttempt>(plain, Json); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception error) when (error is CryptographicException or JsonException or FileNotFoundException) { continue; }
            if (item is { Code.Length: 10 or 0, Request.RequestId: not null, Request.RequestedAt: not null } &&
                ValidId(item.Request.RequestId) && item.Request.Requests is null &&
                string.Equals(path, HistoryPath(folder, item.Request), StringComparison.OrdinalIgnoreCase)) yield return item;
        }
    }

    internal async Task<WebPairingCode> CreatePairingCodeAsync(CancellationToken token)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        string code;
        do { code = RandomNumberGenerator.GetString(alphabet, 10); }
        while (!code.Any(char.IsDigit) || !code.Any(char.IsLetter));
        var profile = ReadyProfile();
        var salt = Encoding.UTF8.GetBytes("CloudInlet pairing code v1\n" + profile.WebOrigin);
        var key = await Task.Run(() => Rfc2898DeriveBytes.Pbkdf2(code, salt, 600_000, HashAlgorithmName.SHA256, 32), token);
        var vaultKey = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new { key = Base64Url(vaultKey) }, Json);
        try
        {
            using var request = Authorized(profile, HttpMethod.Post, "/api/pairings");
            var proof = Base64Url(Derive("CloudInlet pair v1\n"u8, key));
            request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, proof, box = Seal(key, plain), desktopApproval = true });
            var issued = await SendForIdentityAsync(request, token);
            return new(issued.Id, code, new Uri(profile.WebOrigin), issued.ExpiresAt ??
                throw new InvalidDataException("The web service did not return a pairing expiry."), Base64Url(key));
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(vaultKey); }
    }

    internal async Task CancelPairingAsync(WebPairingCode pairing, CancellationToken token)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Delete, "/api/pairings/" + pairing.Id + "?workspaceId=" + profile.WorkspaceId);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
    }

    internal async Task<WebPairingStatus> ClosePairingAsync(WebPairingCode pairing, CancellationToken token)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Post, "/api/pairings/" + pairing.Id + "/close");
        request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId });
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            await CancelPairingAsync(pairing, token);
            return new("inactive");
        }
        response.EnsureSuccessStatusCode();
        return await ReadPairingStatus(response, token);
    }

    internal async Task<WebPairingStatus> PairingStatusAsync(WebPairingCode pairing, CancellationToken token)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Get, "/api/pairings/" + pairing.Id + "/status?workspaceId=" + profile.WorkspaceId);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await ReadPairingStatus(response, token);
    }

    private static bool ValidBrowser(WebPairingStatus? item) =>
        item is { RequestId: { } id, RequestedAt: not null, Requests: null, WinnerId: null } &&
            ValidId(id) && new[] { item.Device, item.System, item.Browser, item.Ip }.All(
                s => !string.IsNullOrWhiteSpace(s) && s.Length <= 64) &&
            new[] { item.Device, item.System, item.Browser, item.Ip, item.DeviceName, item.Model, item.Language, item.TimeZone }.All(
                s => s is null || s.Length <= 80 && !s.Any(c => char.IsControl(c) ||
                    char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format));

    private static async Task<WebPairingStatus> ReadPairingStatus(HttpResponseMessage response, CancellationToken token)
    {
        var status = await response.Content.ReadFromJsonAsync<WebPairingStatus>(cancellationToken: token);
        static bool ValidRequest(WebPairingStatus? item) =>
            item is { State: "requested" or "withdrawn", Method: null or "code" or "qr", Username: null } && ValidBrowser(item);
        if (status is not { State: "requested" or "withdrawn" or "waiting" or "paired" or "declined" or "approved" or "inactive" })
            throw new InvalidDataException("Unrecognized pairing status. Check your CloudInlet Web version.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (status.Candidates.Any(item => !ValidRequest(item) || !ids.Add(item.RequestId!)) ||
            status.WinnerId is { } winner && (!ValidId(winner) || ids.Count > 0 && !ids.Contains(winner)) ||
            status.State == "requested" && (status.WinnerId is not null || !status.Candidates.Any(item => item.State == "requested")))
            throw new InvalidDataException("Invalid browser request. Start pairing again.");
        return status;
    }

    internal async Task DecidePairingAsync(WebPairingCode pairing, string requestId, bool approve, CancellationToken token)
    {
        if (!ValidId(requestId) || pairing.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("This pairing request is no longer valid.");
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Post, "/api/pairings/" + pairing.Id + "/decision");
        request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, requestId, approve });
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
    }

    internal Uri BrowserUri(string? connectionId, WebDestination? destination = null)
    {
        var profile = ReadyProfile();
        if (!profile.SetupComplete || !profile.Folders.Any(folder => folder.ConnectionId is not null))
            throw new InvalidOperationException("Connect a storage location on the CloudInlet Web page first.");
        if (connectionId is not null && (!ValidId(connectionId) || !profile.Folders.Any(folder => folder.ConnectionId == connectionId)))
            throw new ArgumentException("Choose a published location in this workspace.", nameof(connectionId));
        var target = new UriBuilder(profile.WebOrigin)
        {
            Query = "workspace=" + profile.WorkspaceId + (connectionId is null ? "" : "&location=" + connectionId)
        };
        var fragment = new List<string>();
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
        return access is { Mode: "pairing" or "password" or "both" } ? access : throw new InvalidDataException("Invalid workspace access mode.");
    }

    internal async Task SetAccessModeAsync(string? username, string? password, CancellationToken token, bool? enablePairing = null)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, password is null ? HttpMethod.Put : HttpMethod.Post,
            password is null ? "/api/access-mode" : "/api/account");
        if (password is null)
            request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, mode = username is null ? "pairing" : enablePairing == true ? "both" : "password" });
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
                    loginProof = Base64Url(keys[..32]), box = Seal(keys.AsSpan(32), plain), pairing = enablePairing == true }); }
                finally { CryptographicOperations.ZeroMemory(keys); }
            }
            finally { CryptographicOperations.ZeroMemory(input); CryptographicOperations.ZeroMemory(vaultKey); CryptographicOperations.ZeroMemory(plain); }
        }
        using var response = await http.SendAsync(request, token);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) throw new InvalidOperationException("This username is already registered.");
        if (password is not null && response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            throw new InvalidOperationException("Password sign-in is unavailable. Check the web service and its CLOUDINLET_CONNECTOR_KEY setting.");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Access mode update returned HTTP {(int)response.StatusCode}.");
        if (!profile.SetupComplete)
        {
            await _gate.WaitAsync(token);
            try { Save(ReadyProfile() with { SetupComplete = true }); }
            finally { _gate.Release(); }
        }
    }

    internal const int MinimumPasswordLength = 8;
    internal static void ValidateNewPassword(string password)
    {
        if (password.Length is < MinimumPasswordLength or > 1024)
            throw new ArgumentException($"Use a password of {MinimumPasswordLength}–1,024 characters.");
    }

    internal static string ValidatePasswordLogin(string? username, string password)
    {
        username = username?.Trim().ToLowerInvariant();
        if (username is null || username.Length is < 3 or > 64 || !char.IsAsciiLetterOrDigit(username[0]) ||
            !username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            throw new ArgumentException("Use 3–64 letters, numbers, periods, underscores or hyphens for the username.");
        ValidateNewPassword(password);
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
            box = await StoreBoxAsync(profile, box, token);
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

    internal async Task<(Uri Receiver,string Secret)> NotificationSetupAsync(WebFolder folder, CancellationToken ct)
    {
        var profile=ReadyProfile();
        using var request=Authorized(profile,HttpMethod.Post,"/api/changes/"+folder.ConnectionId+"/setup?workspaceId="+profile.WorkspaceId);
        using var response=await http.SendAsync(request,ct);response.EnsureSuccessStatusCode();
        using var json=JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        var secret=json.RootElement.GetProperty("secret").GetString() ?? throw new InvalidDataException("Missing signing secret.");
        return (new Uri(profile.ApiOrigin+"/api/changes/"+folder.ConnectionId+"/notify"),secret);
    }
    internal async Task EnableNotificationsAsync(WebFolder folder,CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var profile=ReadyProfile();
            var i=profile.Folders.FindIndex(f=>f.ConnectionId==folder.ConnectionId && f.Protocol==folder.Protocol);
            if(i<0) throw new IOException("This location changed. Reopen Web setup.");
            profile.Folders[i]=profile.Folders[i] with {Notifications=true};
            Save(profile);
        }
        finally { _gate.Release(); }
    }

    internal CloudInlet.Core.ICloudChangeFeed ChangeFeed(TransferLocation location) => new WorkspaceFeed(this,location);
    private sealed record FeedPage(string Cursor, string[] Keys, bool Reset,bool Active);
    private sealed class WorkspaceFeed(WebWorkspace workspace, TransferLocation location) : CloudInlet.Core.ICloudChangeFeed
    {
        public async Task<CloudInlet.Core.CloudChangeBatch?> ReadChangesAsync(string bucket,string prefix,string? cursor,bool waitForChanges,CancellationToken ct)
        {
            if (!workspace.IsConfigured || workspace.Load() is not {} profile) return null;
            var folder=profile.Folders.Where(f=>f.Live && f.Protocol!="gateway-v1" && f.Location.Provider==location.Provider && f.Location.ContainerId==bucket &&
                f.Location.AccountId==location.AccountId && (f.Until is null || f.Until>DateTimeOffset.UtcNow) &&
                (f.Location.Path.Trim('/')=="" || prefix.StartsWith(f.Location.Path.Trim('/')+"/",StringComparison.Ordinal)))
                .OrderByDescending(f=>f.Location.Path.Length).FirstOrDefault();
            if(folder?.ConnectionId is not {} connection) return null;
            var scope=profile.ApiOrigin+"/"+connection+"#";
            var after=cursor?.StartsWith(scope,StringComparison.Ordinal)==true ? "&after="+Uri.EscapeDataString(cursor[scope.Length..]) : "";
            using var req=Authorized(profile,HttpMethod.Get,"/api/changes/"+connection+"?workspaceId="+profile.WorkspaceId+after+(waitForChanges ? "" : "&wait=0"));
            using var response=await GatewayHttp.SendAsync(req,ct);response.EnsureSuccessStatusCode();
            var page=await response.Content.ReadFromJsonAsync<FeedPage>(cancellationToken:ct) ?? throw new InvalidDataException("The event subscription returned an empty response.");
            return new(scope+page.Cursor,page.Keys.Where(k=>k.StartsWith(prefix,StringComparison.Ordinal)).ToArray(), page.Reset,folder.Notifications && page.Active);
        }
    }
    internal async Task DisconnectAsync(WebFolder folder, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var profile = ReadyProfile();
            if (folder.ConnectionId is null || !profile.Folders.Any(f => f.ConnectionId == folder.ConnectionId)) return;
            using var request = Authorized(profile, HttpMethod.Delete, "/api/connections/" + folder.ConnectionId + "?workspaceId=" + profile.WorkspaceId);
            using var reply = await http.SendAsync(request, ct);
            if (reply.StatusCode != System.Net.HttpStatusCode.NotFound) reply.EnsureSuccessStatusCode();
            profile.Folders.RemoveAll(f => f.ConnectionId == folder.ConnectionId);
            Save(profile);
        }
        finally { _gate.Release(); }
    }

    internal async Task ConnectLiveAsync(TransferLocation location, CloudInlet.Connectors.WebLiveBinding binding, string version,
        bool writable, DateTimeOffset? until, CancellationToken ct, WebFolder? expected = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var profile = ReadyProfile();
            var index = profile.Folders.FindIndex(f => SameLocation(f.Location, location));
            if (expected is not null && (index < 0 || profile.Folders[index] != expected)) return;
            if (index < 0) { index = profile.Folders.Count; profile.Folders.Add(new(location, Base64Url(RandomNumberGenerator.GetBytes(24)), null)); Save(profile); }
            var previous = profile.Folders[index];
            var external = binding.Protocol == "gateway-v1";
            var origin = external ? Origin(binding.Gateway ?? "") : profile.ApiOrigin;
            if (previous.Live && (previous.Protocol != binding.Protocol || external &&
                (previous.Binding is null || Origin(JsonSerializer.Deserialize<CloudInlet.Connectors.WebLiveBinding>(previous.Binding, Json)?.Gateway ?? "") != origin)))
                throw new InvalidOperationException("Disconnect the existing location before changing its connector or gateway address.");
            var vault = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
            var plain = JsonSerializer.SerializeToUtf8Bytes(new {name = location.DisplayName, mode="gateway", gateway=origin, entries=Array.Empty<WebFile>()}, Json);
            string box;
            try { box = Seal(vault, plain); }
            finally { CryptographicOperations.ZeroMemory(vault); CryptographicOperations.ZeroMemory(plain); }
            // A legacy snapshot may already back links. Create a separate live connection on migration.
            var connection = previous.Live ? previous.ConnectionId : null;
            var requestId = previous.ConnectionId is not null && !previous.Live ? Base64Url(Derive("CloudInlet live migration v1\n"u8, Encoding.UTF8.GetBytes(previous.RequestId))[..24]) : previous.RequestId;
            using var request = Authorized(profile, external && connection is not null ? HttpMethod.Put : HttpMethod.Post,
                external ? "/api/connections" + (connection is null ? "" : "/" + connection) : "/api/live-connections");
            if (external)
            {
                request.Headers.Add("Idempotency-Key", requestId);
                request.Content = JsonContent.Create(new { workspaceId=profile.WorkspaceId, mode="gateway", box });
            }
            else request.Content = JsonContent.Create(new { workspaceId=profile.WorkspaceId, connectionId=connection, requestId, box, protocol=binding.Protocol, settings=binding.Settings });
            var id = await SendForIdAsync(request, ct);
            profile.Folders[index] = new(location, requestId, id, true, binding.Protocol, version, writable, until, JsonSerializer.Serialize(binding,Json), previous.Live && previous.Protocol==binding.Protocol && previous.Notifications);
            Save(profile);
        }
        finally { _gate.Release(); }
    }

    internal static bool SameLocation(TransferLocation a, TransferLocation b) =>
        a.Provider == b.Provider && a.AccountId == b.AccountId && a.ContainerId == b.ContainerId && a.FolderId == b.FolderId && a.Path == b.Path;

    internal static string Seal(ReadOnlySpan<byte> key, byte[] plain)
    {
        var envelope = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(envelope.AsSpan(0, 12), plain, envelope.AsSpan(12, plain.Length), envelope.AsSpan(12 + plain.Length), "CloudInlet vault v1"u8);
        return Base64Url(envelope);
    }

    private async Task<string> StoreBoxAsync(WebProfile profile, string box, CancellationToken token)
    {
        if (box.Length <= 220_000) return box;
        const int pageSize = 1_000_000;
        var record = Base64Url(RandomNumberGenerator.GetBytes(24));
        var pages = (box.Length - 1) / pageSize + 1;
        for (var i = 0; i < pages; i++)
        {
            var start = i * pageSize;
            using var request = Authorized(profile, HttpMethod.Put, $"/api/catalog/{record}/{i}?workspaceId={profile.WorkspaceId}");
            request.Content = JsonContent.Create(new { value = box.Substring(start, Math.Min(pageSize, box.Length - start)) });
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        return $"parts.{record}.{pages}";
    }

    private async Task<string> SendForIdAsync(HttpRequestMessage request, CancellationToken token) =>
        (await SendForIdentityAsync(request, token)).Id;

    private async Task<ApiId> SendForIdentityAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(token);
            string? message = null;
            try { using var result = JsonDocument.Parse(detail); if (result.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString(); }
            catch (JsonException) { }
            throw new HttpRequestException(message ?? $"The workspace API returned HTTP {(int)response.StatusCode}. Check the configured address and try again.");
        }
        var row = await response.Content.ReadFromJsonAsync<ApiId>(cancellationToken: token);
        return row is not null && ValidId(row.Id) ? row : throw new InvalidDataException("The workspace API returned an invalid identifier.");
    }
    private sealed record ApiId(string Id, DateTimeOffset? ExpiresAt = null);
}
