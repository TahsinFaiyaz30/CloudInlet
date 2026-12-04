using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;

namespace CloudInlet.WebGateway;

internal sealed class GatewayOrganize(GatewaySettings settings, GatewayInventory inventory)
{
    private sealed record Input(string Operation, string[] Items, string? Destination, string RequestId);
    private sealed record Step(WebOrganizeItem Item, bool Started = false, bool Done = false, string? Checkpoint = null);
    private sealed record Journal(string Signature, Step[] Steps);
    private sealed record Receipt(string Signature, int Total);
    private readonly SemaphoreSlim _writer = new(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static bool Id(string? id) => id?.Length == 64 && id.All(char.IsAsciiHexDigit);

    internal async Task Run(HttpContext http, Func<CancellationToken, Task<GatewayTicket?>> inspect, CancellationToken ct)
    {
        if (!http.Request.HasJsonContentType()) { http.Response.StatusCode = 415; return; }
        const int maxBody = 16384;
        if (http.Request.ContentLength > maxBody) { http.Response.StatusCode = 413; return; }
        var buffer = new byte[maxBody + 1];
        var count = await http.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (count > maxBody) { http.Response.StatusCode = 413; return; }
        Input? input;
        try { input = JsonSerializer.Deserialize<Input>(buffer.AsSpan(0, count), Json); }
        catch (JsonException) { http.Response.StatusCode = 400; return; }
        if (input is null || !Guid.TryParseExact(input.RequestId, "D", out var requestId) || requestId == Guid.Empty ||
            input.Operation is not ("copy" or "move") || input.Items is not { Length: > 0 and <= 128 } ||
            input.Items.Any(id => !Id(id)) || input.Items.Distinct(StringComparer.Ordinal).Count() != input.Items.Length ||
            input.Destination is not null && !Id(input.Destination))
        { http.Response.StatusCode = 400; return; }
        await _writer.WaitAsync(ct);
        try
        {
            var scope = inventory.Identity("organization", "", null, null);
            var stateDir = Path.Combine(settings.RegistryDirectory, "gateway-state", scope);
            Directory.CreateDirectory(stateDir);
            using var fileLock = new FileStream(Path.Combine(stateDir, "writer.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var path = Path.Combine(stateDir, requestId.ToString("N") + ".job");
            var entropy = Encoding.UTF8.GetBytes(scope);
            var ids = input.Items.Order(StringComparer.Ordinal).ToArray();
            var signature = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { input.Operation, ids, input.Destination })));
            var receiptPath = Path.ChangeExtension(path, ".receipt");
            if (File.Exists(receiptPath))
            {
                var receipt = ReadProtected<Receipt>(receiptPath, entropy);
                if (receipt.Signature != signature) { http.Response.StatusCode = 409; return; }
                File.Delete(path); // Recover a completed job interrupted immediately after the receipt was committed.
                await http.Response.WriteAsJsonAsync(new { status = "complete", completed = receipt.Total, total = receipt.Total, failures = Array.Empty<object>() }, ct);
                return;
            }
            var (endpoint, items, fixedPrefix) = await inventory.ReadAsync(false, ct);
            if (endpoint is not IWebOrganizeEndpoint organizer || (input.Operation == "move" ? !organizer.CanWebMove : !organizer.CanWebCopy))
            { http.Response.StatusCode = 403; return; }
            Journal job;
            if (File.Exists(path))
            {
                job = ReadProtected<Journal>(path, entropy);
                if (job.Signature != signature) { http.Response.StatusCode = 409; return; }
            }
            else
            {
                if (Directory.EnumerateFiles(stateDir, "*.job").Take(4096).Count() >= 4096) { http.Response.StatusCode = 507; return; }
                var index = items.ToDictionary(i => i.Web.Id, StringComparer.Ordinal);
                GatewayItem? destination = null;
                if (input.Destination is not null && (!index.TryGetValue(input.Destination, out destination) ||
                    !destination.Web.Directory || (!fixedPrefix && destination.Source is null))) { http.Response.StatusCode = 404; return; }
                var selected = ids.Select(id => index.GetValueOrDefault(id)).ToArray();
                if (selected.Any(i => i is null)) { http.Response.StatusCode = 404; return; }
                var folderPaths = selected.OfType<GatewayItem>().Where(i => i.Web.Directory).Select(i => i.Web.Path).ToHashSet(StringComparer.Ordinal);
                var roots = selected.OfType<GatewayItem>().Where(i => !folderPaths.Any(p => i.Web.Path.StartsWith(p + "/", StringComparison.Ordinal))).ToArray();
                var steps = new List<Step>();
                var existingPaths = items.Select(i => i.Web.Path).ToHashSet(StringComparer.Ordinal);
                var newPaths = new HashSet<string>(StringComparer.Ordinal);
                var boundary = destination is null ? null : new WebEditFolder(destination.Web.Path, destination.Source?.Id);
                foreach (var item in roots)
                {
                    if (item.Source is null) { http.Response.StatusCode = 409; return; }
                    var name = item.Web.Path[(item.Web.Path.LastIndexOf('/') + 1)..];
                    var target = boundary is null ? name : boundary.RelativePath + "/" + name;
                    if (target == item.Web.Path || target.StartsWith(item.Web.Path + "/", StringComparison.Ordinal) ||
                        existingPaths.Contains(target) || !newPaths.Add(target))
                    { http.Response.StatusCode = 409; return; }
                    var operation = input.Operation == "move" ? TransferOperation.Move : TransferOperation.Copy;
                    steps.Add(new(new(requestId.ToString("N") + "-" + steps.Count, operation, item.Source, boundary, target)));
                }
                job = new(signature, steps.ToArray());
                Save();
            }
            void Save() => WriteProtected(path, job, entropy);
            var failures = new List<object>();
            for (var i = 0; i < job.Steps.Length; i++)
            {
                var step = job.Steps[i];
                if (step.Done) continue;
                var grant = await inspect(ct);
                if (grant is null || grant.Scope != "owner") { if (grant is not null) http.Response.StatusCode = 403; return; }
                var remaining = grant.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) { http.Response.StatusCode = 403; return; }
                using var valid = CancellationTokenSource.CreateLinkedTokenSource(ct);
                valid.CancelAfter(remaining);
                try
                {
                    job.Steps[i] = step with { Started = true };
                    Save();
                    await organizer.OrganizeAsync(step.Item, step.Started, step.Checkpoint, checkpoint =>
                    {
                        if (checkpoint.Length > 16384) throw new InvalidDataException("The provider checkpoint exceeded its limit.");
                        job.Steps[i] = job.Steps[i] with { Checkpoint = checkpoint };
                        Save();
                        return Task.CompletedTask;
                    }, valid.Token);
                    job.Steps[i] = job.Steps[i] with { Done = true, Checkpoint = null };
                    Save();
                }
                catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or NotSupportedException)
                {
                    failures.Add(new { path = step.Item.Source.RelativePath, reason = e is TransferConflictException or TransferSourceChangedException ?
                        "conflict" : e is NotSupportedException ? "unsupported" : "unconfirmed" });
                    break;
                }
                finally { inventory.Invalidate(); }
            }
            var completed = job.Steps.Count(step => step.Done);
            if (completed == job.Steps.Length)
            {
                // Keep a small idempotency receipt. Completed operations no longer consume pending-job slots.
                WriteProtected(receiptPath, new Receipt(signature, completed), entropy);
                File.Delete(path);
            }
            await http.Response.WriteAsJsonAsync(new { status = completed == job.Steps.Length ? "complete" : "partial",
                completed, total = job.Steps.Length, failures }, ct);
        }
        finally { _writer.Release(); }
    }
    private static T ReadProtected<T>(string path, byte[] entropy) where T : class
    {
        var clear = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<T>(clear, Json) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static void WriteProtected<T>(string path, T value, byte[] entropy)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        byte[] cipher;
        try { cipher = ProtectedData.Protect(clear, entropy, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        { stream.Write(cipher); stream.Flush(true); }
        File.Move(temp, path, true);
    }
}
