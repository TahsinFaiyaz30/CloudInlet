using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed record ShareOptions(int Days, bool Download, bool Edit, string[] Emails, string Password);
internal sealed record GatewayShare(string ConnectionId, string Origin, string Prefix, bool CanEdit, bool Hosted = false,
    bool PermanentAllowed = false, DateTimeOffset? AccessUntil = null)
{
    internal bool CanSharePermanently => PermanentAllowed && AccessUntil is null;
}
internal sealed record NativeTarget(string Path, bool Directory, string? Alias = null);
internal sealed record ShareResult(Uri Link, DateTimeOffset? Expires, string Id, string Locator);

internal sealed partial class WebWorkspace
{
    private static readonly HttpClient GatewayHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(46), MaxResponseContentBufferSize = 16 * 1024 * 1024 };
    private sealed record GatewayRegistration(string Id, string Box, bool PermanentAllowed = false, long? AccessUntil = null);
    private sealed record GatewayList(GatewayRegistration[] Connections);
    private sealed record GatewayBox(string Mode, string Gateway);
    private sealed record Lease(string Ticket);
    private sealed record Scope(string Storage, string Path, bool CanEdit);
    private sealed record GatewayFile(string Id, string Path, bool Directory, long Size, string? SourceVersion);
    private sealed record GatewayCaps(bool Edit);
    private sealed record GatewayFiles(GatewayFile[] Entries, GatewayCaps? Capabilities, string? NextCursor=null);
    private sealed record Health(bool EmailInvites);

    internal async Task<bool> EmailInvitesAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(ReadyProfile().ApiOrigin + "/api/health", ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Health>(cancellationToken: ct))?.EmailInvites == true;
    }

    private async Task<string> GatewayTicket(WebProfile profile, string connection, CancellationToken ct)
    {
        using var request = Authorized(profile, HttpMethod.Post, "/api/tickets");
        request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, connectionId = connection });
        using var reply = await http.SendAsync(request, ct);
        reply.EnsureSuccessStatusCode();
        var lease = await reply.Content.ReadFromJsonAsync<Lease>(cancellationToken: ct);
        if (lease?.Ticket is not { Length: 43 } ticket || !ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("Invalid connector session.");
        return ticket;
    }

    private static async Task<T> GatewayRead<T>(string origin, string path, string ticket, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket);
        using var response = await GatewayHttp.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw new IOException("Invalid gateway response.");
    }

    private static byte[] Unseal(byte[] key, string box)
    {
        var buffer = Convert.FromBase64String(box.Replace('-', '+').Replace('_', '/').PadRight((box.Length + 3) / 4 * 4, '='));
        if (buffer.Length < 28) throw new InvalidDataException("Invalid encrypted connector.");
        var plain = new byte[buffer.Length - 28];
        using var cipher = new AesGcm(key, 16);
        cipher.Decrypt(buffer.AsSpan(0, 12), buffer.AsSpan(12, plain.Length), buffer.AsSpan(12 + plain.Length), plain, "CloudInlet vault v1"u8);
        return plain;
    }

    internal async Task<GatewayShare?> FindShareGatewayAsync(string storage, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var profile = ReadyProfile();
        using var request = Authorized(profile, HttpMethod.Get, "/api/gateway-connections?workspaceId=" + profile.WorkspaceId);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var list = await response.Content.ReadFromJsonAsync<GatewayList>(cancellationToken: ct);
        var vault = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
        try
        {
            GatewayShare? closest = null;
            foreach (var registration in list?.Connections ?? [])
            {
                ct.ThrowIfCancellationRequested();
                var decrypted = Unseal(vault, registration.Box);
                string origin;
                try { origin = Origin(JsonSerializer.Deserialize<GatewayBox>(decrypted, Json)?.Gateway ?? ""); }
                finally { CryptographicOperations.ZeroMemory(decrypted); }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(6));
                try
                {
                    var lease = await GatewayTicket(profile, registration.Id, limit.Token);
                    var scope = await GatewayRead<Scope>(origin, "/v1/location", lease, limit.Token);
                    if (scope.Storage == storage && paths.All(p => scope.Path == "" || p == scope.Path || p.StartsWith(scope.Path + "/", StringComparison.Ordinal)) &&
                        (closest is null || closest.Prefix.Length < scope.Path.Length))
                    {
                        var saved = profile.Folders.FirstOrDefault(f => f.ConnectionId == registration.Id && f.Live);
                        var until = saved?.Until;
                        if (registration.AccessUntil is { } ms && (until is null || ms < until.Value.ToUnixTimeMilliseconds()))
                            until = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                        closest = new(registration.Id, origin, scope.Path, scope.CanEdit, saved is not null && saved.Protocol != "gateway-v1",
                            registration.PermanentAllowed, until);
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or OperationCanceledException) { }
            }
            return closest;
        }
        finally { CryptographicOperations.ZeroMemory(vault); }
    }

    internal async Task<(string[] Selection, bool CanEdit)> ReviewGatewayAsync(GatewayShare route, string prefix,
        IReadOnlyList<string> selected, IReadOnlyList<TransferEntry> reviewed, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var profile = ReadyProfile();
        string Relative(string path) => string.Join("/", new[] { prefix.Trim('/'), path }.Where(p => p.Length != 0))[route.Prefix.Length..].Trim('/');
        var roots = selected.Select(Relative).ToHashSet(StringComparer.Ordinal);
        if (route.Hosted && !roots.Contains(""))
        {
            var resolvedIds = new List<string>();
            var entries = reviewed.Where(e => roots.Contains(Relative(e.RelativePath))).ToDictionary(e => Relative(e.RelativePath), StringComparer.Ordinal);
            if (!roots.SetEquals(entries.Keys)) throw new IOException("Some selected items could not be verified.");
            foreach (var batch in entries.Chunk(128))
            {
                var token = await GatewayTicket(profile, route.ConnectionId, budget.Token);
                using var req = new HttpRequestMessage(HttpMethod.Post, route.Origin + "/v1/resolve");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = JsonContent.Create(new { items = batch.Select(pair => new { path=pair.Key, directory=pair.Value.IsFolder }) });
                using var reply = await GatewayHttp.SendAsync(req, budget.Token);
                reply.EnsureSuccessStatusCode();
                var page = await reply.Content.ReadFromJsonAsync<GatewayFiles>(cancellationToken: budget.Token) ?? throw new IOException("Invalid storage response.");
                var found = page.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
                foreach (var (path, source) in batch)
                {
                    if (!found.TryGetValue(path, out var item) || source.IsFolder != item.Directory || !source.IsFolder && (source.Size != item.Size || source.Version != item.SourceVersion))
                        throw new IOException("A selected cloud version changed. Review its current contents before sharing.");
                    resolvedIds.Add(item.Id);
                }
            }
            return (resolvedIds.ToArray(), route.CanEdit);
        }
        var byPath = new Dictionary<string, GatewayFile>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        bool canEdit;
        do
        {
            var ticket = await GatewayTicket(profile, route.ConnectionId, budget.Token);
            var address = route.Origin + "/v1/files?wait=async&paged=1" + (cursor is null ? "" : "&cursor="+Uri.EscapeDataString(cursor));
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket);
            using var response = await GatewayHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.Accepted) { await Task.Delay(2000, budget.Token); continue; }
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<GatewayFiles>(cancellationToken:budget.Token) ?? throw new IOException("Invalid gateway response.");
            foreach (var item in page.Entries)
            {
                if (byPath.TryGetValue(item.Path,out var old) && old != item)
                    throw new IOException("The storage listing changed during review. Refresh the location.");
                byPath[item.Path] = item;
            }
            canEdit = page.Capabilities?.Edit == true;
            cursor = page.NextCursor;
            if (cursor is null) break;
            if (!seen.Add(cursor)) throw new IOException("The connector repeated its continuation.");
        } while (true);
        foreach (var entry in reviewed)
            if (!byPath.TryGetValue(Relative(entry.RelativePath), out var listed) || listed.Directory != entry.IsFolder ||
                !entry.IsFolder && (listed.Size != entry.Size || listed.SourceVersion != entry.Version))
                throw new IOException("The gateway has not confirmed every selected cloud version. Refresh its connector and try again.");
        var ids = byPath.Values.Where(x => roots.Contains(x.Path) || roots.Contains("") && !x.Path.Contains('/')).Select(x => x.Id).ToArray();
        if (ids.Length == 0) throw new IOException("Select at least one gateway item.");
        return (ids, canEdit);
    }

    internal static byte[] SharingKey(string password, byte[] linkKey)
    {
        if (password.Length == 0) return linkKey.ToArray();
        ValidateNewPassword(password);
        var input = Encoding.UTF8.GetBytes(password);
        byte[] salt = [.. "CloudInlet share password v1\n"u8, .. linkKey];
        try { return Rfc2898DeriveBytes.Pbkdf2(input, salt, 600_000, HashAlgorithmName.SHA256, 32); }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    internal async Task<Uri> ShortenShareAsync(ShareResult result, CancellationToken ct)
    {
        var profile = ReadyProfile();
        if (result.Link.GetLeftPart(UriPartial.Authority) != profile.WebOrigin)
            throw new IOException("Reopen this link from its original workspace.");
        using var request = Authorized(profile, HttpMethod.Post, "/api/shares/" + result.Id + "/short");
        request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, locator = result.Locator });
        if (await SendForIdAsync(request, ct) != result.Id) throw new IOException("Could not shorten this link.");
        var fragment = result.Link.Fragment;
        return new Uri(profile.WebOrigin + (fragment.StartsWith("#locked=", StringComparison.Ordinal) ? "/#p=" : "/#s=")
            + fragment[(fragment.LastIndexOf('.') + 1)..]);
    }

    internal async Task<ShareResult> CreateShareAsync(string name, ShareOptions options, IReadOnlyList<WebFile> entries,
        GatewayShare? gateway, string[] selection, DateTimeOffset? expiry, IReadOnlyList<NativeTarget> targets, string libraryName,
        string? preferred, IReadOnlyList<NativeTarget>? preferredTargets, CancellationToken ct)
    {
        if (expiry is null && (options.Days != 0 || gateway?.CanSharePermanently != true))
            throw new IOException("Permanent links require storage access until disconnected.");
        if (gateway?.AccessUntil is { } until && (expiry is null || expiry > until)) expiry = until;
        if (expiry <= DateTimeOffset.UtcNow) throw new IOException("Storage access has ended. Reconnect this location first.");
        var profile = ReadyProfile();
        var secret = RandomNumberGenerator.GetBytes(32);
        var key = await Task.Run(() => SharingKey(options.Password, secret), ct);
        var vault = Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new { name, mode = gateway is null ? "direct" : "gateway", gateway = gateway?.Origin, entries, expiresAt = expiry }, Json);
        var owner = JsonSerializer.SerializeToUtf8Bytes(new { name, key = Base64Url(secret), locked = options.Password.Length > 0, targets, native = gateway is null,
            contentKey = gateway is null && options.Password.Length > 0 ? Base64Url(key) : null, libraryName, preferred, preferredTargets }, Json);
        try
        {
            using var request = Authorized(profile, HttpMethod.Post, "/api/shares");
            var permissions = new List<string> { "view" };
            if (options.Download) permissions.Add("download");
            if (options.Edit) permissions.Add("edit");
            request.Content = JsonContent.Create(new { workspaceId = profile.WorkspaceId, connectionId = gateway?.ConnectionId,
                proof = Base64Url(Derive("CloudInlet share v1\n"u8, key)), box = await StoreBoxAsync(profile, Seal(key, plain), ct), ownerBox = await StoreBoxAsync(profile, Seal(vault, owner), ct),
                selection, permissions, emails = options.Emails, expiresAt = expiry });
            var id = await SendForIdAsync(request, ct);
            return new(new Uri(profile.WebOrigin + (options.Password.Length == 0 ? "/#share=" : "/#locked=") + id + "." + Base64Url(secret)),
                expiry, id, Base64Url(Derive("CloudInlet short v1\n"u8, secret)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(secret); CryptographicOperations.ZeroMemory(vault);
            CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(owner);
        }
    }
}
