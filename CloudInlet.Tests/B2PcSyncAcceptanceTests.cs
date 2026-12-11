using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudInlet.Core;
using CloudInlet.Core.B2;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows.CloudFiles;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Storage.Provider;

namespace CloudInlet.Tests;

[TestClass]
[DoNotParallelize]
public sealed class B2PcSyncAcceptanceTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod, TestCategory("LiveProvider")]
    public async Task NativePcBackupRecoversPendingUploadsPreservesNamesAndConfirmsB2Deletions()
    {
        var expectedBucket = Environment.GetEnvironmentVariable("CLOUDINLET_ACCEPTANCE_B2_BUCKET");
        if (Environment.GetEnvironmentVariable("CLOUDINLET_RUN_B2_PC_SYNC_ACCEPTANCE") != "1" || string.IsNullOrWhiteSpace(expectedBucket))
            Assert.Inconclusive("This test needs a dedicated B2 bucket and explicit PC sync acceptance.");
        var credentialPath = Environment.GetEnvironmentVariable("CLOUDINLET_ACCEPTANCE_B2_CREDENTIALS") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudBay", "Validation", "credentials.dpapi");
        var plain = ProtectedData.Unprotect(await File.ReadAllBytesAsync(credentialPath), "CloudBay.B2.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        B2Credentials credential;
        try { credential = JsonSerializer.Deserialize<B2Credentials>(plain)!; }
        finally { CryptographicOperations.ZeroMemory(plain); }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        using var inspector = new B2CloudStore();
        var account = await inspector.ConnectAsync(credential, ct);
        var bucket = (await inspector.ListBucketsAsync(ct)).Single(b => b.Name == expectedBucket);
        Assert.AreEqual(bucket.Id, account.AllowedBucketId, "The test key must be restricted to the named bucket.");
        var id = Guid.NewGuid().ToString("N");
        var prefix = (account.AllowedNamePrefix ?? "") + "CloudInletPcSyncAcceptance/" + id + "/";
        await foreach (var _ in inspector.ListAsync(bucket.Id, prefix, ct)) Assert.Fail("The generated cloud location must start empty.");
        var created = new ConcurrentDictionary<string, string>();
        var directoryName = "CloudInlet-LiveSync-" + id;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), directoryName);
        var state = Path.Combine(Path.GetTempPath(), directoryName);
        Assert.IsFalse(Directory.Exists(root) || Directory.Exists(state));
        Directory.CreateDirectory(state);
        await using var native = new WindowsPlaceholderService();
        var manifest = new SyncManifest(Path.Combine(state, "manifest.sqlite"));
        var settings = new AppSettings { RootPath = root, BucketId = bucket.Id, Prefix = prefix, FilesOnDemand = false };
        SyncSnapshot? status = null;
        var issues = new ConcurrentQueue<string>();
        SyncEngine Engine(B2CloudStore store) => new(store, native, manifest, settings, Path.Combine(state, "Recovery"),
            e => { if (e.Kind == ActivityKind.Error) issues.Enqueue(e.Message); }, s => status = s);
        async Task Pass(SyncEngine engine)
        {
            issues.Clear();
            await engine.SyncNowAsync(ct);
            Assert.AreEqual(ClientState.UpToDate, status?.State, status?.Message + " " + string.Join(" | ", issues));
        }
        async Task<CloudObject> Current(string name)
        {
            await foreach (var file in inspector.ListCurrentAsync(bucket.Id, prefix + name, ct))
                if (file.Key == prefix + name) return file;
            throw new AssertFailedException("Missing current B2 file " + name);
        }
        async Task CheckBytes(string name, byte[] expected)
        {
            using var bytes = new MemoryStream();
            await inspector.DownloadAsync(await Current(name), bytes, cancellationToken: ct);
            CollectionAssert.AreEqual(expected, bytes.ToArray(), name);
        }

        try
        {
            await native.ConnectAsync(root, directoryName, (file, offset, length, stream, token) =>
                inspector.DownloadAsync(file, stream, offset, length, cancellationToken: token), ct);
            var filePath = Path.Combine(root, "pending.txt");
            var initial = "first PC upload"u8.ToArray();
            await File.WriteAllBytesAsync(filePath, initial, ct);
            var firstTransport = new InterruptUpload(prefix, created, interruptBeforeCommit: true);
            using (var first = new B2CloudStore(firstTransport))
            {
                await first.ConnectAsync(credential, ct);
                first.ConfigureResumableUploads(state);
                await using var firstEngine = Engine(first);
                await firstEngine.SyncNowAsync(ct);
                Assert.IsTrue(firstTransport.DroppedBeforeCommit && issues.Count > 0);
                Assert.AreEqual(0, (await inspector.VersionsAsync(bucket.Id, prefix + "pending.txt", ct)).Count);
            }
            // Model the pending checkpoint left on disk by the previously released connector.
            var journal = Directory.GetFiles(Path.Combine(state, "operations"), "*.json").Single();
            var intent = JsonNode.Parse(await File.ReadAllTextAsync(journal, ct))!.AsObject();
            Assert.IsTrue(intent["RequestPending"]!.GetValue<bool>());
            intent.Remove("PendingSinceUtc"); intent.Remove("RequiresReceipt");
            await File.WriteAllTextAsync(journal, intent.ToJsonString(), ct);
            File.SetLastWriteTimeUtc(journal, DateTime.UtcNow.AddHours(-1));

            var restartedTransport = new InterruptUpload(prefix, created);
            using var restarted = new B2CloudStore(restartedTransport);
            await restarted.ConnectAsync(credential, ct);
            restarted.ConfigureResumableUploads(state);
            await using var engine = Engine(restarted);
            await Pass(engine);
            await Pass(engine);
            await CheckBytes("pending.txt", initial);
            Assert.AreEqual(1, (await inspector.VersionsAsync(bucket.Id, prefix + "pending.txt", ct)).Count);
            Assert.IsFalse(File.Exists(journal));
            Assert.IsTrue(native.IsPlaceholder(filePath));
            TestContext.WriteLine("Recovered a legacy checkpoint and confirmed one B2 version across scans.");

            var empty = Path.Combine(root, "empty.txt");
            await File.WriteAllBytesAsync(empty, [], ct);
            restartedTransport.DropNextUploadReply = true;
            await Pass(engine);
            Assert.IsTrue(restartedTransport.DroppedUploadReply);
            Assert.AreEqual(1, (await inspector.VersionsAsync(bucket.Id, prefix + "empty.txt", ct)).Count);
            await CheckBytes("empty.txt", []);
            TestContext.WriteLine("Recovered a lost acknowledgment for a committed zero-byte upload.");

            var edited = "changed on the PC while the cloud version was removed"u8.ToArray();
            await File.WriteAllBytesAsync(filePath, edited, ct);
            await restarted.HideReviewedAsync(bucket.Id, await Current("pending.txt"), ct);
            await Pass(engine);
            await CheckBytes("pending.txt", edited);
            Assert.AreEqual(0, Directory.GetFiles(root, "*conflict*").Length);
            TestContext.WriteLine("A local edit survived a cloud deletion under its original filename.");

            var localEdit = "different edit on the PC"u8.ToArray();
            var cloudEdit = "different edit in B2"u8.ToArray();
            await File.WriteAllBytesAsync(filePath, localEdit, ct);
            using (var cloudSource = new MemoryStream(cloudEdit))
                await restarted.UploadAsync(bucket.Id, prefix + "pending.txt", cloudSource, cloudEdit.Length,
                    Convert.ToHexString(SHA1.HashData(cloudEdit)).ToLowerInvariant(), DateTimeOffset.UtcNow, cancellationToken: ct);
            await Pass(engine);
            var preserved = Directory.GetFiles(root, "pending (conflict *).txt").Single();
            CollectionAssert.AreEqual(localEdit, await File.ReadAllBytesAsync(preserved, ct));
            CollectionAssert.AreEqual(cloudEdit, await File.ReadAllBytesAsync(filePath, ct));
            await CheckBytes(Path.GetFileName(preserved), localEdit);
            await CheckBytes("pending.txt", cloudEdit);
            await Pass(engine);
            Assert.AreEqual(1, (await inspector.VersionsAsync(bucket.Id, prefix + Path.GetFileName(preserved), ct)).Count);
            TestContext.WriteLine("Verified both sides of a genuine concurrent edit on disk and in B2.");

            var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;
            await Pass(engine);
            _ = await Current("folder/");
            File.Delete(filePath);
            Directory.Delete(folder);
            restartedTransport.DropNextHideReply = true;
            await Pass(engine);
            await Pass(engine);
            Assert.IsTrue(restartedTransport.DroppedHideReply);
            foreach (var name in new[] { "pending.txt", "folder/" })
            {
                await foreach (var file in inspector.ListCurrentAsync(bucket.Id, prefix + name, ct))
                    Assert.AreNotEqual(prefix + name, file.Key);
                var history = await inspector.VersionsAsync(bucket.Id, prefix + name, ct);
                Assert.AreEqual("hide", history[0].Action);
                Assert.AreEqual("upload", history[1].Action);
            }
            Assert.IsFalse(File.Exists(filePath) || Directory.Exists(folder));
            TestContext.WriteLine("Confirmed PC file and empty-folder deletions in the B2 current listing and history after two scans.");

            engine.Start();
            var observed = Directory.CreateDirectory(Path.Combine(root, "observed")).FullName;
            using var observer = new FileSystemWatcher(observed) { EnableRaisingEvents = true };
            using var watchDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            watchDeadline.CancelAfter(TimeSpan.FromMinutes(1));
            while (!native.IsPlaceholder(observed) || native.HasLocalChanges(observed)) await Task.Delay(150, watchDeadline.Token);
            var changed = "saved with the directory open"u8.ToArray();
            await File.WriteAllBytesAsync(Path.Combine(observed, "watch.txt"), changed, ct);
            while (status?.State != ClientState.UpToDate || !manifest.ReadAll().ContainsKey("observed/watch.txt"))
                await Task.Delay(150, watchDeadline.Token);
            await CheckBytes("observed/watch.txt", changed);
            Assert.IsFalse(native.HasLocalChanges(observed));
            TestContext.WriteLine("An open directory received its Explorer status and a subsequent save reached B2 automatically.");
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                var endpoint = new B2TransferEndpoint(inspector, new("b2", account.AccountId, bucket.Id, "", prefix, "PC sync acceptance"));
                foreach (var key in created.Values.Distinct())
                {
                    Assert.IsTrue(key.StartsWith(prefix, StringComparison.Ordinal));
                    foreach (var version in (await inspector.VersionsAsync(bucket.Id, key, cleanup.Token)).Reverse())
                    {
                        if (!created.ContainsKey(version.FileId)) continue;
                        await endpoint.PurgeVersionAsync(new(version.FileId, key[prefix.Length..].TrimEnd('/'), version.FileId, version.Size,
                            version.ModifiedUtc, version.Sha1, key.EndsWith('/')), cleanup.Token);
                    }
                }
                await foreach (var _ in inspector.ListAsync(bucket.Id, prefix, cleanup.Token)) Assert.Fail("Test version cleanup is incomplete.");
            }
            finally
            {
                await native.DisconnectAsync();
                if (native.RegistrationId is { } registration) StorageProviderSyncRootManager.Unregister(registration);
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(root)) Directory.Delete(root, true);
                if (Directory.Exists(state)) Directory.Delete(state, true);
            }
        }
    }

    private sealed class InterruptUpload(string prefix, ConcurrentDictionary<string, string> created, bool interruptBeforeCommit = false) :
        DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        public bool DroppedBeforeCommit { get; private set; }
        public bool DropNextUploadReply, DropNextHideReply, DroppedUploadReply, DroppedHideReply;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var upload = request.Headers.Contains("X-Bz-File-Name");
            var hide = request.RequestUri!.AbsolutePath.EndsWith("/b2_hide_file", StringComparison.Ordinal);
            if (upload && interruptBeforeCommit && !DroppedBeforeCommit)
            {
                await request.Content!.CopyToAsync(Stream.Null, token);
                DroppedBeforeCommit = true;
                throw new HttpRequestException("Interrupted test upload before the server received it.");
            }
            var response = await base.SendAsync(request, token);
            if ((!upload && !hide) || !response.IsSuccessStatusCode) return response;
            using var receipt = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var key = receipt.RootElement.GetProperty("fileName").GetString()!;
            Assert.IsTrue(key.StartsWith(prefix, StringComparison.Ordinal));
            created.TryAdd(receipt.RootElement.GetProperty("fileId").GetString()!, key);
            if (upload && DropNextUploadReply) { DropNextUploadReply = false; DroppedUploadReply = true; }
            else if (hide && DropNextHideReply) { DropNextHideReply = false; DroppedHideReply = true; }
            else return response;
            response.Dispose();
            throw new HttpRequestException("Interrupted test acknowledgment after B2 committed the request.");
        }
    }
}
