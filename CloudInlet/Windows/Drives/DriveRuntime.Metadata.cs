using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

internal sealed partial class DriveRuntime
{
    // Win32 properties have no portable representation in the connector contract.
    // Scope them to the mounted version and discard them when it changes.
    private sealed record FileMetadata(string Version, DateTimeOffset Created, DateTimeOffset Modified,
        DateTimeOffset Accessed, FileAttributes Attributes);
    private readonly ConcurrentDictionary<string, FileMetadata> _metadata = new(StringComparer.OrdinalIgnoreCase);

    private FileMetadata Metadata(TransferEntry entry)
    {
        var tag = Tag(entry);
        if (_metadata.TryGetValue(entry.RelativePath, out var value) && value.Version == tag) return value;
        var attrs = (entry.IsFolder ? FileAttributes.Directory : FileAttributes.Archive) |
            (_drive.Writable ? 0 : FileAttributes.ReadOnly);
        return new(tag, entry.ModifiedUtc, entry.ModifiedUtc, entry.ModifiedUtc, attrs);
    }

    private void Forget(string path, bool folder)
    {
        _metadata.TryRemove(path, out _);
        if (!folder) return;
        foreach (var key in _metadata.Keys)
            if (key.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) _metadata.TryRemove(key, out _);
    }

    private async Task PatchAsync(HttpListenerRequest request, HttpListenerResponse response, TransferEntry entry, CancellationToken ct)
    {
        using var xml = XmlReader.Create(request.InputStream, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16384
        });
        var payload = await XElement.LoadAsync(xml, LoadOptions.None, ct).ConfigureAwait(false);
        var properties = payload.Elements(Dav + "set").Elements(Dav + "prop").Elements().ToArray();
        if (payload.Name != Dav + "propertyupdate" || payload.Elements().Any(e => e.Name != Dav + "set") ||
            properties.Length == 0 || properties.Any(p => p.HasElements || p.Name.Namespace != Windows))
            throw new DavError(403);
        static DateTimeOffset Time(string text) =>
            DateTimeOffset.TryParseExact(text, "R", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result)
                ? result : throw new DavError(400);
        const FileAttributes allowed = FileAttributes.ReadOnly | FileAttributes.Archive | FileAttributes.Hidden;
        var updated = Metadata(entry);
        foreach (var property in properties)
        {
            updated = property.Name.LocalName switch
            {
                "Win32CreationTime" => updated with { Created = Time(property.Value) },
                "Win32LastModifiedTime" => updated with { Modified = Time(property.Value) },
                "Win32LastAccessTime" => updated with { Accessed = Time(property.Value) },
                "Win32FileAttributes" when int.TryParse(property.Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var attrs)
                    => updated with { Attributes = ((FileAttributes)attrs & allowed) | (entry.IsFolder ? FileAttributes.Directory : 0) },
                _ => throw new DavError(403)
            };
        }
        if (_metadata.Count >= 4096 && !_metadata.ContainsKey(entry.RelativePath))
            _metadata.TryRemove(_metadata.First().Key, out _);
        _metadata[entry.RelativePath] = updated;
        var href = Properties(entry, false).Element(Dav + "href");
        var result = new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XAttribute(XNamespace.Xmlns + "Z", Windows), new XElement(Dav + "response", href,
                new XElement(Dav + "propstat", new XElement(Dav + "prop", properties.Select(p => new XElement(p.Name))),
                    new XElement(Dav + "status", "HTTP/1.1 200 OK"))));
        await WriteXmlAsync(response, result, 207, ct).ConfigureAwait(false);
    }
}
