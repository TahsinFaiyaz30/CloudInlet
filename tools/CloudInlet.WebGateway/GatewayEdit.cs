using System.Buffers;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;

namespace CloudInlet.WebGateway;

internal static class GatewayEdit
{
    internal const int MaxBytes = 1024 * 1024;
    internal static bool Permitted(GatewayTicket ticket) =>
        ticket.Scope == "owner" || ticket.Permissions.Contains("edit", StringComparer.Ordinal);

    internal static async Task Replace(HttpContext http, GatewayInventory inventory, string id, GatewayTicket initial,
        Func<CancellationToken, Task<GatewayTicket?>> inspect, CancellationToken ct)
    {
        if (!http.Request.Headers.TryGetValue("If-Match", out var tag)) { http.Response.StatusCode = 428; return; }
        if (tag.Count != 1 || tag[0] != "\"" + id + "\"") { http.Response.StatusCode = 412; return; }
        if (http.Request.Headers.ContainsKey("Content-Encoding") || http.Request.Headers.ContainsKey("Content-Range"))
        { http.Response.StatusCode = 415; return; }
        if (http.Request.ContentLength is > MaxBytes) { http.Response.StatusCode = 413; return; }
        // Reading one extra byte detects oversize chunked input, including hosts that proxy Kestrel.
        var capacity = (int)(http.Request.ContentLength ?? MaxBytes) + 1;
        var bytes = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            var count = 0;
            while (count < capacity)
            {
                var read = await http.Request.Body.ReadAsync(bytes.AsMemory(count, capacity - count), ct);
                if (read == 0) break;
                count += read;
            }
            if (count > MaxBytes) { http.Response.StatusCode = 413; return; }
            if (http.Request.ContentLength is { } expected && expected != count) { http.Response.StatusCode = 400; return; }
            var (endpoint, items, fixedPrefix) = await inventory.ReadAsync(false, ct);
            if (endpoint is not IConditionalWebEditEndpoint editor) { http.Response.StatusCode = 403; return; }
            // Input may arrive slowly and share membership may have changed while discovering the item.
            var grant = await inspect(ct);
            if (grant is null) return;
            if (grant.Scope != initial.Scope || !Permitted(grant)) { http.Response.StatusCode = 403; return; }
            var selected = grant.Selection.ToHashSet(StringComparer.Ordinal);
            var current = items.SingleOrDefault(item => item.Web.Id == id && !item.Web.Directory);
            if (current?.Source is null)
            { http.Response.StatusCode = grant.Scope == "owner" || selected.Contains(id) ? 412 : 404; return; }
            WebEditFolder? boundary = null;
            if (grant.Scope == "share" && !selected.Contains(id))
            {
                var folder = items.Where(item => item.Web.Directory && selected.Contains(item.Web.Id) &&
                        current.Web.Path.StartsWith(item.Web.Path + "/", StringComparison.Ordinal))
                    .OrderByDescending(item => item.Web.Path.Length).FirstOrDefault();
                if (folder is null) { http.Response.StatusCode = 404; return; }
                if (folder.Source is null && !fixedPrefix) { http.Response.StatusCode = 403; return; }
                boundary = new(folder.Web.Path, folder.Source?.Id);
            }
            var remaining = grant.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { http.Response.StatusCode = 403; return; }
            using var valid = CancellationTokenSource.CreateLinkedTokenSource(ct);
            valid.CancelAfter(remaining);
            var committed = await editor.ReplaceIfCurrentAsync(current.Source, boundary, bytes.AsMemory(0, count), valid.Token);
            inventory.Invalidate();
            if (committed.IsFolder || committed.RelativePath != current.Source.RelativePath || committed.Size != count ||
                committed.Id is not { Length: > 0 and <= 8192 } || committed.Version is not { Length: > 0 and <= 8192 } ||
                (committed.Id == current.Source.Id && committed.Version == current.Source.Version))
                throw new InvalidDataException("The connector could not confirm the new immutable version.");
            var version = inventory.Identity("file", committed.RelativePath, committed.Id, committed.Version);
            http.Response.Headers.ETag = "\"" + version + "\"";
            http.Response.Headers["X-CloudInlet-Version"] = version;
            http.Response.StatusCode = 204;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
    }
}
