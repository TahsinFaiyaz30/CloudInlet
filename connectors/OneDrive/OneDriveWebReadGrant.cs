using System.Globalization;
using System.Net;
using System.Web;
using CloudInlet.Connectors;

namespace CloudInlet.Core.OneDrive;

public sealed partial class OneDriveClient
{
    internal async Task<WebReadGrant> CreateWebReadGrantAsync(string drive, OneDriveItem reviewed, DateTimeOffset requestedExpiry, CancellationToken token)
    {
        if (reviewed.IsFolder) throw new ArgumentException("Select a OneDrive file version.");
        var path = $"drives/{Segment(drive)}/items/{Segment(reviewed.Id)}";
        // The publication facet explicitly identifies the version visible to this caller. A mutable
        // driveItem.downloadUrl cannot be used in place of a specific driveItemVersion URL.
        using var item = await GetJsonAsync(path + "?$select=id,name,size,eTag,cTag,lastModifiedDateTime,file,publication", token);
        EnsureUnchanged(reviewed, ParseItem(item.RootElement));
        if (!item.RootElement.TryGetProperty("publication", out var publication) ||
            publication.ValueKind != System.Text.Json.JsonValueKind.Object ||
            OneDriveAuthClient.Text(publication, "versionId") is not { Length: > 0 } version)
            throw new NotSupportedException("Microsoft did not identify the current retained file version. Connect this location through a gateway for live access.");

        if (requestedExpiry <= DateTimeOffset.UtcNow) throw new ArgumentOutOfRangeException(nameof(requestedExpiry));
        using var response = await SendGraphAsync(() => new(HttpMethod.Get, GraphUri(path + "/versions/" + Segment(version) + "/content")), token);
        if (response.StatusCode != HttpStatusCode.Found || response.Headers.Location is not { IsAbsoluteUri: true } location)
        {
            if (!response.IsSuccessStatusCode && (int)response.StatusCode >= 400) await ThrowApiAsync(response, token);
            throw new NotSupportedException("OneDrive did not issue a version-specific download address. Use a connector gateway.");
        }
        var url = SecureContentUri(location.AbsoluteUri);
        if (url.Fragment.Length > 0) throw new InvalidDataException("OneDrive returned an invalid content address.");
        // Graph documents opaque version redirects as lasting a few minutes, without promising a
        // deadline. Accept a directly usable address only when its provider signs that deadline.
        var fields = HttpUtility.ParseQueryString(url.Query);
        var isVersion = fields["sr"] switch
        {
            "bv" => !string.IsNullOrWhiteSpace(fields["versionid"]),
            "bs" => !string.IsNullOrWhiteSpace(fields["snapshot"]),
            _ => false
        };
        if (!url.IsDefaultPort || !url.IdnHost.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase) ||
            !isVersion || fields["sp"] != "r" || fields["spr"] != "https" || fields["si"] is not null ||
            fields["ss"] is not null || fields["srt"] is not null || string.IsNullOrWhiteSpace(fields["sig"]) ||
            string.IsNullOrWhiteSpace(fields["sv"]) || !DateTimeOffset.TryParse(fields["se"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires) ||
            expires <= DateTimeOffset.UtcNow || expires > requestedExpiry)
            throw new NotSupportedException("Microsoft did not issue a read-only version address with a verifiable expiry. Add your OneDrive account through a connector gateway in CloudInlet Web.");
        return new(url, version, expires);
    }
}
