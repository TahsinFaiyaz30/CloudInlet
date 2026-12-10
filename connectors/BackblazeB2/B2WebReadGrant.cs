using System.Globalization;
using System.Text.Json;
using CloudInlet.Core.Transfers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CloudInlet.Connectors;

namespace CloudInlet.Core.B2;

public sealed partial class B2CloudStore
{
    public IReadOnlyList<ConnectorField> WebFields => [
        new("keyId", "Dedicated web application key ID (optional if this account can create keys)"),
        new("key", "Dedicated web application key", true)
    ];

    public async Task<WebLiveBinding> ConfigureWebAsync(TransferLocation location, IReadOnlyDictionary<string, string> fields,
        bool writable, DateTimeOffset? expiresAt, CancellationToken token)
    {
        var scope = await GetFolderScopeAsync(location, token);
        var prefix = scope.Path.Length == 0 ? "" : scope.Path.TrimEnd('/') + "/";
        var required = writable ? new[] { "listFiles", "readFiles", "writeFiles", "deleteFiles" } : ["listFiles", "readFiles"];
        var keyId = fields.GetValueOrDefault("keyId")?.Trim();
        var key = fields.GetValueOrDefault("key")?.Trim();
        if (string.IsNullOrEmpty(key) && string.IsNullOrEmpty(keyId))
        {
            if (!Current.Account.Capabilities.Contains("writeKeys")) throw new IOException("Create a dedicated application key in Backblaze for this bucket and exact folder prefix, then enter it here.");
            using var issued = await ApiAsync("b2_create_key", new
            {
                accountId = Current.Account.AccountId,
                keyName = "CloudInletWeb-" + Guid.NewGuid().ToString("N")[..14],
                capabilities = required,
                bucketIds = new[] { location.ContainerId },
                namePrefix = prefix.Length == 0 ? null : prefix,
                validDurationInSeconds = expiresAt is null ? (long?)null : Math.Max(1L, (long)(expiresAt.Value - DateTimeOffset.UtcNow).TotalSeconds)
            },
                token, retryNetwork: false, retryTransient: false);
            keyId = RequiredString(issued.RootElement, "applicationKeyId"); key = RequiredString(issued.RootElement, "applicationKey");
        }
        else
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(keyId) || keyId == _credentials?.KeyId)
                throw new IOException("Use a separate bucket-restricted web key, with both its ID and secret.");
            var auth = await AuthorizeAsync(new B2Credentials(keyId, key), token);
            string[] permitted = ["listBuckets", "readBuckets", "listAllBucketNames", "shareFiles", "readBucketEncryption", "readFileLegalHolds", "readFileRetentions", .. required];
            if (auth.Account.AccountId != Current.Account.AccountId || auth.Account.AllowedBucketId != location.ContainerId ||
                (auth.Account.AllowedNamePrefix ?? "") != prefix || required.Except(auth.Account.Capabilities).Any() ||
                auth.Account.Capabilities.Except(permitted).Any()) throw new IOException("The web key must match this bucket, folder and access level.");
        }
        return new("b2-native-v4", null, JsonSerializer.SerializeToElement(new { bucket = location.ContainerId, prefix, keyId, key, writable, until = expiresAt?.ToUnixTimeMilliseconds() }));
    }

    public async Task EnableNotificationsAsync(TransferLocation location, Uri receiver, string signingSecret, CancellationToken token)
    {
        if (!receiver.IsAbsoluteUri || receiver.Scheme != "https" || !string.IsNullOrEmpty(receiver.UserInfo) ||
            signingSecret.Length != 32 || !signingSecret.All(char.IsAsciiLetterOrDigit)) throw new InvalidDataException("Invalid webhook setup.");
        if (!Current.Account.Capabilities.Contains("readBucketNotifications") || !Current.Account.Capabilities.Contains("writeBucketNotifications"))
            throw new IOException("The backup key needs readBucketNotifications and writeBucketNotifications to configure push. Backblaze Support may need to enable Event Notifications for this account.");
        var scope = await GetFolderScopeAsync(location, token);
        var prefix = scope.Path.Length == 0 ? "" : scope.Path.TrimEnd('/') + "/";
        var name = "CloudInlet-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(receiver.AbsoluteUri)))[..16];
        string[] events = ["b2:ObjectCreated:*", "b2:ObjectDeleted:*", "b2:HideMarkerCreated:*"];
        using var existing = await ApiAsync("b2_get_bucket_notification_rules", new { bucketId = location.ContainerId }, token);
        var body = existing.RootElement;
        if (body.ValueKind == JsonValueKind.Array)
            body = body.EnumerateArray().Single(rule => RequiredString(rule, "bucketId") == location.ContainerId);
        if (body.TryGetProperty("bucketId", out var returned) && returned.GetString() != location.ContainerId)
            throw new IOException("The provider returned rules for a different bucket.");
        var rules = body.GetProperty("eventNotificationRules").EnumerateArray().ToArray();
        if (rules.Any(r => r.GetProperty("isEnabled").GetBoolean() &&
            !(r.TryGetProperty("isSuspended", out var suspended) && suspended.GetBoolean()) && r.GetProperty("objectNamePrefix").GetString() == prefix &&
            events.All(t => r.GetProperty("eventTypes").EnumerateArray().Any(e => e.GetString() == t)) &&
            r.GetProperty("targetConfiguration").GetProperty("url").GetString() == receiver.AbsoluteUri &&
            OptionalString(r.GetProperty("targetConfiguration"), "hmacSha256SigningSecret") == signingSecret)) return;
        // B2 replaces the full rule list. Never rewrite independent rules or suspended subscriptions.
        if (rules.Length > 0) throw new IOException("This bucket already has notification rules. Add the CloudInlet rule in the B2 console using the receiver and signing secret shown here, then retry.");
        using var saved = await ApiAsync("b2_set_bucket_notification_rules", new
        {
            bucketId = location.ContainerId,
            eventNotificationRules = new[]{new {name,isEnabled=true,objectNamePrefix=prefix,eventTypes=events,
                targetConfiguration=new {targetType="webhook",url=receiver.AbsoluteUri,hmacSha256SigningSecret=signingSecret,maxEventsPerBatch=25,customHeaders=Array.Empty<object>()}}}
        }, token, retryNetwork: false, retryTransient: false);
    }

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
