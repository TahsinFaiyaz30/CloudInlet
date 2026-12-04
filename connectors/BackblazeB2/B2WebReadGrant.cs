using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CloudInlet.Connectors;

namespace CloudInlet.Core.B2;

public sealed partial class B2CloudStore
{
    internal WebReadGrant CreateWebReadGrant(string bucketId, string bucketName, CloudObject file, DateTimeOffset requestedExpiry)
    {
        ValidateAccess(bucketId, file.Key, "readFiles");
        var endpoint = Current.S3ApiUrl;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.AbsolutePath != "/" || !origin.IsDefaultPort || origin.UserInfo.Length + origin.Query.Length + origin.Fragment.Length != 0)
            throw new NotSupportedException("This B2 connection does not advertise a secure S3 endpoint. Use a connector gateway.");
        var match = Regex.Match(origin.Host, @"\As3\.([a-z0-9-]+)\.backblazeb2\.com\z", RegexOptions.CultureInvariant);
        if (!match.Success) throw new NotSupportedException("The B2 S3 signing region could not be verified.");
        var credentials = _credentials ?? throw new InvalidOperationException("Reconnect the selected B2 account.");
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var seconds = Math.Min(604800, (long)Math.Floor((requestedExpiry - now).TotalSeconds));
        if (seconds < 1) throw new ArgumentOutOfRangeException(nameof(requestedExpiry));
        var timestamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = timestamp[..8];
        var region = match.Groups[1].Value;
        var scope = $"{day}/{region}/s3/aws4_request";
        var path = "/" + Uri.EscapeDataString(bucketName) + "/" + EncodeName(file.Key);
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256",
            ["X-Amz-Credential"] = $"{credentials.KeyId}/{scope}",
            ["X-Amz-Date"] = timestamp,
            ["X-Amz-Expires"] = seconds.ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host",
            ["versionId"] = file.FileId
        };
        var canonicalQuery = string.Join('&', query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        var request = $"GET\n{path}\n{canonicalQuery}\nhost:{origin.Host}\n\nhost\nUNSIGNED-PAYLOAD";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request))).ToLowerInvariant();
        var toSign = $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n{hash}";
        var secret = Encoding.UTF8.GetBytes("AWS4" + credentials.ApplicationKey);
        try
        {
            foreach (var value in new[] { day, region, "s3", "aws4_request" })
            {
                var next = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(value));
                CryptographicOperations.ZeroMemory(secret);
                secret = next;
            }
            var signature = Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(toSign))).ToLowerInvariant();
            return new(new Uri(origin.GetLeftPart(UriPartial.Authority) + path + "?" + canonicalQuery + "&X-Amz-Signature=" + signature),
                file.FileId, now.AddSeconds(seconds));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
