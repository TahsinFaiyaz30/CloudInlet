using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

internal sealed partial class DriveRuntime
{
    private sealed class DavError(int status) : Exception
    {
        internal int Status => status;
    }

    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Windows = "urn:schemas-microsoft-com:";

    private string Relative(string raw)
    {
        if (!raw.StartsWith('/') || raw.Contains("//") || raw.IndexOfAny(['?', '#', '\\']) >= 0 ||
            raw.Contains("%2f", StringComparison.OrdinalIgnoreCase) || raw.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            throw new DavError(400);
        var path = Uri.UnescapeDataString(raw).TrimEnd('/');
        if (path == "/" + _share) return "";
        var prefix = "/" + _share + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) throw new DavError(404);
        var relative = path[prefix.Length..];
        if (!ConnectorDrive.Visible(relative)) throw new DavError(403);
        return relative;
    }

    private string Destination(string? raw)
    {
        if (raw is null) throw new DavError(400);
        var origin = $"http://127.0.0.1:{_port}/";
        if (raw.StartsWith(origin, StringComparison.OrdinalIgnoreCase)) raw = raw[(origin.Length - 1)..];
        if (!raw.StartsWith('/')) throw new DavError(403);
        var path = Relative(raw);
        return path.Length == 0 ? throw new DavError(403) : path;
    }

    private static string Tag(TransferEntry item) =>
        Tag(item.Id, item.Version);

    private static string Tag(string id, string version) =>
        "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "\0" + version))) + "\"";

    private async Task DispatchAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        var method = request.HttpMethod;
        response.Headers["Cache-Control"] = "no-store";
        var service = request.RawUrl == "/";
        var path = service ? "" : Relative(request.RawUrl ?? "");
        if (method == "OPTIONS")
        {
            response.Headers["DAV"] = _drive.Writable ? "1, 2" : "1";
            response.Headers["MS-Author-Via"] = "DAV";
            response.Headers["Allow"] = "OPTIONS, PROPFIND, HEAD, GET" +
                (_drive.Writable ? ", MKCOL, PUT, COPY, PROPPATCH, LOCK, UNLOCK" : "") +
                (_drive.CanDelete ? ", DELETE" : "") +
                (_drive.Writable && _drive.CanDelete ? ", MOVE" : "");
            response.ContentLength64 = 0;
            return;
        }
        if (method != "PROPFIND" && path.Length == 0) throw new DavError(403);
        if (method is not ("PROPFIND" or "GET" or "HEAD" or "PUT" or "MKCOL" or "MOVE" or "COPY" or "DELETE" or "LOCK" or "UNLOCK" or "PROPPATCH"))
            throw new DavError(405);
        if ((method is "PUT" or "MKCOL" or "MOVE" or "COPY" or "LOCK" or "UNLOCK" or "PROPPATCH" && !_drive.Writable) ||
            (method is "MOVE" or "DELETE" && !_drive.CanDelete)) throw new DavError(403);

        var entry = await _drive.FindAsync(path, ct).ConfigureAwait(false);
        if (method is "LOCK" or "UNLOCK")
        {
            await LockAsync(request, response, path, entry, ct).ConfigureAwait(false);
            return;
        }
        if (method is "DELETE" or "MOVE" or "PUT" or "MKCOL" or "PROPPATCH")
            CheckWrite(request, path, entry);
        if (request.Headers["If-Match"] is { } required &&
            (entry is null || required != "*" && required != Tag(entry))) throw new DavError(412);
        if (entry is not null && request.Headers["If-None-Match"] is { } excluded &&
            (excluded == "*" || excluded == Tag(entry))) throw new DavError(412);

        if (method is "PUT" or "MKCOL")
        {
            if (method == "MKCOL" && request.HasEntityBody) throw new DavError(415);
            if (method == "PUT" && request.Headers["Content-Range"] is not null) throw new DavError(400);
            var receipt = await _drive.PutAsync(path, entry, request.InputStream, request.ContentLength64, method == "MKCOL", ct)
                .ConfigureAwait(false);
            var tag = Tag(receipt.Id, receipt.Version);
            Forget(path, false);
            response.Headers["ETag"] = tag;
            if (_locks.TryGetValue(path, out var held)) _locks[path] = held with { Version = tag };
            response.StatusCode = entry is null ? 201 : 204;
            response.ContentLength64 = 0;
            return;
        }
        if (entry is null) throw new DavError(404);
        switch (method)
        {
            case "PROPPATCH":
                await PatchAsync(request, response, entry, ct).ConfigureAwait(false);
                break;
            case "PROPFIND":
                if (request.Headers["Depth"] is not ("0" or "1" or null)) throw new DavError(403);
                await PropertiesAsync(response, entry, service, request.Headers["Depth"] != "0", ct).ConfigureAwait(false);
                break;
            case "GET":
            case "HEAD":
                await SendAsync(request, response, entry, ct).ConfigureAwait(false);
                break;
            case "MOVE":
            case "COPY":
                var target = Destination(request.Headers["Destination"]);
                var prior = await _drive.FindAsync(target, ct).ConfigureAwait(false);
                if (Locked(target) is not null) throw new DavError(423);
                if (prior is not null && request.Headers["Overwrite"] == "F") throw new DavError(412);
                await _drive.TransferAsync(entry, target, prior, method == "MOVE", ct).ConfigureAwait(false);
                Forget(target, entry.IsFolder);
                if (method == "MOVE")
                {
                    Forget(path, entry.IsFolder);
                    _locks.Remove(path);
                }
                response.StatusCode = prior is null ? 201 : 204;
                response.ContentLength64 = 0;
                break;
            case "DELETE":
                await _drive.DeleteAsync(entry, ct).ConfigureAwait(false);
                _locks.Remove(path);
                Forget(path, entry.IsFolder);
                response.StatusCode = 204;
                response.ContentLength64 = 0;
                break;
        }
    }

    private async Task SendAsync(HttpListenerRequest request, HttpListenerResponse response,
        TransferEntry entry, CancellationToken ct)
    {
        if (entry.IsFolder) throw new DavError(405);
        response.ContentType = "application/octet-stream";
        response.Headers["ETag"] = Tag(entry);
        response.Headers["Last-Modified"] = Metadata(entry).Modified.ToString("R", CultureInfo.InvariantCulture);
        response.Headers["Accept-Ranges"] = "bytes";
        long offset = 0, count = entry.Size;
        if (request.Headers["Range"] is { } range &&
            (request.Headers["If-Range"] is not { } required || required == Tag(entry)))
        {
            if (!RangeHeaderValue.TryParse(range, out var parsed) || parsed.Unit != "bytes" ||
                parsed.Ranges.Count != 1 || entry.Size == 0) throw new DavError(416);
            var slice = parsed.Ranges.Single();
            offset = slice.From ?? Math.Max(0, entry.Size - slice.To!.Value);
            var last = slice.From is not null && slice.To.HasValue ? Math.Min(slice.To.Value, entry.Size - 1) : entry.Size - 1;
            if (offset > last)
            {
                response.Headers["Content-Range"] = $"bytes */{entry.Size}";
                throw new DavError(416);
            }
            count = last - offset + 1;
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {offset}-{last}/{entry.Size}";
        }
        response.ContentLength64 = count;
        if (request.HttpMethod == "GET")
            await _drive.ReadAsync(entry, offset, count, response.OutputStream, ct).ConfigureAwait(false);
    }

    private async Task PropertiesAsync(HttpListenerResponse response, TransferEntry entry,
        bool service, bool children, CancellationToken ct)
    {
        var result = new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XAttribute(XNamespace.Xmlns + "Z", Windows), Properties(entry, service));
        // The service root must never enumerate any mounted locations.
        if (!service && entry.IsFolder && children)
        {
            foreach (var item in await _drive.ListAsync(entry, ct).ConfigureAwait(false))
                result.Add(Properties(item, false));
        }
        await WriteXmlAsync(response, result, 207, ct).ConfigureAwait(false);
    }

    private static async Task WriteXmlAsync(HttpListenerResponse response, XElement result, int status, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" + result.ToString(SaveOptions.DisableFormatting));
        response.StatusCode = status;
        response.ContentType = "text/xml; charset=\"utf-8\"";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private XElement Properties(TransferEntry entry, bool service)
    {
        var href = service ? "/" : "/" + _share + "/" +
            string.Join("/", entry.RelativePath.Split('/').Select(Uri.EscapeDataString)) +
            (entry.IsFolder && entry != _drive.Root ? "/" : "");
        var name = service ? "CloudInlet" : entry == _drive.Root ? _drive.Label : ConnectorDrive.Name(entry.RelativePath);
        var meta = Metadata(entry);
        var props = new XElement(Dav + "prop",
            new XElement(Dav + "displayname", name),
            new XElement(Dav + "resourcetype", entry.IsFolder ? new XElement(Dav + "collection") : null),
            new XElement(Dav + "creationdate", meta.Created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
            new XElement(Dav + "getlastmodified", meta.Modified.ToString("R", CultureInfo.InvariantCulture)),
            new XElement(Dav + "getetag", meta.Version),
            new XElement(Dav + "getcontenttype", entry.IsFolder ? "httpd/unix-directory" : "application/octet-stream"),
            entry.IsFolder ? null : new XElement(Dav + "getcontentlength", entry.Size),
            new XElement(Windows + "Win32LastAccessTime", meta.Accessed.ToString("R", CultureInfo.InvariantCulture)),
            new XElement(Windows + "Win32FileAttributes", ((int)meta.Attributes).ToString("X8", CultureInfo.InvariantCulture)));
        return new XElement(Dav + "response", new XElement(Dav + "href", href),
            new XElement(Dav + "propstat", props, new XElement(Dav + "status", "HTTP/1.1 200 OK")));
    }
}
