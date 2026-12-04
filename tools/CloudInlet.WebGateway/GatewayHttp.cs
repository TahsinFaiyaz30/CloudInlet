using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.WebGateway;

internal sealed record GatewayTicket(string WorkspaceId, string ConnectionId, string Scope, string[] Selection,
    string[] Permissions, DateTimeOffset ExpiresAt);

internal enum GatewayRoute { Location, Files, Content, Versions, Trash, Restore, Edit, Organize }

internal sealed class GatewayHttp(GatewaySettings settings, GatewayInventory inventory, HttpClient api, ICloudStore? store,
    ConnectorCapabilities capabilities = ConnectorCapabilities.None, CancellationToken stopping = default)
{
    private readonly SemaphoreSlim _requests = new(settings.MaxConcurrentRequests);
    private readonly GatewayRecovery _recovery = new(settings, inventory, store);
    private readonly bool _editsEnabled = settings.AllowEdit &&
        capabilities.HasFlag(ConnectorCapabilities.Write | ConnectorCapabilities.WebConditionalEdit);
    private readonly GatewayOrganize _organizer = new(settings, inventory);
    private readonly bool _organizeEnabled = settings.AllowFileManagement &&
        capabilities.HasFlag(ConnectorCapabilities.Write | ConnectorCapabilities.WebOrganize);

    private async Task<GatewayTicket?> Inspect(HttpContext http, AuthenticationHeaderValue authorization, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/tickets/inspect");
        request.Headers.Authorization = authorization;
        using var inspected = await api.SendAsync(request, ct);
        if (!inspected.IsSuccessStatusCode)
        {
            http.Response.StatusCode = (int)inspected.StatusCode is 401 or 403 or 404 ? 403 : 503;
            return null;
        }
        var ticket = await inspected.Content.ReadFromJsonAsync<GatewayTicket>(ct);
        if (ticket is null || ticket.WorkspaceId != settings.WorkspaceId || ticket.ConnectionId != settings.ConnectionId ||
            ticket.Scope is not ("owner" or "share") || ticket.Selection is null || ticket.Permissions is null ||
            !ticket.Permissions.Contains("view", StringComparer.Ordinal) ||
            ticket.Scope == "share" && (ticket.Selection.Length is 0 or > 50000) ||
            ticket.ExpiresAt <= DateTimeOffset.UtcNow || ticket.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
        {
            http.Response.StatusCode = 403;
            return null;
        }
        return ticket;
    }

    public async Task Handle(HttpContext http, GatewayRoute route, string? id = null)
    {
        var ct = http.RequestAborted;
        if (!await _requests.WaitAsync(0, ct))
        {
            http.Response.StatusCode = 429;
            http.Response.Headers.RetryAfter = "2";
            return;
        }
        try
        {
            if (!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var authorization) ||
                !authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                authorization.Parameter is not { Length: >= 16 and <= 512 } secret ||
                secret.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            {
                http.Response.StatusCode = 401;
                return;
            }
            var ticket = await Inspect(http, authorization, ct);
            if (ticket is null) return;
            using var valid = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var remaining = ticket.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { http.Response.StatusCode = 403; return; }
            valid.CancelAfter(remaining);
            if (route is GatewayRoute.Location or GatewayRoute.Versions or GatewayRoute.Trash or GatewayRoute.Restore or GatewayRoute.Organize && ticket.Scope != "owner")
            { http.Response.StatusCode = 403; return; }
            if (id is not null && (id.Length != 64 || !id.All(char.IsAsciiHexDigit)))
            { http.Response.StatusCode = 404; return; }
            if (route == GatewayRoute.Location)
            {
                var location = await inventory.WebLocationAsync(valid.Token);
                await http.Response.WriteAsJsonAsync(new { storage = location.Storage, path = location.Path, canEdit = _editsEnabled }, valid.Token);
                return;
            }
            if (route == GatewayRoute.Edit)
            {
                if (!_editsEnabled || !GatewayEdit.Permitted(ticket)) { http.Response.StatusCode = 403; return; }
                await GatewayEdit.Replace(http, inventory, id!, ticket,
                    token => Inspect(http, authorization, token), valid.Token);
                return;
            }
            if (route == GatewayRoute.Organize)
            {
                if (!_organizeEnabled) { http.Response.StatusCode = 403; return; }
                await _organizer.Run(http, token => Inspect(http, authorization, token), valid.Token);
                return;
            }
            if (route == GatewayRoute.Restore)
            {
                // The published ICloudStore restore has no expected destination version. Even an
                // opted-in owner must never cause a concurrent writer's latest version to be hidden.
                http.Response.StatusCode = settings.AllowRestore ? 409 : 403;
                return;
            }
            if (route is GatewayRoute.Trash or GatewayRoute.Versions && remaining > TimeSpan.FromSeconds(40))
                valid.CancelAfter(TimeSpan.FromSeconds(40));
            if (route == GatewayRoute.Trash)
            {
                var scope = await inventory.ResolveScope(valid.Token);
                if (!_recovery.Capabilities(scope.FixedPrefix).Trash) { http.Response.StatusCode = 404; return; }
                var trash = await _recovery.TrashAsync(scope.Location, valid.Token);
                await http.Response.WriteAsJsonAsync(new { items = trash }, valid.Token);
                return;
            }
            var exactFileRead = route == GatewayRoute.Content && id is not null &&
                (ticket.Scope == "owner" || ticket.Selection.Contains(id, StringComparer.Ordinal));
            var polling = route == GatewayRoute.Files && ticket.Scope == "owner" && http.Request.Query["wait"] == "async";
            var listing = polling ? inventory.OwnerListing(stopping) : inventory.ReadAsync(exactFileRead, valid.Token);
            if (polling && !listing.IsCompleted && await Task.WhenAny(listing, Task.Delay(TimeSpan.FromSeconds(2), valid.Token)) != listing)
            {
                valid.Token.ThrowIfCancellationRequested();
                http.Response.StatusCode = 202;
                http.Response.Headers.RetryAfter = "2";
                return;
            }
            var (endpoint, items, fixedPrefix) = await listing.WaitAsync(valid.Token);
            if (route == GatewayRoute.Files && await Inspect(http, authorization, valid.Token) is null) return;
            var visible = GatewayInventory.Visible(items, ticket, fixedPrefix);
            if (route == GatewayRoute.Files)
            {
                var entries = visible.Select(v => v.Web);
                var edit = _editsEnabled && GatewayEdit.Permitted(ticket) && endpoint is IConditionalWebEditEndpoint;
                if (ticket.Scope == "owner")
                {
                    var organizer = _organizeEnabled ? endpoint as IWebOrganizeEndpoint : null;
                    await http.Response.WriteAsJsonAsync(new { name = settings.Location.DisplayName, entries = visible.Select(v => new { v.Web.Id, v.Web.Path, v.Web.Size, v.Web.Version, v.Web.Directory, v.Web.Modified, v.Web.Mime, sourceVersion = v.Source?.Version }),
                        capabilities = _recovery.Capabilities(fixedPrefix) with {
                            Edit = edit, Copy = organizer?.CanWebCopy == true, Move = organizer?.CanWebMove == true } }, valid.Token);
                }
                else if (edit)
                    await http.Response.WriteAsJsonAsync(new { name = "Shared files", entries, capabilities = new { edit } }, valid.Token);
                else
                    await http.Response.WriteAsJsonAsync(new { name = "Shared files", entries }, valid.Token);
                return;
            }
            var matched = visible.FirstOrDefault(item => item.Web.Id == id && !item.Web.Directory);
            if (matched?.Source is null) { http.Response.StatusCode = 404; return; }
            if (route == GatewayRoute.Versions)
            {
                if (!_recovery.Capabilities(fixedPrefix).Versions) { http.Response.StatusCode = 404; return; }
                var versions = await _recovery.VersionsAsync(matched.Source.RelativePath, valid.Token);
                await http.Response.WriteAsJsonAsync(new { items = versions }, valid.Token);
                return;
            }
            await SendFile(http, endpoint.OpenSource(matched.Source), matched.Web, valid.Token);
        }
        catch (OperationCanceledException) { Fail(http, 503); }
        catch (TransferSourceChangedException) { Fail(http, route == GatewayRoute.Edit ? 412 : 409); }
        catch (BadHttpRequestException bad) { Fail(http, bad.StatusCode); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException or JsonException or
            NotSupportedException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { Fail(http, 503); }
        finally { _requests.Release(); }
    }

    internal static void Fail(HttpContext http, int status)
    {
        if (http.Response.HasStarted) http.Abort();
        else
        {
            http.Response.ContentLength = null;
            http.Response.Headers.Remove("Content-Range");
            http.Response.StatusCode = status;
        }
    }

    private static async Task SendFile(HttpContext http, ITransferSourceFile source, WebEntry file, CancellationToken ct)
    {
        if (!source.HasContentBoundVersion) { http.Response.StatusCode = 409; return; }
        await source.ValidateAsync(ct);
        var etag = "\"" + file.Version + "\"";
        long offset = 0, length = file.Size;
        http.Response.Headers.AcceptRanges = "bytes";
        http.Response.Headers.ETag = etag;
        http.Response.Headers["X-CloudInlet-Version"] = file.Version;
        if (http.Request.Headers.TryGetValue("If-Match", out var ifMatch) && ifMatch.ToString() != etag && ifMatch.ToString() != "*")
        { http.Response.StatusCode = 412; return; }
        if (http.Request.Headers.TryGetValue("Range", out var rangeHeader) &&
            (!http.Request.Headers.TryGetValue("If-Range", out var ifRange) || ifRange.ToString() == etag))
        {
            if (!TryRange(rangeHeader.ToString(), file.Size, out offset, out length))
            {
                http.Response.StatusCode = 416;
                http.Response.Headers.ContentRange = $"bytes */{file.Size}";
                return;
            }
            http.Response.StatusCode = 206;
            http.Response.Headers.ContentRange = $"bytes {offset}-{offset + length - 1}/{file.Size}";
        }
        // Raw upstream content, including active HTML, always downloads on this origin. The viewer owns preview.
        http.Response.ContentType = "application/octet-stream";
        http.Response.Headers.ContentDisposition = "attachment";
        http.Response.ContentLength = length;
        if (HttpMethods.IsHead(http.Request.Method) || length == 0) return;
        await using var input = await source.OpenReadAsync(offset, length, ct);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            // Keep the final block until post-read validation succeeds. A changed or truncated stream never
            // completes its advertised Content-Length and cannot be adopted by a resumable downloader.
            while (length > 0)
            {
                var count = (int)Math.Min(buffer.Length, length);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
                length -= count;
                if (length == 0) await source.ValidateAsync(ct);
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static bool TryRange(string header, long size, out long offset, out long length)
    {
        offset = length = 0;
        if (size == 0 || !RangeHeaderValue.TryParse(header, out var ranges) ||
            !ranges.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || ranges.Ranges.Count != 1) return false;
        var range = ranges.Ranges.First();
        if (!range.From.HasValue)
        {
            length = Math.Min(range.To ?? 0, size);
            offset = size - length;
            return length > 0;
        }
        offset = range.From.Value;
        if (offset >= size) return false;
        var end = Math.Min(range.To ?? size - 1, size - 1);
        length = end - offset + 1;
        return length > 0;
    }
}
