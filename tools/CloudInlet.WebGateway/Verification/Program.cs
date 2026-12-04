using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Transfers;
using CloudInlet.WebGateway;
using ExampleConnector;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

var repo = new DirectoryInfo(AppContext.BaseDirectory);
while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "CloudInlet.sln"))) repo = repo.Parent;
if (repo is null) throw new InvalidOperationException("Run the gateway verification from a built CloudInlet checkout.");
var work = Path.Combine(repo.FullName, "artifacts", "web-gateway", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var gateway = typeof(GatewaySettings).Assembly.Location;
var workspace = "fixture-workspace";
var connection = "fixture-connection";
using var rsa = RSA.Create(2048);
var certRequest = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var alt = new SubjectAlternativeNameBuilder();
alt.AddIpAddress(IPAddress.Loopback);
alt.AddDnsName("localhost");
certRequest.CertificateExtensions.Add(alt.Build());
using var cert = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
var certPath = Path.Combine(work, "fixture.pfx");
var certPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
await File.WriteAllBytesAsync(certPath, cert.Export(X509ContentType.Pfx, certPassword));
var assertions = 0;
void Check(bool value, string name)
{
    if (!value) throw new InvalidDataException("Failed assertion: " + name);
    assertions++;
}
var tokens = new Dictionary<string, GatewayTicket>();
var revokeAfterInspection = new HashSet<string>();
string Ticket(string scope = "owner", string[]? selected = null, string? checkWorkspace = null,
    string? checkConnection = null, int seconds = 90, string[]? permissions = null)
{
    var credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    lock (tokens) tokens[credential] = new(checkWorkspace ?? workspace, checkConnection ?? connection,
        scope, selected ?? [], permissions ?? ["view", "download"], DateTimeOffset.UtcNow.AddSeconds(seconds));
    return credential;
}
var inspectUp = true;
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(s => s.Listen(IPAddress.Loopback, 0));
await using var api = builder.Build();
api.MapPost("/api/tickets/inspect", (HttpContext context) =>
{
    if (!Volatile.Read(ref inspectUp)) return Results.StatusCode(503);
    if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var auth) ||
        auth.Scheme != "Bearer" || auth.Parameter is null) return Results.StatusCode(401);
    lock (tokens)
    {
        if (!tokens.TryGetValue(auth.Parameter, out var ticket)) return Results.StatusCode(403);
        if (revokeAfterInspection.Remove(auth.Parameter)) tokens.Remove(auth.Parameter);
        return Results.Json(ticket);
    }
});
await api.StartAsync();
var options = new GatewaySettings
{
    WorkspaceId = workspace, ConnectionId = connection, ApiOrigin = api.Urls.Single(), WebOrigin = "https://viewer.example",
    ListenOrigin = "https://127.0.0.1:0", RegistryDirectory = Path.Combine(work, "packs"),
    CredentialFile = Path.Combine(work, "credential.dpapi"),
    Location = new("example.readonly", "fixture-account", "samples", "root", "", "Sample files")
};
var config = Path.Combine(work, "config.json");
await File.WriteAllBytesAsync(config, JsonSerializer.SerializeToUtf8Bytes(options, json));
var privateValue = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
await options.SaveCredentialAsync(privateValue, default);
Check(options.ReadCredential() == privateValue, "DPAPI round trip");
Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(options.CredentialFile!)).Contains(privateValue), "DPAPI ciphertext");

// Build the same signed package format used by the desktop host, with a fresh publisher key and registry.
var template = ConnectorFormat.Parse<ConnectorManifest>(await File.ReadAllBytesAsync(Path.Combine(repo.FullName, "connectors/Example/connector.json")));
using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
async Task<ConnectorManifest> Sign(ConnectorManifest spec, string assemblyPath, string packagePath)
{
    var blobs = new Dictionary<string, byte[]> { [spec.Assembly] = await File.ReadAllBytesAsync(assemblyPath),
        ["LICENSE.txt"] = await File.ReadAllBytesAsync(Path.Combine(repo.FullName, "LICENSE")) };
    var manifest = spec with { PublicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()),
        Files = blobs.ToDictionary(p => p.Key, p => Convert.ToHexString(SHA256.HashData(p.Value))) };
    var payload = JsonSerializer.SerializeToUtf8Bytes(manifest, ConnectorFormat.Json);
    using var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create);
    void Write(string name, byte[] bytes) { using var stream = zip.CreateEntry(name).Open(); stream.Write(bytes); }
    Write("manifest.json", payload);
    Write("manifest.sig", signer.SignData(payload, HashAlgorithmName.SHA256));
    foreach (var p in blobs) Write(p.Key, p.Value);
    return manifest;
}
var package = Path.Combine(work, "example.cipack");
var manifest = await Sign(template, typeof(ExampleProvider).Assembly.Location, package);
Process Start(params string[] args)
{
    var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true };
    info.ArgumentList.Add(gateway);
    foreach (var arg in args) info.ArgumentList.Add(arg);
    info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certPath;
    info.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = certPassword;
    return Process.Start(info)!;
}
using (var badImport = Start("import", config, package, new string('0', 64)))
{
    await badImport.WaitForExitAsync();
    Check(badImport.ExitCode != 0, "different publisher rejected");
}
using (var goodImport = Start("import", config, package, manifest.Fingerprint))
{
    await goodImport.WaitForExitAsync();
    Check(goodImport.ExitCode == 0, "isolated signed connector import");
}
HttpClient OpenHttp(string ready) => new(new HttpClientHandler
{
    AllowAutoRedirect = false,
    ServerCertificateCustomValidationCallback = (request, presented, _, errors) =>
        request.RequestUri?.Host == "127.0.0.1" && presented?.GetCertHashString() == cert.GetCertHashString() &&
        (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
}) { BaseAddress = new Uri(ready["Gateway ready ".Length..]) };
using var host = Start("serve", config);
try
{
    var ready = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25));
    Check(ready?.StartsWith("Gateway ready https://127.0.0.1:", StringComparison.Ordinal) == true, "real HTTPS listener");
    using var http = OpenHttp(ready!);
    async Task<HttpResponseMessage> Send(string path, string? credential = null, string? range = null, string? ifMatch = null, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (credential is not null) request.Headers.Authorization = new("Bearer", credential);
        if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        request.Headers.Add("Origin", options.WebOrigin);
        return await http.SendAsync(request);
    }
    async Task Status(int expected, string path, string? credential = null, string? range = null, string? ifMatch = null)
    { using var response = await Send(path, credential, range, ifMatch); Check((int)response.StatusCode == expected, $"{path} returned {(int)response.StatusCode}, expected {expected}"); }
    var owner = Ticket();
    await Status(401, "/v1/files");
    await Status(401, "/v1/location");
    await Status(403, "/v1/location", Ticket("share", ["file"]));
    using (var locationReply = await Send("/v1/location", owner))
    {
        var meta = await locationReply.Content.ReadFromJsonAsync<JsonElement>();
        Check(locationReply.IsSuccessStatusCode && meta.GetProperty("storage").GetString()?.Length == 64 &&
            meta.GetProperty("path").ValueKind == JsonValueKind.String, "owner can resolve the configured gateway for a desktop deep link");
    }
    await Status(403, "/v1/files", Ticket(checkWorkspace: "another-workspace"));
    await Status(403, "/v1/files", Ticket(checkConnection: "another-connection"));
    await Status(403, "/v1/files", Ticket(seconds: -5));
    await Status(403, "/v1/files", Ticket(permissions: []));
    await Status(200, "/v1/files?wait=async", owner);
    var revokedWhileListing = Ticket();
    lock (tokens) revokeAfterInspection.Add(revokedWhileListing);
    await Status(403, "/v1/files?wait=async", revokedWhileListing);
    using var listed = await Send("/v1/files", owner);
    Check(listed.IsSuccessStatusCode, "owner metadata");
    Check(listed.Headers.GetValues("Access-Control-Allow-Origin").Single() == options.WebOrigin, "exact browser CORS origin");
    var listing = await listed.Content.ReadFromJsonAsync<FixtureListing>();
    var entry = listing!.Entries.Single();
    Check(listing.Capabilities is { Versions: false, Trash: false, Restore: false }, "unsigned recovery rights are not inferred on a read-only connector");
    Check(entry.Path == "welcome.txt" && entry.Id.Length == 64 && entry.Version == entry.Id, "immutable versioned file identity");
    var filePath = "/v1/content/" + entry.Id;
    var shared = Ticket("share", [entry.Id], permissions: ["view"]);
    await Status(404, "/v1/versions/" + entry.Id, owner);
    await Status(404, "/v1/trash", owner);
    await Status(403, "/v1/versions/" + entry.Id, shared);
    await Status(403, "/v1/trash", shared);
    using (var denied = await Send("/v1/restore/" + entry.Id, owner, method: HttpMethod.Post))
        Check(denied.StatusCode == HttpStatusCode.Forbidden, "owner restore disabled by default");
    using (var denied = await Send("/v1/restore/" + entry.Id, shared, method: HttpMethod.Post))
        Check(denied.StatusCode == HttpStatusCode.Forbidden, "guest restore denied");
    using (var denied = await Send(filePath, owner, method: HttpMethod.Put))
        Check(denied.StatusCode == HttpStatusCode.Forbidden, "editing is disabled by default");
    using (var guestList = await Send("/v1/files", shared))
    {
        var guest = await guestList.Content.ReadFromJsonAsync<FixtureListing>();
        Check(guest is { Name: "Shared files", Capabilities: null }, "private location name and recovery metadata withheld from guests");
    }
    await RecoveryVerification.Run(options, api.Services, owner, shared, Check);
    var editingConnection = "fixture-editing-connection";
    await EditingVerification.Run(options, editingConnection, work, template, Sign, Start, OpenHttp,
        (scope, selected, rights) => Ticket(scope, selected, checkConnection: editingConnection, permissions: rights),
        ticket => { lock (tokens) revokeAfterInspection.Add(ticket); }, Check);
    using var part = await Send(filePath, shared, "bytes=1-4");
    Check(part.StatusCode == HttpStatusCode.PartialContent && await part.Content.ReadAsStringAsync() == "ello", "shared version bytes");
    Check(part.Content.Headers.ContentRange?.ToString() == $"bytes 1-4/{entry.Size}", "range boundaries");
    Check(part.Headers.GetValues("X-CloudInlet-Version").Single() == entry.Version && part.Headers.ETag?.Tag == "\"" + entry.Version + "\"", "resumable version headers");
    await Status(404, filePath, Ticket("share", [new string('1', 64)]));
    await Status(416, filePath, owner, "bytes=9000-");
    await Status(412, filePath, owner, ifMatch: "\"changed-version\"");
    await Status(206, filePath, owner, "bytes=-1");
    lock (tokens) tokens.Remove(shared);
    await Status(403, filePath, shared);
    Volatile.Write(ref inspectUp, false);
    await Status(503, filePath, owner);
    var folderTicket = new GatewayTicket(workspace, connection, "share", ["dir"], ["view"], DateTimeOffset.UtcNow.AddMinutes(1));
    GatewayItem Item(string id, string name, bool directory = false) => new(new(id, name, 0, id, directory, null, null), null);
    var visible = GatewayInventory.Visible([Item("dir","a",true),Item("child","a/f"),Item("nested","a/deep/f"),
        Item("sibling","ab/f"),Item("different-case","A/f"),Item("unrelated","f")], folderTicket);
    Check(visible.Select(v => v.Web.Id).SequenceEqual(["dir","child","nested"]), "folder boundary and sibling exclusion");
    var privacyTicket = folderTicket with { Selection = ["one", "two", "three"] };
    var trimmed = GatewayInventory.Visible([Item("one", "private-a/selected", true), Item("sub", "private-a/selected/data.txt"),
        Item("two", "private-b/data.txt"), Item("three", "private-c/data.txt")], privacyTicket).Select(i => i.Web.Path).ToArray();
    Check(trimmed.SequenceEqual(["selected", "selected/data.txt", "data.txt", "data (2).txt"]), "private ancestor names hidden, duplicate basenames retained");
    Console.WriteLine($"PASS {assertions} assertions for signed connectors, HTTPS access boundaries, byte ranges, owner recovery, conditional editing, and idempotent file organization.");
}
finally
{
    if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
    await api.StopAsync();
    File.Delete(certPath);
}

internal sealed record FixtureListing(string Name, WebEntry[] Entries, GatewayCapabilities? Capabilities);
