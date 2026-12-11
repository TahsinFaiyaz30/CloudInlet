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
    public WebSetupAdvice SetupAdvice => new(Current.Account.Capabilities.Contains("writeKeys")
        ? "Select Connect live storage to let Backblaze issue a web key for this location. Your backup key stays on this PC."
        : "Your backup key stays on this PC. It can access files but cannot issue keys. For access while this PC is off, enter a separate web key for this bucket. If you already made one, reuse it. To create one, choose Read Only or Read and Write in Backblaze App Keys.",
        Current.Account.Capabilities.Contains("writeKeys"), "allowParentPrefix",
        "Allow a web key that also covers other folders in this bucket. CloudInlet Web will expose only the selected folder.");

    public IReadOnlyList<ConnectorField> WebFields => [
        new("keyId", "Web application key ID"),
        new("key", "Dedicated web application key", true)
    ];

    public async Task<WebLiveBinding> ConfigureWebAsync(TransferLocation location, IReadOnlyDictionary<string, string> fields,
        bool writable, DateTimeOffset? expiresAt, CancellationToken token)
    {
        var prefix = await GetWebFolderPrefixAsync(location, token);
        var required = writable ? new[] { "listFiles", "readFiles", "writeFiles", "deleteFiles" } : ["listFiles", "readFiles"];
        var keyId = fields.GetValueOrDefault("keyId")?.Trim();
        var key = fields.GetValueOrDefault("key")?.Trim();
        bool allowParentPrefix = fields.GetValueOrDefault("allowParentPrefix") == "true";
        if (string.IsNullOrEmpty(key) && string.IsNullOrEmpty(keyId))
        {
            if (!Current.Account.Capabilities.Contains("writeKeys")) throw new IOException("Enter the ID and secret of a separate web key for this bucket. You can reuse a web key you already created.");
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
            if (auth.Account.AccountId != Current.Account.AccountId)
                throw new IOException("This key belongs to a different Backblaze account.");
            if (auth.Account.AllowedBucketId != location.ContainerId)
                throw new IOException("Restrict the web key to this single bucket in Backblaze App Keys.");
            var keyPrefix = auth.Account.AllowedNamePrefix ?? "";
            if (!prefix.StartsWith(keyPrefix, StringComparison.Ordinal))
                throw new IOException("This key cannot access the selected folder. Check its file name prefix in Backblaze.");
            if (keyPrefix != prefix && !allowParentPrefix)
                throw new IOException($"Use the file name prefix '{prefix}' or approve the broader key scope for this folder.");
            var missing = required.Except(auth.Account.Capabilities).ToArray();
            if (missing.Length > 0) throw new IOException("The web key is missing: " + string.Join(", ", missing) + ".");
            string[] bucketCapabilities = [
                "listAllBucketNames", "listBuckets", "readBuckets", "writeBuckets",
                "readBucketEncryption", "writeBucketEncryption", "readBucketRetentions", "writeBucketRetentions",
                "readBucketLifecycleRules", "writeBucketLifecycleRules",
                "listFiles", "readFiles", "shareFiles", "writeFiles", "deleteFiles",
                "readFileLegalHolds", "writeFileLegalHolds", "readFileRetentions", "writeFileRetentions",
                "bypassGovernance", "readBucketReplications", "writeBucketReplications", "readBucketNotifications", "writeBucketNotifications",
                "readBucketLogging", "writeBucketLogging"
            ];
            var unsupported = auth.Account.Capabilities.Except(bucketCapabilities).Order(StringComparer.Ordinal).ToArray();
            if (unsupported.Length > 0)
                throw new IOException($"CloudInlet Web cannot accept these B2 permissions ({string.Join(", ", unsupported)}). Choose a standard key for this bucket.");
        }
        return new("b2-native-v4", null, JsonSerializer.SerializeToElement(new { bucket = location.ContainerId, prefix, keyId, key, writable, allowParentPrefix, until = expiresAt?.ToUnixTimeMilliseconds() }));
    }

    public async Task EnableNotificationsAsync(TransferLocation location, Uri receiver, string signingSecret, CancellationToken token)
    {
        if (!receiver.IsAbsoluteUri || receiver.Scheme != "https" || !string.IsNullOrEmpty(receiver.UserInfo) ||
            signingSecret.Length != 32 || !signingSecret.All(char.IsAsciiLetterOrDigit)) throw new InvalidDataException("Invalid webhook setup.");
        if (!Current.Account.Capabilities.Contains("readBucketNotifications") || !Current.Account.Capabilities.Contains("writeBucketNotifications"))
            throw new IOException("The backup key needs readBucketNotifications and writeBucketNotifications to configure push. Backblaze Support may need to enable Event Notifications for this account.");
        var prefix = await GetWebFolderPrefixAsync(location, token);
        var name = "CloudInlet-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(receiver.AbsoluteUri)))[..16];
        string[] events = ["b2:ObjectCreated:*", "b2:ObjectDeleted:*", "b2:HideMarkerCreated:*"];
        try
        {
            var lookup = "b2_get_bucket_notification_rules?bucketId=" + Uri.EscapeDataString(location.ContainerId);
            using var existing = await ApiAsync(lookup, null, token);
            var rules = GetRules(existing);
            if (rules.Any(MatchesSubscription)) return;

            // B2 replaces all rules for a bucket. Preserve independently configured and suspended rules.
            if (rules.Length > 0)
                throw new IOException("This bucket already has notification rules. Add the CloudInlet rule in the B2 console using the receiver and signing secret shown here, then retry.");
            var rule = new
            {
                name,
                isEnabled = true,
                objectNamePrefix = prefix,
                eventTypes = events,
                targetConfiguration = new
                {
                    targetType = "webhook", url = receiver.AbsoluteUri, hmacSha256SigningSecret = signingSecret,
                    maxEventsPerBatch = 25, customHeaders = Array.Empty<object>()
                }
            };
            using var saved = await ApiAsync("b2_set_bucket_notification_rules",
                new { bucketId = location.ContainerId, eventNotificationRules = new[] { rule } },
                token, retryNetwork: false, retryTransient: false);
            if (!GetRules(saved).Any(MatchesSubscription))
                throw new IOException("Backblaze did not confirm an active notification rule for this location. CloudInlet will continue checking for changes.");
        }
        catch (B2RequestException ex) when (ex.Code == "api_not_enabled")
        {
            throw new IOException("Backblaze has not enabled Event Notifications for this account. CloudInlet will continue checking for changes. To enable push, request access from Backblaze Support and try again.", ex);
        }

        JsonElement[] GetRules(JsonDocument document)
        {
            var body = document.RootElement;
            if (body.ValueKind == JsonValueKind.Array)
            {
                var matching = body.EnumerateArray().Where(x => OptionalString(x, "bucketId") == location.ContainerId).ToArray();
                if (matching.Length != 1) throw new IOException("Backblaze did not return notification rules for the selected bucket.");
                body = matching[0];
            }
            if (body.ValueKind != JsonValueKind.Object || OptionalString(body, "bucketId") != location.ContainerId ||
                !body.TryGetProperty("eventNotificationRules", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new IOException("Backblaze did not return notification rules for the selected bucket.");
            return list.EnumerateArray().ToArray();
        }

        bool MatchesSubscription(JsonElement rule) =>
            rule.GetProperty("isEnabled").GetBoolean() &&
            !(rule.TryGetProperty("isSuspended", out var suspended) && suspended.GetBoolean()) &&
            OptionalString(rule, "objectNamePrefix") == prefix &&
            events.All(t => rule.GetProperty("eventTypes").EnumerateArray().Any(e => e.GetString() == t)) &&
            rule.TryGetProperty("targetConfiguration", out var target) &&
            OptionalString(target, "url") == receiver.AbsoluteUri && OptionalString(target, "hmacSha256SigningSecret") == signingSecret;
    }

    private async Task<string> GetWebFolderPrefixAsync(TransferLocation location, CancellationToken token)
    {
        var scope = await GetFolderScopeAsync(location, token);
        var prefix = scope.Path.Length == 0 ? "" : scope.Path.TrimEnd('/') + "/";
        // A B2 filename prefix can start inside a directory. Its parent is too broad to delegate.
        ValidateAccess(location.ContainerId, prefix, "listFiles");
        return prefix;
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
