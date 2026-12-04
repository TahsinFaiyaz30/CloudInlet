using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CloudInlet.Core.Connectors;
using CloudInlet.Verification;
using CloudInlet.WebGateway;

internal static class EditingVerification
{
    public static async Task Run(GatewaySettings other, string connection, string work, ConnectorManifest template,
        Func<ConnectorManifest, string, string, Task<ConnectorManifest>> sign, Func<string[], Process> start,
        Func<string, HttpClient> connect, Func<string, string[], string[], string> ticket, Action<string> revokeOnFirstCheck,
        Action<bool, string> check)
    {
        var fixture = new EditingFixture();
        var settings = new GatewaySettings
        {
            WorkspaceId = other.WorkspaceId, ConnectionId = connection, ApiOrigin = other.ApiOrigin, WebOrigin = other.WebOrigin,
            ListenOrigin = other.ListenOrigin, RegistryDirectory = Path.Combine(work, "edit-registry"), AllowEdit = true, AllowFileManagement = true,
            Location = new(fixture.Id, "edit-account", "fixtures", "root", "", "Edit fixture"),
            Options = new() { ["meetAtCommit"] = "true" }
        };
        var configuration = Path.Combine(work, "edit.json");
        await File.WriteAllBytesAsync(configuration, JsonSerializer.SerializeToUtf8Bytes(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var path = Path.Combine(work, "edit.cipack");
        var type = fixture.GetType();
        var manifest = await sign(template with { Id = fixture.Id, Name = "Concurrent editing fixture",
            Assembly = Path.GetFileName(type.Assembly.Location), EntryPoint = type.FullName!, Capabilities = fixture.Capabilities,
            Sdk = new("1.3.0", "2.0.0") }, type.Assembly.Location, path);
        using (var import = start(["import", configuration, path, manifest.Fingerprint]))
        {
            await import.WaitForExitAsync();
            check(import.ExitCode == 0, "signed conditional editing connector installed");
        }
        using var gateway = start(["serve", configuration]);
        try
        {
            var ready = await gateway.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25));
            check(ready?.StartsWith("Gateway ready https://127.0.0.1:", StringComparison.Ordinal) == true, "conditional connector running on isolated HTTPS");
            using var http = connect(ready!);
            var owner = ticket("owner", [], ["view"]);
            async Task<FixtureListing> List(string bearer)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/files");
                req.Headers.Authorization = new("Bearer", bearer);
                using var res = await http.SendAsync(req);
                res.EnsureSuccessStatusCode();
                return (await res.Content.ReadFromJsonAsync<FixtureListing>())!;
            }
            async Task<(int Status, string? Version)> Edit(string id, string bearer, string? tag, HttpContent payload)
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, "/v1/content/" + id) { Content = payload };
                req.Headers.Authorization = new("Bearer", bearer);
                if (tag is not null) req.Headers.TryAddWithoutValidation("If-Match", tag);
                using var res = await http.SendAsync(req);
                return ((int)res.StatusCode, res.Headers.ETag?.Tag);
            }
            var library = await List(owner);
            var file = library.Entries.Single(e => e.Path == "records/draft.txt");
            var folder = library.Entries.Single(e => e.Path == "records");
            var otherFile = library.Entries.Single(e => e.Path == "records-adjacent/other.txt");
            var editFolder = ticket("share", [folder.Id], ["view", "edit"]);
            var editFile = ticket("share", [file.Id], ["view", "edit"]);
            var viewOnly = ticket("share", [file.Id], ["view"]);
            string Tag(WebEntry e) => "\"" + e.Version + "\"";
            check(library.Capabilities?.Edit == true && (await List(editFolder)).Capabilities?.Edit == true &&
                (await List(viewOnly)).Capabilities?.Edit != true, "editing availability follows pack, opt-in and ticket");
            check((await Edit(file.Id, viewOnly, Tag(file), new StringContent("denied"))).Status == 403 &&
                (await Edit(otherFile.Id, editFolder, Tag(otherFile), new StringContent("denied"))).Status == 404,
                "view-only and similar-name sibling cannot write");
            check((await Edit(file.Id, owner, null, new StringContent("no header"))).Status == 428 &&
                (await Edit(file.Id, owner, "*", new StringContent("wildcard"))).Status == 412 &&
                (await Edit(file.Id, owner, "W/" + Tag(file), new StringContent("weak tag"))).Status == 412,
                "save requires exactly one strong matching version");
            check((await Edit(file.Id, owner, Tag(file), new ByteArrayContent(new byte[GatewayEdit.MaxBytes + 1]))).Status == 413 &&
                (await Edit(file.Id, owner, Tag(file), new ChunkedBytes(new byte[GatewayEdit.MaxBytes + 1]))).Status == 413,
                "declared and chunked requests obey the 1 MiB bound");
            var revoked = ticket("share", [file.Id], ["view", "edit"]);
            revokeOnFirstCheck(revoked);
            check((await Edit(file.Id, revoked, Tag(file), new StringContent("revoked"))).Status == 403,
                "guest revoked between accepting the body and committing cannot mutate");
            var writes = await Task.WhenAll(Edit(file.Id, editFolder, Tag(file), new StringContent("folder writer")),
                Edit(file.Id, editFile, Tag(file), new StringContent("file writer")));
            check(writes.Select(w => w.Status).Order().SequenceEqual([204, 412]), "two writers at the provider commit produce exactly one winning version");
            var updated = (await List(owner)).Entries.Single(e => e.Path == file.Path);
            check(updated.Version != file.Version && writes.Single(w => w.Status == 204).Version == Tag(updated), "replacement returned the new provider-bound version");
            check(!(await List(editFile)).Entries.Any() && (await List(editFolder)).Entries.Any(e => e.Id == updated.Id),
                "exact-version share expires after an edit, authorized folder follows updated member");
            using var read = new HttpRequestMessage(HttpMethod.Get, "/v1/content/" + updated.Id);
            read.Headers.Authorization = new("Bearer", owner);
            using var body = await http.SendAsync(read);
            check(await body.Content.ReadAsStringAsync() == (writes[0].Status == 204 ? "folder writer" : "file writer"), "winning writer's exact bytes kept");
            check((await Edit(updated.Id, owner, Tag(updated), new ChunkedBytes(new byte[GatewayEdit.MaxBytes]))).Status == 204,
                "owner can commit an exact-limit chunked edit");

            async Task<(int Status, int Completed)> Organize(string credential, string kind, WebEntry source, string? target, string requestId)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/organize");
                request.Headers.Authorization = new("Bearer", credential);
                request.Content = JsonContent.Create(new { operation = kind, items = new[] { source.Id }, destination = target, requestId });
                using var result = await http.SendAsync(request);
                if (!result.IsSuccessStatusCode) return ((int)result.StatusCode, 0);
                using var parsed = await JsonDocument.ParseAsync(await result.Content.ReadAsStreamAsync());
                return ((int)result.StatusCode, parsed.RootElement.GetProperty("completed").GetInt32());
            }
            var requestId = Guid.NewGuid().ToString();
            check(library.Capabilities is { Copy: true, Move: true } && (await List(editFolder)).Capabilities?.Move != true,
                "only an owner of an enabled location sees organization actions");
            check((await Organize(editFolder, "copy", otherFile, folder.Id, requestId)).Status == 403,
                "a share ticket cannot organize files");
            check(await Organize(owner, "copy", otherFile, folder.Id, requestId) == (200, 1) &&
                await Organize(owner, "copy", otherFile, folder.Id, requestId) == (200, 1),
                "the same reviewed copy returns its durable receipt without duplicating its target");
            check((await Organize(owner, "move", otherFile, null, requestId)).Status == 409,
                "an operation ID cannot be reused for another request");
            check((await Organize(owner, "copy", otherFile, folder.Id, Guid.NewGuid().ToString())).Status == 409,
                "an existing destination cannot be overwritten");
            var copied = (await List(owner)).Entries.Single(e => e.Path == "records/other.txt");
            var moveId = Guid.NewGuid().ToString();
            check(await Organize(owner, "move", copied, null, moveId) == (200, 1) &&
                await Organize(owner, "move", copied, null, moveId) == (200, 1), "a confirmed move can be replayed after its source has moved");
            var after = (await List(owner)).Entries;
            check(after.Any(e => e.Path == "other.txt") && !after.Any(e => e.Path == copied.Path) && after.Any(e => e.Path == otherFile.Path),
                "the copied file moved independently and the original is intact");
        }
        finally
        {
            if (!gateway.HasExited) { gateway.Kill(entireProcessTree: true); await gateway.WaitForExitAsync(); }
        }
    }

    private sealed class ChunkedBytes(byte[] content) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(content).AsTask();
    }
}
