using System.Security.Cryptography;
using System.Text.Json;

namespace CloudInlet.Core;

public static class WebStorageScope
{
    public static string Id(string provider, string account, string container) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { provider, account, container }))).ToLowerInvariant();
}
