using System.Security.Cryptography;
using System.Text.Json;

namespace CloudInlet.Core;

public static class WebStorageScope
{
    public static string Id(string provider, string account, string container) =>
        CloudInlet.Connectors.WindowsSyncBinding.IdentityFor(provider,account,container);
}
