using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.B2;
using CloudInlet.WebGateway;
using Microsoft.AspNetCore.Http;

internal static class RecoveryVerification
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Root = "approved/";
    private const string Allowed = Root + "files-";
    private const string Current = Allowed + "current.txt";
    private const string Deleted = Allowed + "deleted.txt";

    public static async Task Run(GatewaySettings fixture, IServiceProvider services, string owner, string guest, Action<bool, string> check)
    {
        // Exercise the actual B2 connector's authorization and history implementation. Every
        // provider request ends in FixtureTransport, which implements only read-only operations.
        var upstream = new FixtureTransport();
        var context = new ConnectorContext("fixture-account", new(), JsonSerializer.Serialize(new B2Credentials("fixture-key", "fixture-secret")))
            { CreateHttpHandler = () => upstream };
        var session = await new B2Connector().OpenAsync(context, default);
        using var store = (ICloudStore)session;
        var settings = new GatewaySettings
        {
            WorkspaceId = fixture.WorkspaceId, ConnectionId = fixture.ConnectionId, ApiOrigin = fixture.ApiOrigin,
            ListenOrigin = fixture.ListenOrigin, WebOrigin = fixture.WebOrigin, RegistryDirectory = fixture.RegistryDirectory,
            Location = new("b2", "fixture-account", "fixture-bucket", "", Root, "B2 fixtures"),
            AllowRestore = true, TrashKeyPrefix = Allowed
        };
        using var api = new HttpClient { BaseAddress = new(fixture.ApiOrigin) };
        var handler = new GatewayHttp(settings, new(settings, session), api, store);
        async Task<(int Status, string Json)> Request(GatewayRoute route, string bearer, string? id = null)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Headers.Authorization = "Bearer " + bearer;
            http.Request.Method = route == GatewayRoute.Restore ? "POST" : "GET";
            using var bytes = new MemoryStream();
            http.Response.Body = bytes;
            await handler.Handle(http, route, id);
            return (http.Response.StatusCode, System.Text.Encoding.UTF8.GetString(bytes.ToArray()));
        }
        var list = await Request(GatewayRoute.Files, owner);
        check(list.Status == 200, "real B2 connector opened the restricted fixture");
        var metadata = JsonSerializer.Deserialize<FixtureListing>(list.Json, Json)!;
        check(metadata.Capabilities is { Versions: true, Trash: true, Restore: false },
            "only read-safe recovery capabilities published for the real B2 connector");
        var file = metadata.Entries.Single(e => e.Path == "files-current.txt");
        var history = await Request(GatewayRoute.Versions, owner, file.Id);
        var versions = JsonSerializer.Deserialize<FixtureRows>(history.Json, Json)!.Items;
        check(history.Status == 200 && versions.Length == 2 && versions.All(r => r.Path == "files-current.txt") &&
            versions.Select(r => r.Id).Distinct().Count() == 2 && versions.All(r => !r.Restorable), "only exact-path retained uploads shown");
        var trash = await Request(GatewayRoute.Trash, owner);
        var deleted = JsonSerializer.Deserialize<FixtureRows>(trash.Json, Json)!.Items;
        check(trash.Status == 200 && deleted is [{ Path: "files-deleted.txt", Restorable: false }] &&
            !trash.Json.Contains("cloudbay") && !trash.Json.Contains("private-marker"), "hide markers scoped to the authorized root and private metadata filtered");
        check((await Request(GatewayRoute.Versions, owner, new string('a', 64))).Status == 404, "unrecognized file cannot request history");
        var providerCalls = upstream.Requests;
        check((await Request(GatewayRoute.Versions, guest, file.Id)).Status == 403 &&
            (await Request(GatewayRoute.Trash, guest)).Status == 403 &&
            (await Request(GatewayRoute.Restore, guest, deleted[0].Id)).Status == 403 && upstream.Requests == providerCalls,
            "guest history, trash, and restore denied before contacting the connector");
        check((await Request(GatewayRoute.Restore, owner, deleted[0].Id)).Status == 409 && upstream.Requests == providerCalls,
            "even the opted-in owner cannot issue a restore without safe destination preconditions");
        upstream.Outside = true;
        var invalid = await Request(GatewayRoute.Trash, owner);
        check(invalid.Status == 503 && invalid.Json.Length == 0, "no partial recovery data escapes when the upstream reports a sibling root");
    }

    private sealed record FixtureRows(RecoveryEntry[] Items);
    private sealed class FixtureTransport : HttpMessageHandler
    {
        public bool Outside { get; set; }
        public int Requests { get; private set; }
        private static HttpResponseMessage Response(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        private sealed record Stored(string FileName, string FileId, string Action, long UploadTimestamp)
        {
            public string BucketId => "fixture-bucket";
            public long ContentLength => Action == "upload" ? 4 : 0;
            public string? ContentSha1 => Action == "upload" ? new string('a', 40) : null;
        }
        private readonly Stored[] _versions =
        [
            new(Current, "current", "upload", 3000), new(Current, "earlier-hide", "hide", 2000), new(Current, "earlier", "upload", 1000),
            new(Current + ".sibling", "sibling-upload", "upload", 2000),
            new(Deleted, "deleted-now", "hide", 2000), new(Deleted, "deleted-before", "upload", 1000),
            new(Allowed + "hidden/.cloudbay/private-marker", "internal", "hide", 3000),
            new("approved-other/files-secret", "other-root", "hide", 4000)
        ];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var op = request.RequestUri!.Segments[^1];
            if (op == "b2_authorize_account")
                return Response(new { accountId = "fixture-account", authorizationToken = "fixture-auth",
                    apiInfo = new { storageApi = new { apiUrl = "https://storage.invalid", downloadUrl = "https://bytes.invalid",
                        absoluteMinimumPartSize = 5000000, recommendedPartSize = 10000000,
                        allowed = new { capabilities = new[] { "readFiles", "listFiles" }, namePrefix = Allowed,
                            buckets = new[] { new { id = "fixture-bucket", name = "fixture-bucket" } } } } } });
            using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (body.RootElement.GetProperty("bucketId").GetString() != "fixture-bucket")
                throw new InvalidDataException("The fixture rejected a different bucket.");
            var prefix = body.RootElement.GetProperty("prefix").GetString()!;
            if (!prefix.StartsWith(Allowed, StringComparison.Ordinal))
                throw new InvalidDataException("The fixture rejected a request outside the credential's prefix.");
            if (op == "b2_list_file_names")
                return Response(new { files = new[] { _versions[0], _versions[3] }, nextFileName = (string?)null });
            if (op == "b2_list_file_versions")
            {
                var rows = _versions.Where(f => f.FileName.StartsWith(prefix, StringComparison.Ordinal));
                if (Outside) rows = rows.Append(_versions[^1]);
                return Response(new { files = rows, nextFileName = (string?)null, nextFileId = (string?)null });
            }
            throw new InvalidOperationException("Unexpected operation in the read-only fixture: " + op);
        }
    }
}
