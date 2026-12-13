using System.Net;
using System.Xml.Linq;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

internal sealed partial class DriveRuntime
{
    // Only accessed while holding the per-drive mutation gate. Explorer acquires
    // a write lock after creating a destination and before sending the contents.
    private sealed record WriteLock(string Token, string Version, long Until);
    private readonly Dictionary<string, WriteLock> _locks = new(StringComparer.OrdinalIgnoreCase);
    private WriteLock? Locked(string path)
    {
        if (!_locks.TryGetValue(path, out var current)) return null;
        if (current.Until > Environment.TickCount64) return current;
        _locks.Remove(path);
        return null;
    }

    private void CheckWrite(HttpListenerRequest request, string path, TransferEntry? entry)
    {
        if (Locked(path) is { } current)
        {
            if (request.Headers["If"] != $"(<{current.Token}>)") throw new DavError(423);
            if (entry is null || current.Version != Tag(entry)) throw new DavError(412);
        }
        else if (request.Headers["If"] is not null) throw new DavError(412);
        if (entry?.IsFolder == true && _locks.Any(x => x.Value.Until > Environment.TickCount64 &&
            x.Key.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))) throw new DavError(423);
    }

    private async Task LockAsync(HttpListenerRequest request, HttpListenerResponse response,
        string path, TransferEntry? item, CancellationToken ct)
    {
        var current = Locked(path);
        if (request.HttpMethod == "UNLOCK")
        {
            if (current is null || request.Headers["Lock-Token"] != $"<{current.Token}>") throw new DavError(409);
            _locks.Remove(path);
            response.StatusCode = 204;
            response.ContentLength64 = 0;
            return;
        }
        if (item is null || item.IsFolder) throw new DavError(405);
        CheckWrite(request, path, item);
        if (_locks.Count >= 64)
        {
            foreach (var key in _locks.Where(x => x.Value.Until <= Environment.TickCount64).Select(x => x.Key).ToArray())
                _locks.Remove(key);
        }
        var token = current?.Token ?? "opaquelocktoken:" + Guid.NewGuid();
        _locks[path] = new(token, Tag(item), Environment.TickCount64 + 300000);
        response.Headers["Lock-Token"] = $"<{token}>";
        var active = new XElement(Dav + "activelock",
            new XElement(Dav + "locktype", new XElement(Dav + "write")),
            new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")),
            new XElement(Dav + "depth", "0"),
            new XElement(Dav + "timeout", "Second-300"),
            new XElement(Dav + "locktoken", new XElement(Dav + "href", token)));
        await WriteXmlAsync(response, new XElement(Dav + "prop", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XElement(Dav + "lockdiscovery", active)), 200, ct).ConfigureAwait(false);
    }
}
