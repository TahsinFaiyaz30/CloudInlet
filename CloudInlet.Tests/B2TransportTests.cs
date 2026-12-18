using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudInlet.Core;
using CloudInlet.Core.B2;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class B2TransportTests
{
    private static readonly byte[] Data = Encoding.UTF8.GetBytes("small file payload");
    private static readonly string DataSha = Convert.ToHexString(SHA1.HashData(Data)).ToLowerInvariant();
    private static readonly DateTimeOffset Modified = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
    private static readonly CloudObject File = new("version", "CloudInlet/data.txt", Data.Length, DataSha, Modified);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BucketNotificationsReadScopeWithGetAndConfirmRegisteredRule(bool arrayResponse)
    {
        var receiver = new Uri("https://cloud.example/events/workspace");
        var writes = 0;
        var reads = 0;
        JsonElement[] rules = [];
        HttpResponseMessage CurrentRules()
        {
            var result = new { bucketId = "bucket", eventNotificationRules = rules };
            return arrayResponse ? Json(new[] { result }) : Json(result);
        }
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            switch (Operation(request))
            {
                case "b2_authorize_account":
                    return Authorization(["listFiles", "readBucketNotifications", "writeBucketNotifications"]);
                case "b2_get_bucket_notification_rules":
                    reads++;
                    Assert.AreEqual(HttpMethod.Get, request.Method);
                    Assert.AreEqual("?bucketId=bucket", request.RequestUri!.Query);
                    Assert.IsNull(request.Content);
                    return CurrentRules();
                case "b2_set_bucket_notification_rules":
                    writes++;
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct)))
                    {
                        Assert.AreEqual("bucket", body.RootElement.GetProperty("bucketId").GetString());
                        rules = body.RootElement.GetProperty("eventNotificationRules").EnumerateArray().Select(r => r.Clone()).ToArray();
                        Assert.AreEqual("photos/", rules.Single().GetProperty("objectNamePrefix").GetString());
                    }
                    return CurrentRules();
                default:
                    throw new AssertFailedException(Operation(request));
            }
        }));
        await store.ConnectAsync(new("id", "private"));
        for (var i = 0; i < 2; i++)
            await store.EnableNotificationsAsync(new("b2", "account", "bucket", "", "photos", "Photos"),
                receiver, new string('a', 32), CancellationToken.None);
        Assert.AreEqual(2, reads);
        Assert.AreEqual(1, writes);
    }

    [TestMethod]
    [DataRow("disabled", "Backblaze Support")]
    [DataRow("foreign", "selected bucket")]
    [DataRow("unconfirmed", "did not confirm")]
    public async Task UnavailableNotificationsLeaveMetadataCheckingInPlace(string outcome, string explanation)
    {
        var writes = 0;
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            var result = Operation(request) switch
            {
                "b2_authorize_account" => Authorization(["listFiles", "readBucketNotifications", "writeBucketNotifications"]),
                "b2_get_bucket_notification_rules" when outcome == "disabled" =>
                    Json(new { code = "bad_request", message = "API not enabled" }, HttpStatusCode.BadRequest),
                "b2_get_bucket_notification_rules" => Json(new { bucketId = outcome == "foreign" ? "other" : "bucket", eventNotificationRules = Array.Empty<object>() }),
                "b2_set_bucket_notification_rules" when ++writes == 1 => Json(new { bucketId = "bucket", eventNotificationRules = Array.Empty<object>() }),
                _ => throw new AssertFailedException(Operation(request))
            };
            return Task.FromResult(result);
        }));
        await store.ConnectAsync(new("id", "private"));
        var error = await Assert.ThrowsExceptionAsync<IOException>(() =>
            store.EnableNotificationsAsync(new("b2", "account", "bucket", "", "", "Files"),
                new Uri("https://cloud.example/events/workspace"), new string('b', 32), CancellationToken.None));
        StringAssert.Contains(error.Message, explanation);
        Assert.AreEqual(outcome == "unconfirmed" ? 1 : 0, writes);
    }

    [TestMethod]
    public async Task WebKeyAcceptsStandardBucketCapabilitiesAndRequiresConsentForAParentPrefix()
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            Assert.AreEqual("b2_authorize_account", Operation(request));
            // B2 returns these capabilities together for a standard single-bucket Read and Write key.
            string[] capabilities = [
                "listAllBucketNames", "listBuckets", "readBuckets", "writeBuckets", "listFiles", "readFiles",
                "writeFiles", "deleteFiles", "shareFiles", "readBucketEncryption", "writeBucketEncryption",
                "readBucketReplications", "writeBucketReplications", "readBucketNotifications", "writeBucketNotifications",
                "readBucketLogging", "writeBucketLogging", "readBucketLifecycleRules", "writeBucketLifecycleRules"
            ];
            return Task.FromResult(Authorization(capabilities, [new { id = "bucket", name = "my-bucket" }]));
        }));
        await store.ConnectAsync(new("pc", "local-only"));
        var location = new TransferLocation("b2", "account", "bucket", "", "photos", "Photos");
        var webKey = new Dictionary<string, string> { ["keyId"] = "web", ["key"] = "secondary" };
        var mismatch = await Assert.ThrowsExceptionAsync<IOException>(() => store.ConfigureWebAsync(location, webKey, false, null, default));
        StringAssert.Contains(mismatch.Message, "prefix");
        webKey["allowParentPrefix"] = "true";
        var binding = await store.ConfigureWebAsync(location, webKey, false, null, default);
        Assert.AreEqual("photos/", binding.Settings!.Value.GetProperty("prefix").GetString());
        Assert.IsFalse(binding.Settings.Value.GetProperty("writable").GetBoolean());
        var editable = await store.ConfigureWebAsync(location, webKey, true, null, default);
        Assert.IsTrue(editable.Settings!.Value.GetProperty("writable").GetBoolean());
    }

    [TestMethod]
    [DataRow("writeKeys")]
    [DataRow("unrecognizedCapability")]
    public async Task WebKeyIdentifiesUnsupportedPermissions(string capability)
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            Assert.AreEqual("b2_authorize_account", Operation(request));
            return Task.FromResult(Authorization(["listFiles", "readFiles", capability], [new { id = "bucket", name = "my-bucket" }]));
        }));
        await store.ConnectAsync(new("desktop-id", "desktop-secret"));
        var fields = new Dictionary<string, string> { ["keyId"] = "web-id", ["key"] = "web-secret" };
        var error = await Assert.ThrowsExceptionAsync<IOException>(() =>
            store.ConfigureWebAsync(new("b2", "account", "bucket", "", "", "Files"), fields, false, null, default));
        StringAssert.Contains(error.Message, capability);
    }

    [TestMethod]
    public async Task WebSetupWithKeyIssuanceDelegatesOnlyTheSelectedFolderAndFileOperations()
    {
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization(["listFiles", "writeKeys"]);
            Assert.AreEqual("b2_create_key", Operation(request));
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            var body = payload.RootElement;
            Assert.AreEqual("bucket", body.GetProperty("bucketIds").EnumerateArray().Single().GetString());
            Assert.AreEqual("photos/", body.GetProperty("namePrefix").GetString());
            CollectionAssert.AreEquivalent(new[] { "listFiles", "readFiles", "writeFiles", "deleteFiles" },
                body.GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()).ToArray());
            return Json(new { applicationKeyId = "web-id", applicationKey = "issued-secret" });
        }));
        await store.ConnectAsync(new("desktop-id", "desktop-secret"));
        Assert.IsTrue(store.SetupAdvice.CredentialsOptional);
        var binding = await store.ConfigureWebAsync(new("b2", "account", "bucket", "", "photos", "Photos"),
            new Dictionary<string, string>(), true, null, default);
        var settings = binding.Settings!.Value;
        Assert.AreEqual("web-id", settings.GetProperty("keyId").GetString());
        Assert.AreEqual("issued-secret", settings.GetProperty("key").GetString());
        Assert.IsFalse(settings.ToString().Contains("desktop-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task WebSetupCannotDelegateTheParentOfAFilenamePrefix()
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            Assert.AreEqual("b2_authorize_account", Operation(request));
            return Task.FromResult(Authorization(["listFiles", "writeKeys"], prefix: "photos/private-"));
        }));
        await store.ConnectAsync(new("id", "private"));
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(() =>
            store.ConfigureWebAsync(new("b2", "account", "bucket", "", "photos", "Photos"),
                new Dictionary<string, string>(), false, null, CancellationToken.None));
    }

    [TestMethod]
    public async Task StalledMetadataHeadersRetryWithoutExposingRequestSecrets()
    {
        var attempts = 0;
        var stalledRequestCancelled = false;
        // Build the successful fixture before starting the request deadline. A 60 ms deadline
        // also measured cold JSON serializer/JIT work on hosted runners and could time out the
        // healthy retry. Keep a real deadline and exact retry count, with room for CI scheduling.
        using var successfulResponse = Authorization();
        using var store = new B2CloudStore(new FakeHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    stalledRequestCancelled = true;
                    throw;
                }
            }
            return successfulResponse;
        }), metadataTimeout: TimeSpan.FromSeconds(1));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var account = await store.ConnectAsync(new("id", "private"), guard.Token);
        Assert.AreEqual("account", account.AccountId);
        Assert.IsTrue(stalledRequestCancelled, "The transport deadline must cancel the stalled request before retrying.");
        Assert.IsFalse(guard.IsCancellationRequested, "A request timeout must not cancel the caller's operation.");
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public async Task StalledMetadataBodyIsDisposedAndRetried()
    {
        var attempts = 0;
        var stalled = new StalledReadStream([]);
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            if (Operation(request) == "b2_authorize_account") return Task.FromResult(Authorization());
            Assert.AreEqual("b2_list_buckets", Operation(request));
            return Task.FromResult(++attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stalled) }
                : Json(new { buckets = new[] { new { bucketId = "bucket", bucketName = "backup" } } }));
        }), metadataTimeout: TimeSpan.FromMilliseconds(60));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        Assert.AreEqual("backup", (await store.ListBucketsAsync(guard.Token)).Single().Name);
        Assert.AreEqual(2, attempts);
        Assert.IsTrue(stalled.Disposed, "A timed-out response must release its stream and connection.");
    }

    [TestMethod]
    public async Task DownloadInactivityResumesConfirmedBytesWithoutDuplicatingDestinationPrefix()
    {
        var attempts = 0;
        var stalled = new StalledReadStream(Data[..5]);
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            if (Operation(request) == "b2_authorize_account") return Task.FromResult(Authorization());
            if (++attempts > 1)
            {
                Assert.AreEqual($"bytes=5-{Data.Length - 1}", request.Headers.Range?.ToString());
                return Task.FromResult(Download(Data[5..], new ContentRangeHeaderValue(5, Data.Length - 1, Data.Length)));
            }
            var response = Download(Data);
            response.Content = new StreamContent(stalled);
            response.Content.Headers.ContentLength = Data.Length;
            return Task.FromResult(response);
        }), transferInactivityTimeout: TimeSpan.FromMilliseconds(60));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        using var output = new MemoryStream();
        output.WriteByte(77);
        await store.DownloadAsync(File, output, cancellationToken: guard.Token);
        CollectionAssert.AreEqual(new byte[] { 77 }.Concat(Data).ToArray(), output.ToArray());
        Assert.AreEqual(2, attempts);
        Assert.IsTrue(stalled.Disposed);
    }

    [TestMethod]
    public async Task UploadInactivityConfirmsStoredReceiptWithoutReplayingCompleteSource()
    {
        var attempts = 0;
        var targets = 0;
        object? receipt = null;
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            if (Operation(request) == "b2_get_upload_url") return UploadTarget("timeout-" + ++targets);
            if (Operation(request) == "b2_list_file_versions") return Json(new
                { files = new[] { receipt }, nextFileName = (string?)null, nextFileId = (string?)null });
            if (Operation(request) == "b2_get_file_info") return Json(receipt!);
            CollectionAssert.AreEqual(Data, await request.Content!.ReadAsByteArrayAsync(ct));
            receipt = new { accountId = "account", bucketId = "bucket", fileId = File.FileId, fileName = File.Key,
                contentLength = Data.Length, contentSha1 = DataSha, action = "upload", uploadTimestamp = 0,
                fileInfo = new Dictionary<string, string>
                {
                    ["cloudbay_upload_id"] = request.Headers.GetValues("X-Bz-Info-cloudbay_upload_id").Single(),
                    ["cloudbay_source_id"] = request.Headers.GetValues("X-Bz-Info-cloudbay_source_id").Single(),
                    ["src_last_modified_millis"] = Modified.ToUnixTimeMilliseconds().ToString()
                } };
            if (++attempts == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ObjectResponse(File.Key);
        }), transferInactivityTimeout: TimeSpan.FromMilliseconds(60));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        using var source = new MemoryStream(Data);
        await store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified, cancellationToken: guard.Token);
        Assert.AreEqual(1, attempts, "A fully sent upload must not be replayed after losing the response.");
        Assert.AreEqual(1, targets, "A recovered receipt completes this operation without obtaining another upload target.");
        Assert.IsTrue(source.CanRead);
    }

    [TestMethod]
    public async Task StalledUploadSocketWriteIsCancelledBeforeRetry()
    {
        var attempts = 0;
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            if (Operation(request) == "b2_get_upload_url") return UploadTarget("write-" + attempts);
            if (++attempts == 1)
            {
                using var blockedSocket = new StalledWriteStream();
                await request.Content!.CopyToAsync(blockedSocket, ct);
            }
            else CollectionAssert.AreEqual(Data, await request.Content!.ReadAsByteArrayAsync(ct));
            return ObjectResponse(File.Key);
        }), transferInactivityTimeout: TimeSpan.FromMilliseconds(60));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        using var source = new MemoryStream(Data);
        await store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified, cancellationToken: guard.Token);
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public async Task StalledUploadErrorBodyCannotHoldWorkerForever()
    {
        var attempts = 0;
        var stalled = new StalledReadStream([]);
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            if (Operation(request) == "b2_get_upload_url") return UploadTarget("error-" + attempts);
            await request.Content!.CopyToAsync(Stream.Null, ct);
            return ++attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StreamContent(stalled) }
                : ObjectResponse(File.Key);
        }), metadataTimeout: TimeSpan.FromMilliseconds(60));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        using var source = new MemoryStream(Data);
        await store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified, cancellationToken: guard.Token);
        Assert.AreEqual(2, attempts);
        Assert.IsTrue(stalled.Disposed);
    }

    [TestMethod]
    public async Task DeliberateBandwidthCapCanExceedTransferInactivityTimeout()
    {
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            if (Operation(request) == "b2_get_upload_url") return UploadTarget("capped");
            using var received = new MemoryStream();
            await request.Content!.CopyToAsync(received, ct);
            CollectionAssert.AreEqual(Data, received.ToArray());
            return ObjectResponse(File.Key);
        }), metadataTimeout: TimeSpan.FromMilliseconds(100), transferInactivityTimeout: TimeSpan.FromMilliseconds(60));
        store.Configure(20, 0, 1);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        using var source = new MemoryStream(Data);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified, cancellationToken: guard.Token);
        Assert.IsTrue(elapsed.Elapsed > TimeSpan.FromMilliseconds(300), "The test must exercise an intentional delay longer than the timeout.");
    }

    [TestMethod]
    public async Task DeliberateDownloadCapCanExceedReadInactivityTimeout()
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
            Task.FromResult(Operation(request) == "b2_authorize_account" ? Authorization() : Download(Data))),
            transferInactivityTimeout: TimeSpan.FromMilliseconds(60));
        store.Configure(0, 20, 1);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.ConnectAsync(new("id", "private"), guard.Token);
        using var output = new MemoryStream();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await store.DownloadAsync(File, output, cancellationToken: guard.Token);
        CollectionAssert.AreEqual(Data, output.ToArray());
        Assert.IsTrue(elapsed.Elapsed > TimeSpan.FromMilliseconds(300));
    }

    [TestMethod]
    public async Task CallerCancellationIsNotRetriedAsNetworkTimeout()
    {
        var attempts = 0;
        using var store = new B2CloudStore(new FakeHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref attempts);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Authorization();
        }), metadataTimeout: TimeSpan.FromSeconds(1));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
        try
        {
            await store.ConnectAsync(new("id", "private"), cancellation.Token);
            Assert.Fail("A cancelled operation must not report success.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task SequentialSmallFilesReuseUploadEndpointAndKeepSourceOpen()
    {
        var targets = 0;
        var files = 0;
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            if (Operation(r) == "b2_get_upload_url") { targets++; return UploadTarget("shared"); }
            Assert.AreEqual("https://upload.invalid/shared", r.RequestUri!.AbsoluteUri);
            Assert.IsFalse(r.Headers.ExpectContinue ?? false);
            Assert.IsFalse(r.Headers.ConnectionClose ?? false);
            Assert.AreEqual(Data.Length, r.Content!.Headers.ContentLength);
            Assert.AreEqual("CloudInlet/hello%20%CE%B1%23.txt", r.Headers.GetValues("X-Bz-File-Name").Single());
            Assert.AreEqual(DataSha, r.Headers.GetValues("X-Bz-Content-Sha1").Single());
            Assert.AreEqual(Modified.ToUnixTimeMilliseconds().ToString(), r.Headers.GetValues("X-Bz-Info-src_last_modified_millis").Single());
            CollectionAssert.AreEqual(Data, await r.Content.ReadAsByteArrayAsync(ct));
            files++;
            return ObjectResponse("CloudInlet/hello α#.txt");
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new MemoryStream(Data);
        for (var i = 0; i < 3; i++)
        {
            source.Position = 0;
            await store.UploadAsync("bucket", "CloudInlet/hello α#.txt", source, Data.Length, DataSha, Modified);
            Assert.IsTrue(source.CanRead);
        }
        Assert.AreEqual(1, targets);
        Assert.AreEqual(3, files);
    }

    [TestMethod]
    public async Task ParallelFilesNeverShareAnActiveUploadToken()
    {
        var targets = 0;
        var activeTokens = new ConcurrentDictionary<string, bool>();
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            if (Operation(r) == "b2_get_upload_url") return UploadTarget("target" + Interlocked.Increment(ref targets));
            var target = r.RequestUri!.AbsoluteUri;
            Assert.IsTrue(activeTokens.TryAdd(target, true), "An upload URL is concurrently in use.");
            try
            {
                await r.Content!.CopyToAsync(Stream.Null, ct);
                await Task.Delay(30, ct);
                return ObjectResponse(Uri.UnescapeDataString(r.Headers.GetValues("X-Bz-File-Name").Single()));
            }
            finally { activeTokens.TryRemove(target, out _); }
        }));
        store.Configure(0, 0, 3);
        await store.ConnectAsync(new("id", "private"));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            using var source = new MemoryStream(Data);
            await store.UploadAsync("bucket", $"CloudInlet/{i}.txt", source, Data.Length, DataSha, Modified);
        }));
        Assert.AreEqual(3, targets, "Workers should keep reusing their exclusive endpoints.");
    }

    [TestMethod]
    public async Task EmptyDirectoryMarkerPreservesTrailingSlashAndCanBeHidden()
    {
        const string key = "CloudInlet/empty-folder/";
        const string sha = "da39a3ee5e6b4b0d3255bfef95601890afd80709";
        var hidden = false;
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            switch (Operation(r))
            {
                case "b2_authorize_account": return Authorization();
                case "b2_get_upload_url": return UploadTarget("empty");
                case "b2_hide_file":
                    using (var body = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct)))
                        Assert.AreEqual(key, body.RootElement.GetProperty("fileName").GetString());
                    hidden = true;
                    return Json(new { fileId = "hide", fileName = key, contentLength = 0, contentSha1 = (string?)null, action = "hide", uploadTimestamp = 0 });
                case "b2_list_file_versions":
                    return Json(new { files = new[] { new { fileId = hidden ? "hide" : "empty", fileName = key, contentLength = 0, contentSha1 = hidden ? null : sha, action = hidden ? "hide" : "upload", uploadTimestamp = 0 } }, nextFileName = (string?)null, nextFileId = (string?)null });
            }
            Assert.AreEqual(key, r.Headers.GetValues("X-Bz-File-Name").Single());
            Assert.AreEqual(0L, r.Content!.Headers.ContentLength);
            Assert.AreEqual(sha, r.Headers.GetValues("X-Bz-Content-Sha1").Single());
            await r.Content.CopyToAsync(Stream.Null, ct);
            return Json(new { fileId = "empty", fileName = key, contentLength = 0, contentSha1 = sha, action = "upload", uploadTimestamp = 0 });
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new MemoryStream();
        var uploaded = await store.UploadAsync("bucket", key, source, 0, sha, Modified);
        Assert.AreEqual(key, uploaded.Key);
        await foreach (var file in store.ListAsync("bucket", "CloudInlet/")) Assert.AreEqual(key, file.Key);
        await store.HideAsync("bucket", key);
        await foreach (var file in store.ListAsync("bucket", "CloudInlet/")) Assert.AreEqual("hide", file.Action);
    }

    [TestMethod]
    public async Task RejectedUploadIsDrainedBeforeNewTargetAndRetryReplaysWholeSource()
    {
        var targets = 0;
        var uploads = 0;
        var errorBody = new TrackingStream(Encoding.UTF8.GetBytes("{\"code\":\"service_unavailable\",\"message\":\"private token\"}"));
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            if (Operation(r) == "b2_get_upload_url")
            {
                if (targets > 0) Assert.IsTrue(errorBody.AtEnd, "The rejected response was not drained.");
                return UploadTarget("target" + ++targets);
            }
            CollectionAssert.AreEqual(Data, await r.Content!.ReadAsByteArrayAsync(ct));
            if (++uploads == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StreamContent(errorBody) };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
                return response;
            }
            return ObjectResponse(File.Key);
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new MemoryStream(Data);
        await store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified);
        Assert.AreEqual(2, targets);
        Assert.AreEqual(2, uploads);
    }

    [DataTestMethod]
    [DataRow("key")]
    [DataRow("action")]
    [DataRow("bucket")]
    public async Task SmallUploadRejectsAnAcknowledgmentForAnotherObjectIdentity(string mismatch)
    {
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            if (Operation(request) == "b2_get_upload_url") return UploadTarget("identity");
            CollectionAssert.AreEqual(Data, await request.Content!.ReadAsByteArrayAsync(ct));
            return Json(new
            {
                fileId = "version", fileName = mismatch == "key" ? "CloudInlet/another.bin" : File.Key,
                bucketId = mismatch == "bucket" ? "another-bucket" : "bucket",
                contentLength = Data.Length, contentSha1 = DataSha,
                action = mismatch == "action" ? "copy" : "upload", uploadTimestamp = 0
            });
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new MemoryStream(Data);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified));
    }

    [TestMethod]
    public async Task RestrictedKeysExposeKnownBucketsWithoutListBucketsPermission()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            calls++;
            return Task.FromResult(Authorization(["listFiles", "readFiles", "writeFiles"],
                [new { id = "bucket", name = "Backup" }, new { id = "second", name = "Shared" }], "CloudInlet/"));
        }));
        var account = await store.ConnectAsync(new("id", "private"));
        Assert.IsNull(account.AllowedBucketId, "A multi-bucket key must not be treated as a single-bucket key.");
        Assert.AreEqual(2, (await store.ListBucketsAsync()).Count);
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(async () =>
        {
            await foreach (var _ in store.ListAsync("other", "CloudInlet/")) { }
        });
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(async () =>
        {
            await foreach (var _ in store.ListAsync("bucket", "Forbidden/")) { }
        });
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task PaginatedHistoricalListingKeepsDeletionMarkerAndSkipsOlderVersions()
    {
        var page = 0;
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            Assert.AreEqual("b2_list_file_versions", Operation(r));
            using var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            if (page++ == 0)
                return Json(new
                {
                    files = new[] { Object("CloudInlet/a.txt", "hide", "deleted"), Object("CloudInlet/a.txt", "upload", "old") },
                    nextFileName = "CloudInlet/a.txt", nextFileId = "older"
                });
            Assert.AreEqual("CloudInlet/a.txt", payload.RootElement.GetProperty("startFileName").GetString());
            Assert.AreEqual("older", payload.RootElement.GetProperty("startFileId").GetString());
            return Json(new
            {
                files = new[] { Object("CloudInlet/a.txt", "upload", "older"), Object("CloudInlet/b.txt", "start", "unfinished"), Object("CloudInlet/b.txt", "upload", "complete") },
                nextFileName = (string?)null, nextFileId = (string?)null
            });
        }));
        await store.ConnectAsync(new("id", "private"));
        var files = new List<CloudObject>();
        await foreach (var file in store.ListAsync("bucket", "CloudInlet/")) files.Add(file);
        Assert.AreEqual(2, files.Count);
        Assert.AreEqual("hide", files[0].Action);
        Assert.AreEqual("complete", files[1].FileId);
        Assert.AreEqual(Modified, files[1].ModifiedUtc);
    }

    [TestMethod]
    public async Task CurrentListingUsesNamesEndpointAndPaginatesNestedUploadsWithoutHistory()
    {
        var pages = 0;
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            Assert.AreEqual("b2_list_file_names", Operation(request), "Current sync must not walk retained versions.");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement;
            Assert.AreEqual("bucket", root.GetProperty("bucketId").GetString());
            Assert.AreEqual("CloudInlet/", root.GetProperty("prefix").GetString());
            Assert.AreEqual(2, root.GetProperty("maxFileCount").GetInt32());
            Assert.IsFalse(root.TryGetProperty("delimiter", out _), "Nested files must be included in the same complete snapshot.");
            Assert.IsFalse(root.TryGetProperty("startFileId", out _));
            if (++pages == 1)
            {
                Assert.AreEqual(JsonValueKind.Null, root.GetProperty("startFileName").ValueKind);
                return Json(new { files = new[] { Object("CloudInlet/a.txt", id: "a"), Object("CloudInlet/folder/α.txt", id: "unicode") }, nextFileName = "CloudInlet/next" });
            }
            Assert.AreEqual("CloudInlet/next", root.GetProperty("startFileName").GetString());
            return Json(new { files = new[] { new { fileId = "folder", fileName = "CloudInlet/next-empty/", contentLength = 0, contentSha1 = "da39a3ee5e6b4b0d3255bfef95601890afd80709", action = "upload", uploadTimestamp = 0 } }, nextFileName = (string?)null });
        }));
        store.ListPageSize = 2;
        await store.ConnectAsync(new("id", "private"));
        var files = await CurrentFiles(store);
        CollectionAssert.AreEqual(new[] { "a", "unicode", "folder" }, files.Select(f => f.FileId).ToArray());
        Assert.AreEqual(0L, files[2].Size);
        Assert.AreEqual(2, pages);
    }

    [TestMethod]
    public async Task CurrentListingOmitsHiddenNameWhileHistoricalListingStillReturnsItsMarker()
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) => Task.FromResult(Operation(request) switch
        {
            "b2_authorize_account" => Authorization(),
            "b2_list_file_names" => Json(new { files = new[] { Object("CloudInlet/visible.txt") }, nextFileName = (string?)null }),
            "b2_list_file_versions" => Json(new { files = new[] { Object("CloudInlet/hidden.txt", "hide", "hidden"), Object("CloudInlet/hidden.txt", id: "older"), Object("CloudInlet/visible.txt") }, nextFileName = (string?)null, nextFileId = (string?)null }),
            _ => throw new AssertFailedException("Unexpected operation.")
        })));
        await store.ConnectAsync(new("id", "private"));
        Assert.AreEqual("CloudInlet/visible.txt", (await CurrentFiles(store)).Single().Key);
        var history = new List<CloudObject>();
        await foreach (var file in store.ListAsync("bucket", "CloudInlet/")) history.Add(file);
        Assert.AreEqual(2, history.Count);
        Assert.AreEqual("hide", history[0].Action);
        Assert.AreEqual("hidden", history[0].FileId);
    }

    [DataTestMethod]
    [DataRow("ordinary")]
    [DataRow("delayed-trash")]
    [DataRow("pause-resume")]
    [DataRow("stop")]
    [DataRow("restricted")]
    [DataRow("missing-checksum")]
    [DataRow("new-version")]
    [DataRow("invalid-receipt")]
    [DataRow("older-versions")]
    [DataRow("older-invalid")]
    [DataRow("older-lost-ack")]
    [DataRow("no-permission")]
    [DataRow("existing-hide")]
    [DataRow("interrupted")]
    [DataRow("concurrent-upload")]
    [DataRow("permanent")]
    public async Task SyncedDeletionUsesAnImmutableB2TrashCopyWithoutTransferringBytes(string scenario)
    {
        var scope = scenario == "restricted" ? "CloudInlet/" : "";
        var purged = false;
        var lookup = 0;
        var trash = "CloudInlet/.cloudinlet/trash/v1/" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("cloudinlet-trash-v1\n" + File.Key + "\n" + File.FileId))).ToLowerInvariant();
        var olderTrash = "CloudInlet/.cloudinlet/trash/v1/" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("cloudinlet-trash-v1\n" + File.Key + "\nolder"))).ToLowerInvariant();
        var archived = false;
        var olderRemoved = false;
        var historyMetadata = new Dictionary<string,string>();
        object Archive() => new {
            fileName = olderTrash, fileId = "history-copy", bucketId = "bucket",
            contentLength = Data.Length, action = "upload", uploadTimestamp = Modified.ToUnixTimeMilliseconds(),
            contentSha1 = DataSha, fileInfo = historyMetadata
        };
        var copied = false;
        var interrupted = false;
        var hidden = false;
        var deleted = false;
        var metadata = new Dictionary<string,string>();
        object Version(bool receipt = false, string? id = null) => new {
            fileName = receipt ? trash : File.Key, fileId = id ?? (receipt ? "trash-copy" : File.FileId), bucketId = "bucket",
            contentLength = Data.Length, action = "upload", uploadTimestamp = Modified.ToUnixTimeMilliseconds(),
            contentSha1 = scenario == "missing-checksum" ? "none" : DataSha,
            fileInfo = receipt ? metadata : new Dictionary<string,string>()
        };
        HttpResponseMessage Page(params object[] files) => Json(new { files, nextFileName = (string?)null, nextFileId = (string?)null });
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            var method = Operation(request);
            if (method == "b2_authorize_account") return Authorization(scenario == "no-permission" ? ["readFiles", "listFiles", "writeFiles"] : ["readFiles", "listFiles", "writeFiles", "deleteFiles"],
                [new { id = "bucket", name = "my-bucket" }], prefix: scope);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            var q = body.RootElement;
            if (method is "b2_list_file_names" or "b2_list_file_versions" && q.GetProperty("prefix").GetString() == olderTrash)
            {
                if (scenario == "older-invalid") historyMetadata.Remove("cloudinlet_trash_path");
                return archived ? Page(Archive()) : Page();
            }
            switch (method)
            {
                case "b2_list_file_names":
                    if (q.GetProperty("prefix").GetString() == ".cloudinlet/trash/v1/")
                    {
                        Assert.AreNotEqual("restricted", scenario);
                        return Page();
                    }
                    if (q.GetProperty("prefix").GetString() == "CloudInlet/.cloudinlet/trash/v1/")
                    {
                        Assert.IsTrue(copied);
                        return Page(Version(true));
                    }
                    if (q.GetProperty("prefix").GetString() == trash)
                    {
                        Assert.IsTrue(copied);
                        if (scenario == "invalid-receipt") metadata.Remove("cloudinlet_trash_path");
                        return Page(Version(true));
                    }
                    return hidden || deleted ? Page() : Page(Version());
                case "b2_list_file_versions":
                    if (q.GetProperty("prefix").GetString() == trash)
                        return copied && !purged && (scenario != "delayed-trash" || ++lookup > 1) ? Page(Version(true)) : Page();
                    if (scenario == "existing-hide")
                        return Page(Version(), new { fileName = File.Key, fileId = "prior-hide", action = "hide" });
                    if ((scenario.StartsWith("older-") || scenario == "concurrent-upload") && !olderRemoved)
                        return Page(Version(id: archived && scenario == "concurrent-upload" ? "newer" : null), Version(id: "older"));
                    return Page(Version(id: scenario == "new-version" ? "newer" : null));
                case "b2_get_file_info":
                    var fileId = q.GetProperty("fileId").GetString();
                    return Json(fileId == "history-copy" ? Archive() : Version(fileId == "trash-copy", fileId));
                case "b2_copy_file":
                    if (q.GetProperty("sourceFileId").GetString() == "older")
                    {
                        Assert.IsTrue(copied && !archived && !deleted);
                        Assert.AreEqual(olderTrash, q.GetProperty("fileName").GetString());
                        historyMetadata = q.GetProperty("fileInfo").Deserialize<Dictionary<string,string>>()!;
                        Assert.AreEqual("older", historyMetadata["cloudbay_source_id"]);
                        archived = true;
                        return Json(Archive());
                    }
                    Assert.IsFalse(copied);
                    Assert.AreEqual(File.FileId, q.GetProperty("sourceFileId").GetString());
                    Assert.AreEqual(trash, q.GetProperty("fileName").GetString());
                    metadata = q.GetProperty("fileInfo").Deserialize<Dictionary<string,string>>()!;
                    Assert.AreEqual("Q2xvdWRJbmxldC9kYXRhLnR4dA", metadata["cloudinlet_trash_path"]);
                    copied = true;
                    if (scenario == "delayed-trash") throw new HttpRequestException("Lost acknowledgment");
                    return Json(Version(true));
                case "b2_delete_file_version":
                    if (q.GetProperty("fileName").GetString() == trash)
                    {
                        Assert.AreEqual("trash-copy", q.GetProperty("fileId").GetString());
                        Assert.IsFalse(purged);
                        purged = true;
                        return Json(q);
                    }
                    if (q.GetProperty("fileId").GetString() == "older")
                    {
                        Assert.IsTrue(archived && !olderRemoved && !deleted);
                        Assert.AreEqual(File.Key, q.GetProperty("fileName").GetString());
                        olderRemoved = true;
                        if (scenario == "older-lost-ack") throw new HttpRequestException("Committed before disconnect.");
                        return Json(q);
                    }
                    if (scenario == "interrupted" && !interrupted)
                    {
                        interrupted = true;
                        throw new HttpRequestException("Offline before the final removal request.");
                    }
                    Assert.AreEqual(File.FileId, q.GetProperty("fileId").GetString());
                    Assert.AreEqual(File.Key, q.GetProperty("fileName").GetString());
                    Assert.AreEqual(scenario != "permanent", copied);
                    deleted = true;
                    return Json(q);
                case "b2_hide_file":
                    Assert.IsTrue(copied);
                    hidden = true;
                    return Json(new { fileName = File.Key, bucketId = "bucket", action = "hide", fileId = "marker" });
                default: throw new AssertFailedException("A cloud Trash move must not transfer content through Windows. " + method);
            }
        }));
        await store.ConnectBackupAsync(new("id", "key"), "my-bucket", "CloudInlet/", default);
        var progress = new DeletionLog();
        if (scenario is "pause-resume" or "stop")
        {
            using var control = new CloudOperationControl(default);
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sink = new ControlledProgress<CloudDeletionProgress>(control, value =>
            {
                if (value.Stage == CloudDeletionStage.RemovingOriginal)
                {
                    control.TogglePause();
                    paused.TrySetResult();
                }
            });
            var job = store.DeleteReviewedAsync("bucket", File, false, sink, control.Token);
            await Task.WhenAny(paused.Task, job).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(copied && control.IsPaused);
            Assert.IsFalse(job.IsCompleted || deleted || hidden);
            if (scenario == "stop")
            {
                control.Cancel();
                try { await job; Assert.Fail("Stop did not cancel the removal."); }
                catch (OperationCanceledException) when (control.IsStopping) { }
                Assert.IsFalse(deleted || hidden);
            }
            else
            {
                control.TogglePause();
                await job;
                Assert.IsTrue(deleted);
            }
            return;
        }
        if (scenario == "permanent")
        {
            await store.DeleteReviewedAsync("bucket", File, true, progress, default);
            Assert.AreEqual(1, progress.Last().VersionsDeleted);
            Assert.AreEqual(1, progress.Last().TotalVersions);
        }
        else if (scenario is "new-version" or "invalid-receipt" or "concurrent-upload" or "older-invalid" or "no-permission")
            await Assert.ThrowsExceptionAsync<IOException>(() => store.HideReviewedAsync("bucket", File, default));
        else
        {
            if (scenario is "interrupted" or "older-lost-ack")
                await Assert.ThrowsExceptionAsync<HttpRequestException>(() => store.HideReviewedAsync("bucket", File, default));
            await store.DeleteReviewedAsync("bucket", File, false, progress, default);
            if (scenario == "delayed-trash")
                Assert.IsTrue(progress.RemoveAll(p => p.Stage == CloudDeletionStage.AwaitingConfirmation) == 1);
            if (scenario == "older-versions")
                CollectionAssert.AreEqual(new[] { CloudDeletionStage.Checking, CloudDeletionStage.CopyingToTrash,
                    CloudDeletionStage.VerifyingTrash, CloudDeletionStage.RemovingOriginal, CloudDeletionStage.CopyingToTrash,
                    CloudDeletionStage.VerifyingTrash, CloudDeletionStage.RemovingOriginal }, progress.Select(p => p.Stage).ToArray());
            else CollectionAssert.AreEqual(new[] { CloudDeletionStage.Checking, CloudDeletionStage.CopyingToTrash,
                CloudDeletionStage.VerifyingTrash, CloudDeletionStage.RemovingOriginal }, progress.Select(p => p.Stage).ToArray());
            Assert.AreEqual(File.Size, progress.Last().BytesCopied);
        }
        Assert.AreEqual(scenario is not ("permanent" or "no-permission"), copied);
        Assert.IsFalse(hidden);
        Assert.AreEqual(scenario is "older-versions" or "older-lost-ack", olderRemoved);
        Assert.AreEqual(scenario is "ordinary" or "delayed-trash" or "restricted" or "missing-checksum" or "permanent" or "interrupted" or "older-versions" or "older-lost-ack" or "existing-hide", deleted);
        Assert.IsTrue(ConnectorPaths.IsExcluded(trash, Array.Empty<string>()));
        if (copied)
        {
            var found = new List<(string Path, CloudObject File)>();
            await foreach (var row in ((ICloudStore)store).ListTrashAsync("bucket", "CloudInlet/")!) found.Add(row);
            Assert.AreEqual(scenario == "invalid-receipt" ? 0 : 1, found.Count);
            if (found.Count != 0)
            {
                Assert.AreEqual("data.txt", found[0].Path);
                Assert.AreEqual("trash-copy", found[0].File.FileId);
                Assert.AreEqual(File.FileId, found[0].File.TrashOrigin?.Version);
                if (scenario is "ordinary" or "restricted")
                {
                    var target = found[0].File with { IsTrashPlaceholder = true };
                    Task Purge(CloudObject value) => store.PurgeTrashItemAsync("bucket", "CloudInlet/", value, default);
                    await Assert.ThrowsExceptionAsync<IOException>(() => Purge(target with { FileId = "changed" }));
                    await Assert.ThrowsExceptionAsync<IOException>(() => Purge(target with { Key = File.Key }));
                    Assert.IsFalse(purged);
                    await Purge(target);
                    Assert.IsTrue(purged);
                    await Purge(target);
                }
            }
            Assert.IsNull(store.ListTrashAsync("other", "CloudInlet/"));
        }
    }

    [DataTestMethod]
    [DataRow("lost-ack", true)]
    [DataRow("visible-after-hide", false)]
    [DataRow("incomplete-current-listing", false)]
    public async Task ReviewedHideRequiresACompleteExactLookupOfTheCurrentName(string scenario, bool completed)
    {
        var posts = 0;
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            switch (Operation(request))
            {
                case "b2_authorize_account": return Task.FromResult(Authorization());
                case "b2_hide_file":
                    posts++;
                    if (scenario == "lost-ack") throw new HttpRequestException("Generated lost response.");
                    return Task.FromResult(Json(new { fileId = "marker", fileName = File.Key, bucketId = "bucket", action = "hide" }));
                case "b2_list_file_names":
                    if (scenario == "incomplete-current-listing" && posts > 0)
                        return Task.FromResult(Json(new { files = Array.Empty<object>() }));
                    var visible = posts == 0 || scenario == "visible-after-hide";
                    return Task.FromResult(Json(new { files = visible ? [Object(File.Key, id: File.FileId)] : Array.Empty<object>(), nextFileName = (string?)null }));
                default: throw new AssertFailedException("Unexpected B2 request.");
            }
        }));
        await store.ConnectAsync(new("id", "private"));

        if (completed) await store.HideReviewedAsync("bucket", File, default);
        else if (scenario == "visible-after-hide")
            await Assert.ThrowsExceptionAsync<IOException>(() => store.HideReviewedAsync("bucket", File, default));
        else await Assert.ThrowsExceptionAsync<InvalidDataException>(() => store.HideReviewedAsync("bucket", File, default));

        Assert.AreEqual(1, posts, "A lost acknowledgment must be settled by reading the exact name rather than sending another hide.");
    }

    [DataTestMethod]
    [DataRow("missing_files")]
    [DataRow("invalid_files")]
    [DataRow("missing_cursor")]
    [DataRow("invalid_cursor")]
    [DataRow("empty_cursor")]
    [DataRow("outside_prefix_cursor")]
    [DataRow("empty_continuation")]
    [DataRow("unexpected_action")]
    [DataRow("missing_length")]
    [DataRow("negative_length")]
    [DataRow("invalid_length")]
    [DataRow("missing_timestamp")]
    [DataRow("outside_prefix")]
    [DataRow("missing_identity")]
    [DataRow("too_many_files")]
    [DataRow("duplicate_name")]
    public async Task MalformedCurrentSnapshotCannotLookLikeACompleteListing(string scenario)
    {
        object response = scenario switch
        {
            "missing_files" => new { nextFileName = (string?)null },
            "invalid_files" => new { files = new { }, nextFileName = (string?)null },
            "missing_cursor" => new { files = Array.Empty<object>() },
            "invalid_cursor" => new { files = Array.Empty<object>(), nextFileName = 7 },
            "empty_cursor" => new { files = new[] { Object(File.Key) }, nextFileName = "" },
            "outside_prefix_cursor" => new { files = new[] { Object(File.Key) }, nextFileName = "Other/next" },
            "empty_continuation" => new { files = Array.Empty<object>(), nextFileName = "CloudInlet/next" },
            "unexpected_action" => new { files = new[] { Object(File.Key, "hide") }, nextFileName = (string?)null },
            "missing_length" => new { files = new[] { new { fileId = "id", fileName = File.Key, action = "upload", uploadTimestamp = 0 } }, nextFileName = (string?)null },
            "negative_length" => new { files = new[] { new { fileId = "id", fileName = File.Key, action = "upload", uploadTimestamp = 0, contentLength = -1 } }, nextFileName = (string?)null },
            "invalid_length" => new { files = new[] { new { fileId = "id", fileName = File.Key, action = "upload", uploadTimestamp = 0, contentLength = "invalid" } }, nextFileName = (string?)null },
            "missing_timestamp" => new { files = new[] { new { fileId = "id", fileName = File.Key, action = "upload", contentLength = 0 } }, nextFileName = (string?)null },
            "outside_prefix" => new { files = new[] { Object("Other/data.txt") }, nextFileName = (string?)null },
            "missing_identity" => new { files = new[] { Object(File.Key, id: "") }, nextFileName = (string?)null },
            "too_many_files" => new { files = new[] { Object("CloudInlet/a"), Object("CloudInlet/b") }, nextFileName = (string?)null },
            "duplicate_name" => new { files = new[] { Object(File.Key), Object(File.Key, id: "other") }, nextFileName = (string?)null },
            _ => throw new AssertFailedException("Unknown malformed response scenario.")
        };
        using var store = new B2CloudStore(new FakeHandler((request, _) => Task.FromResult(
            Operation(request) == "b2_authorize_account" ? Authorization() : Json(response))));
        if (scenario == "too_many_files") store.ListPageSize = 1;
        await store.ConnectAsync(new("id", "private"));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(async () => await CurrentFiles(store));
    }

    [DataTestMethod]
    [DataRow("duplicate_name")]
    [DataRow("repeated_cursor")]
    [DataRow("cursor_cycle")]
    public async Task CurrentSnapshotRejectsDuplicatePagesAndCursorCycles(string scenario)
    {
        var pages = 0;
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            if (Operation(request) == "b2_authorize_account") return Task.FromResult(Authorization());
            pages++;
            return Task.FromResult(Json(new
            {
                files = new[] { Object(scenario == "duplicate_name" ? File.Key : $"CloudInlet/{pages}.txt", id: "version" + pages) },
                nextFileName = scenario == "cursor_cycle" && pages == 2 ? "CloudInlet/third" : "CloudInlet/second"
            }));
        }));
        await store.ConnectAsync(new("id", "private"));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(async () => await CurrentFiles(store));
        Assert.AreEqual(scenario == "cursor_cycle" ? 3 : 2, pages);
    }

    [TestMethod]
    public async Task CurrentSnapshotChecksRestrictedBucketAndPrefixBeforeSendingARequest()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(Authorization(["listFiles"], [new { id = "bucket", name = "Backup" }], "CloudInlet/"));
        }));
        await store.ConnectAsync(new("id", "private"));
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(async () =>
        { await foreach (var _ in store.ListCurrentAsync("other", "CloudInlet/")) { } });
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(async () =>
        { await foreach (var _ in store.ListCurrentAsync("bucket", "Other/")) { } });
        Assert.AreEqual(1, calls);
    }

    [DataTestMethod]
    [DataRow("stalled_page")]
    [DataRow("malformed_terminal_cursor")]
    [DataRow("repeated_cursor")]
    [DataRow("outside_prefix_cursor")]
    [Timeout(5_000)]
    public async Task InterruptedCurrentSnapshotCannotPropagateLocalOrRemoteDeletions(string scenario)
    {
        var directory = Path.Combine(Path.GetTempPath(), "CloudInlet.CurrentListing.Tests", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(directory, "Root");
        Directory.CreateDirectory(root);
        var retainedPath = Path.Combine(root, "retained.txt");
        var retained = File with { Key = "CloudInlet/retained.txt", FileId = "retained" };
        var localDeleted = File with { Key = "CloudInlet/local-deleted.txt", FileId = "deleted" };
        var pages = 0;
        var mutations = 0;
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            if (Operation(request) == "b2_authorize_account") return Authorization();
            if (Operation(request) != "b2_list_file_names")
            { mutations++; throw new AssertFailedException("Incomplete snapshots must not perform any transfers or hide files."); }
            if (++pages == 1)
                return Json(new { files = new[] { Object(localDeleted.Key, id: localDeleted.FileId) },
                    nextFileName = scenario == "outside_prefix_cursor" ? "Other/next" : "CloudInlet/second" });
            if (scenario == "outside_prefix_cursor")
                return Json(new { files = Array.Empty<object>(), nextFileName = (string?)null });
            if (scenario == "stalled_page")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new AssertFailedException("The stalled request must have been cancelled.");
            }
            return scenario == "malformed_terminal_cursor"
                ? Json(new { files = Array.Empty<object>() })
                : Json(new { files = new[] { Object(retained.Key, id: retained.FileId) }, nextFileName = "CloudInlet/second" });
        }));
        SyncEngine? engine = null;
        try
        {
            await System.IO.File.WriteAllBytesAsync(retainedPath, Data);
            System.IO.File.SetLastWriteTimeUtc(retainedPath, Modified.UtcDateTime);
            var manifest = new SyncManifest(Path.Combine(directory, "state.sqlite"));
            manifest.Put(new("retained.txt", retained, Data.Length, Modified));
            manifest.Put(new("local-deleted.txt", localDeleted, Data.Length, Modified));
            await store.ConnectAsync(new("id", "private"));
            var snapshot = new SyncSnapshot(ClientState.NotConnected, "");
            engine = new(store, new ListingPlaceholders(), manifest,
                new AppSettings { RootPath = root, BucketId = "bucket", KeyId = "key", FilesOnDemand = false },
                Path.Combine(directory, "Recovery"), _ => { }, value => snapshot = value);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await engine.SyncNowAsync(cancellation.Token);
            Assert.AreEqual(scenario == "outside_prefix_cursor" ? 1 : 2, pages,
                "An invalid cursor must be rejected before requesting a misleading empty terminal page.");
            Assert.AreEqual(0, mutations);
            CollectionAssert.AreEqual(Data, await System.IO.File.ReadAllBytesAsync(retainedPath));
            Assert.IsFalse(System.IO.File.Exists(Path.Combine(root, "local-deleted.txt")));
            Assert.AreEqual(2, manifest.ReadAll().Count, "Neither baseline may be removed until the current snapshot completes.");
            Assert.AreNotEqual(ClientState.UpToDate, snapshot.State);
        }
        finally
        {
            if (engine is not null) await engine.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static async Task<List<CloudObject>> CurrentFiles(B2CloudStore store)
    {
        var files = new List<CloudObject>();
        await foreach (var file in store.ListCurrentAsync("bucket", "CloudInlet/")) files.Add(file);
        return files;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MigratedVersionListingsAndDownloadPreserveEffectiveOriginalTimestamp(bool explicitModifiedTime)
    {
        var info = new Dictionary<string, string>
        {
            ["cloudinlet_migration_id"] = new string('a', 64),
            ["cloudinlet_migration_source_id"] = "original-version",
            ["cloudinlet_migration_source_upload_millis"] = Modified.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var expected = explicitModifiedTime ? Modified.AddDays(-5) : Modified;
        if (explicitModifiedTime) info["src_last_modified_millis"] = expected.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var downloads = 0;
        using var store = new B2CloudStore(new FakeHandler((request, _) =>
        {
            if (Operation(request) == "b2_authorize_account") return Task.FromResult(Authorization());
            if (Operation(request) is "b2_list_file_names" or "b2_list_file_versions")
                return Task.FromResult(Json(new { files = new[] { new { fileId = File.FileId, fileName = File.Key,
                    contentLength = Data.Length, contentSha1 = DataSha, action = "upload", uploadTimestamp = Modified.AddYears(1).ToUnixTimeMilliseconds(), fileInfo = info } },
                    nextFileName = (string?)null, nextFileId = (string?)null }));
            Assert.AreEqual("b2_download_file_by_id", Operation(request));
            StringAssert.Contains(request.RequestUri!.Query, "fileId=" + File.FileId); downloads++;
            return Task.FromResult(Download(Data));
        }));
        await store.ConnectAsync(new("id", "private"));
        var current = (await CurrentFiles(store)).Single();
        var history = (await store.VersionsAsync("bucket", File.Key)).Single();
        Assert.AreEqual(expected, current.ModifiedUtc);
        Assert.AreEqual(current, history, "Current sync and retained-history views must interpret the same migrated content time.");
        using var output = new MemoryStream();
        await store.DownloadAsync(current, output);
        CollectionAssert.AreEqual(Data, output.ToArray());
        Assert.AreEqual(1, downloads);
    }

    [TestMethod]
    [DataRow("invalid")]
    [DataRow("-1")]
    [DataRow("253402300800000")]
    [DataRow("9223372036854775808")]
    public async Task InvalidMigratedTimestampCannotBecomeCurrentOrHistoricalContent(string timestamp)
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) => Task.FromResult(
            Operation(request) == "b2_authorize_account" ? Authorization() : Json(new
            {
                files = new[] { new { fileId = File.FileId, fileName = File.Key, contentLength = Data.Length,
                    contentSha1 = DataSha, action = "upload", uploadTimestamp = 1800000000000,
                    fileInfo = new Dictionary<string, string> { ["cloudinlet_migration_id"] = new string('a', 64),
                        ["cloudinlet_migration_source_id"] = "original-version", ["cloudinlet_migration_source_upload_millis"] = timestamp } } },
                nextFileName = (string?)null, nextFileId = (string?)null
            }))));
        await store.ConnectAsync(new("id", "private"));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => CurrentFiles(store));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => store.VersionsAsync("bucket", File.Key));
    }

    [TestMethod]
    public async Task UnrelatedCustomMigrationTimestampDoesNotOverrideNormalUploadTime()
    {
        using var store = new B2CloudStore(new FakeHandler((request, _) => Task.FromResult(
            Operation(request) == "b2_authorize_account" ? Authorization() : Json(new
            {
                files = new[] { new { fileId = File.FileId, fileName = File.Key, contentLength = Data.Length,
                    contentSha1 = DataSha, action = "upload", uploadTimestamp = Modified.ToUnixTimeMilliseconds(),
                    fileInfo = new Dictionary<string, string> { ["cloudinlet_migration_source_upload_millis"] = "not-a-migration" } } },
                nextFileName = (string?)null
            }))));
        await store.ConnectAsync(new("id", "private"));
        Assert.AreEqual(Modified, (await CurrentFiles(store)).Single().ModifiedUtc);
    }

    private sealed class ListingPlaceholders : IPlaceholderService
    {
        public bool IsPlaceholder(string path) => false;
        public bool IsHydrated(string path) => true;
        public Task ConnectAsync(string root, string identity, HydrationHandler hydrate, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateOrUpdateAsync(string path, CloudObject file, bool inSync, CancellationToken ct = default) => throw new AssertFailedException("Snapshot was incomplete.");
        public Task MarkInSyncAsync(string path, CloudObject file, CancellationToken ct = default) => throw new AssertFailedException("Snapshot was incomplete.");
        public Task SetPinAsync(string path, PinMode mode, CancellationToken ct = default) => throw new AssertFailedException("Snapshot was incomplete.");
        public Task FreeSpaceAsync(string path, CancellationToken ct = default) => throw new AssertFailedException("Snapshot was incomplete.");
        public Task DisconnectAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task ConcurrentExpiredAccountRequestsShareOneReauthorization()
    {
        var authorizations = 0;
        var rejected = 0;
        var allRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account")
                return Authorization(token: "account" + Interlocked.Increment(ref authorizations));
            if (r.Headers.GetValues("Authorization").Single() == "account1")
            {
                if (Interlocked.Increment(ref rejected) == 4) allRejected.TrySetResult();
                await allRejected.Task.WaitAsync(ct);
                return Json(new { code = "expired_auth_token", message = "private" }, HttpStatusCode.Unauthorized);
            }
            return Json(new { buckets = new[] { new { bucketId = "bucket", bucketName = "Backup" } } });
        }));
        await store.ConnectAsync(new("id", "private"));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.ListBucketsAsync()));
        Assert.AreEqual(2, authorizations);
    }

    [TestMethod]
    public async Task FullDownloadVerifiesSha1AndLeavesDestinationOpen()
    {
        using var store = new B2CloudStore(new FakeHandler((r, _) => Task.FromResult(
            Operation(r) == "b2_authorize_account" ? Authorization() : Download(Data))));
        await store.ConnectAsync(new("id", "private"));
        using var output = new MemoryStream();
        await store.DownloadAsync(File, output);
        CollectionAssert.AreEqual(Data, output.ToArray());
        Assert.IsTrue(output.CanWrite);
    }

    [TestMethod]
    public async Task CorruptFullDownloadCannotReportSuccess()
    {
        var corrupt = (byte[])Data.Clone(); corrupt[0] ^= 0xff;
        using var store = new B2CloudStore(new FakeHandler((r, _) => Task.FromResult(
            Operation(r) == "b2_authorize_account" ? Authorization() : Download(corrupt))));
        await store.ConnectAsync(new("id", "private"));
        using var output = new MemoryStream();
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => store.DownloadAsync(File, output));
    }

    [TestMethod]
    public async Task HydrationReadsOnlyTheExactRequestedRange()
    {
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            Assert.AreEqual("bytes=3-7", r.Headers.Range!.ToString());
            return Task.FromResult(Download(Data[3..8], new ContentRangeHeaderValue(3, 7, Data.Length)));
        }));
        await store.ConnectAsync(new("id", "private"));
        using var output = new MemoryStream();
        await store.DownloadAsync(File, output, 3, 5);
        CollectionAssert.AreEqual(Data[3..8], output.ToArray());
    }

    [TestMethod]
    public async Task IgnoredOrIncorrectRangeIsRejectedBeforeWriting()
    {
        foreach (var range in new ContentRangeHeaderValue?[] { null, new(2, 6, Data.Length) })
        {
            using var store = new B2CloudStore(new FakeHandler((r, _) => Task.FromResult(
                Operation(r) == "b2_authorize_account" ? Authorization() : Download(range is null ? Data : Data[2..7], range))));
            await store.ConnectAsync(new("id", "private"));
            using var output = new MemoryStream();
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => store.DownloadAsync(File, output, 3, 5));
            Assert.AreEqual(0L, output.Length);
        }
    }

    [TestMethod]
    public async Task ForbiddenErrorDoesNotRetryOrRevealServerEchoedSecrets()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            calls++;
            return Task.FromResult(Json(new { code = "storage_cap_exceeded", message = "Authorization: private-token-key" }, HttpStatusCode.Forbidden));
        }));
        await store.ConnectAsync(new("id", "private-token-key"));
        var error = await Assert.ThrowsExceptionAsync<B2RequestException>(() => store.HideAsync("bucket", File.Key));
        Assert.AreEqual(1, calls);
        Assert.AreEqual("storage_cap_exceeded", error.Code);
        Assert.IsFalse(error.ToString().Contains("private-token-key"));
    }

    [TestMethod]
    public async Task RateLimitRetryWaitIsCancellableAndDoesNotSpin()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            calls++;
            var response = Json(new { code = "too_many_requests" }, HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return Task.FromResult(response);
        }));
        await store.ConnectAsync(new("id", "private"));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => store.ListBucketsAsync(cancel.Token));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task RetryExhaustionIsBoundedAndRetainsSafeFailureCode()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            calls++;
            var response = Json(new { code = "too_many_requests", message = "private-token" }, HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
            return Task.FromResult(response);
        }));
        await store.ConnectAsync(new("id", "private-token"));
        var failure = await Assert.ThrowsExceptionAsync<B2RequestException>(() => store.ListBucketsAsync());
        Assert.AreEqual(5, calls);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, failure.StatusCode);
        Assert.IsFalse(failure.ToString().Contains("private-token"));
    }

    [TestMethod]
    public async Task NetworkRetryKeepsExceptionTextAndInnerExceptionsSecretFree()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            if (calls++ == 0) throw new HttpRequestException("Failed https://upload.invalid/private-token", new Exception("private-token"));
            return Task.FromResult(Json(new { buckets = new[] { new { bucketId = "bucket", bucketName = "Backup" } } }));
        }));
        await store.ConnectAsync(new("id", "private-token"));
        Assert.AreEqual(1, (await store.ListBucketsAsync()).Count);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task ChangingSpeedCapToUnlimitedUnblocksActiveTransferPromptly()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            if (Operation(r) == "b2_get_upload_url") return UploadTarget("limited");
            started.TrySetResult();
            await r.Content!.CopyToAsync(Stream.Null, ct);
            return ObjectResponse(File.Key);
        }));
        store.Configure(1, 0, 1);
        await store.ConnectAsync(new("id", "private"));
        using var source = new MemoryStream(Data);
        var transfer = store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified);
        await started.Task;
        await Task.Delay(120);
        Assert.IsFalse(transfer.IsCompleted, "The active speed cap was ignored.");
        store.Configure(0, 0, 1);
        await transfer.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task LargeVersionRestoreCopiesOrderedByteRangesWithoutDownloading()
    {
        const long size = 5_000_000_000;
        var ranges = new ConcurrentDictionary<int, string>();
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            using var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            switch (Operation(r))
            {
                case "b2_start_large_file": return Json(new { fileId = "restore-large" });
                case "b2_copy_part":
                    var number = payload.RootElement.GetProperty("partNumber").GetInt32();
                    ranges[number] = payload.RootElement.GetProperty("range").GetString()!;
                    return Json(new { contentSha1 = number.ToString("x40") });
                case "b2_finish_large_file":
                    var hashes = payload.RootElement.GetProperty("partSha1Array").EnumerateArray().Select(v => v.GetString()).ToArray();
                    Assert.AreEqual(50, hashes.Length);
                    for (var i = 0; i < 50; i++)
                    {
                        Assert.AreEqual((i + 1).ToString("x40"), hashes[i]);
                        Assert.AreEqual($"bytes={i * 100_000_000L}-{(i + 1) * 100_000_000L - 1}", ranges[i + 1]);
                    }
                    return Json(new { fileId = "restore-large", fileName = File.Key, contentLength = size, contentSha1 = "none", action = "upload", uploadTimestamp = 0,
                        fileInfo = new { large_file_sha1 = DataSha } });
            }
            Assert.Fail("Large restore attempted an unexpected operation: " + Operation(r));
            return null!;
        }));
        await store.ConnectAsync(new("id", "private"));
        var restored = await store.RestoreAsync("bucket", File with { Size = size });
        Assert.AreEqual(size, restored.Size);
        Assert.AreEqual(50, ranges.Count);
    }

    [TestMethod]
    public async Task LostMultipartFinishAcknowledgmentRecoversByKnownFileId()
    {
        var lookedUp = false;
        const long size = 5_000_000_000;
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            switch (Operation(r))
            {
                case "b2_start_large_file": return Json(new { fileId = "finished-remotely" });
                case "b2_copy_part": return Json(new { contentSha1 = DataSha });
                case "b2_finish_large_file": return Json(new { code = "bad_request", message = "already finished" }, HttpStatusCode.BadRequest);
                case "b2_get_file_info":
                    using (var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct)))
                        Assert.AreEqual("finished-remotely", payload.RootElement.GetProperty("fileId").GetString());
                    lookedUp = true;
                    return Json(new { fileId = "finished-remotely", fileName = File.Key, action = "upload", contentLength = size,
                        contentSha1 = "none", uploadTimestamp = 0, fileInfo = new { large_file_sha1 = DataSha } });
                case "b2_cancel_large_file": Assert.Fail("Completed content must not be canceled."); break;
            }
            Assert.Fail("Unexpected operation."); return null!;
        }));
        await store.ConnectAsync(new("id", "private"));
        var restored = await store.RestoreAsync("bucket", File with { Size = size });
        Assert.IsTrue(lookedUp);
        Assert.AreEqual("finished-remotely", restored.FileId);
    }

    [TestMethod]
    public async Task OversizedMultipartFileIsRejectedBeforeAnyRemoteUploadStarts()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            calls++;
            Assert.AreEqual("b2_authorize_account", Operation(r));
            return Task.FromResult(Authorization());
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new ZeroStream(10_000_000_000_001);
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() =>
            store.UploadAsync("bucket", File.Key, source, source.Length, DataSha, Modified));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task ExpiredDownloadHeaderTokenIsRefreshedBeforeWriting()
    {
        var authorizations = 0;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization(token: "auth" + ++authorizations));
            if (r.Headers.GetValues("Authorization").Single() == "auth1")
                return Task.FromResult(Json(new { code = "bad_auth_token" }, HttpStatusCode.Unauthorized));
            return Task.FromResult(Download(Data));
        }));
        await store.ConnectAsync(new("id", "private"));
        using var output = new MemoryStream();
        await store.DownloadAsync(File, output);
        Assert.AreEqual(2, authorizations);
        CollectionAssert.AreEqual(Data, output.ToArray());
    }

    [TestMethod]
    public async Task ExternalMultipartFileWithoutChecksumReportsLimitedVerificationAndDownloads()
    {
        var reported = false;
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            var response = Download(Data);
            response.Headers.Remove("X-Bz-Content-Sha1");
            response.Headers.TryAddWithoutValidation("X-Bz-Content-Sha1", "none");
            return Task.FromResult(response);
        }));
        store.Diagnostic += (_, note) => reported = note.Contains("no whole-file SHA1");
        await store.ConnectAsync(new("id", "private"));
        using var output = new MemoryStream();
        await store.DownloadAsync(File with { Sha1 = null }, output);
        Assert.IsTrue(reported);
        CollectionAssert.AreEqual(Data, output.ToArray());
    }

    [TestMethod]
    public async Task LargeFileChecksumHeaderStillDetectsCorruptPayload()
    {
        using var store = new B2CloudStore(new FakeHandler((r, _) =>
        {
            if (Operation(r) == "b2_authorize_account") return Task.FromResult(Authorization());
            var response = Download(new byte[Data.Length]);
            response.Headers.Remove("X-Bz-Content-Sha1");
            response.Headers.TryAddWithoutValidation("X-Bz-Content-Sha1", "none");
            response.Headers.TryAddWithoutValidation("X-Bz-Info-large_file_sha1", DataSha);
            return Task.FromResult(response);
        }));
        await store.ConnectAsync(new("id", "private"));
        using var output = new MemoryStream();
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => store.DownloadAsync(File with { Sha1 = null }, output));
    }

    [TestMethod]
    public async Task CancellingMultipartStillRemovesUnfinishedChargedParts()
    {
        using var cancel = new CancellationTokenSource();
        var cleanupCalled = false;
        using var store = new B2CloudStore(new FakeHandler((r, ct) =>
        {
            switch (Operation(r))
            {
                case "b2_authorize_account": return Task.FromResult(Authorization());
                case "b2_start_large_file": return Task.FromResult(Json(new { fileId = "unfinished" }));
                case "b2_get_upload_part_url": return Task.FromResult(UploadTarget("cancel"));
                case "b2_cancel_large_file":
                    Assert.IsFalse(ct.IsCancellationRequested, "Cleanup must receive a separate cancellation token.");
                    cleanupCalled = true;
                    return Task.FromResult(Json(new { fileId = "unfinished" }));
            }
            cancel.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(ct);
        }));
        store.Configure(0, 0, 1);
        await store.ConnectAsync(new("id", "private"));
        using var source = new ZeroStream(200_000_001);
        try
        {
            await store.UploadAsync("bucket", "CloudInlet/large.bin", source, source.Length, ZeroHash(source.Length), Modified, cancellationToken: cancel.Token);
            Assert.Fail("Cancellation must interrupt the multipart upload.");
        }
        catch (OperationCanceledException) { }
        Assert.IsTrue(cleanupCalled);
    }

    [TestMethod]
    public async Task RestoreCreatesNewVersionThroughServerCopy()
    {
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            Assert.AreEqual("b2_copy_file", Operation(r));
            using var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            Assert.AreEqual(File.FileId, payload.RootElement.GetProperty("sourceFileId").GetString());
            Assert.AreEqual("COPY", payload.RootElement.GetProperty("metadataDirective").GetString());
            return Json(Object(File.Key, "copy", "restored"));
        }));
        await store.ConnectAsync(new("id", "private"));
        var restored = await store.RestoreAsync("bucket", File);
        Assert.AreEqual("restored", restored.FileId);
        Assert.AreEqual(File.Sha1, restored.Sha1);
    }

    [TestMethod]
    public async Task NonSeekableSmallUploadReplaysWithinBoundedMemoryWithoutDiskSpooling()
    {
        var calls = 0;
        using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
        {
            if (Operation(r) == "b2_authorize_account") return Authorization();
            if (Operation(r) == "b2_get_upload_url") return UploadTarget("replay" + calls);
            CollectionAssert.AreEqual(Data, await r.Content!.ReadAsByteArrayAsync(ct));
            if (calls++ == 0)
            {
                var failure = Json(new { code = "expired_auth_token" }, HttpStatusCode.Unauthorized);
                failure.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
                return failure;
            }
            return ObjectResponse(File.Key);
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new NonSeekableStream(Data);
        await store.UploadAsync("bucket", File.Key, source, Data.Length, DataSha, Modified);
        Assert.AreEqual(2, calls);
        Assert.IsTrue(source.CanRead);
    }

    [DataTestMethod]
    [DataRow(67_108_863L, false)]
    [DataRow(67_108_864L, true)]
    public async Task MultipartBoundaryKeepsSmallerFilesEfficientAndMakesMediumFilesResumable(long length, bool multipart)
    {
        var starts = 0;
        var parts = 0;
        var checksum = ZeroHash(length);
        HttpResponseMessage Completed() => Json(new
        {
            fileId = "boundary", fileName = File.Key, contentLength = length,
            contentSha1 = multipart ? "none" : checksum, action = "upload", uploadTimestamp = 0,
            fileInfo = new { large_file_sha1 = checksum }
        });
        using var store = new B2CloudStore(new FakeHandler(async (request, ct) =>
        {
            switch (Operation(request))
            {
                case "b2_authorize_account": return Authorization();
                case "b2_start_large_file": Interlocked.Increment(ref starts); return Json(new { fileId = "boundary" });
                case "b2_get_upload_part_url": return UploadTarget("part");
                case "b2_get_upload_url": return UploadTarget("file");
                case "b2_finish_large_file": return Completed();
            }
            await request.Content!.CopyToAsync(Stream.Null, ct);
            if (Operation(request) == "part")
            {
                Interlocked.Increment(ref parts);
                return Json(new
                {
                    fileId = "boundary", partNumber = int.Parse(request.Headers.GetValues("X-Bz-Part-Number").Single()),
                    contentLength = request.Content.Headers.ContentLength,
                    contentSha1 = request.Headers.GetValues("X-Bz-Content-Sha1").Single()
                });
            }
            return Completed();
        }));
        await store.ConnectAsync(new("id", "private"));
        using var source = new ZeroStream(length);
        var uploaded = await store.UploadAsync("bucket", File.Key, source, length, checksum, Modified);
        Assert.AreEqual(length, uploaded.Size);
        Assert.AreEqual(multipart ? 1 : 0, starts);
        Assert.AreEqual(multipart ? 2 : 0, parts);
    }

    [TestMethod]
    public async Task MultipartStreamsOrderedPartsAndCancelsUnfinishedFileOnFailure()
    {
        const long size = 200_000_001;
        var partHashes = new ConcurrentDictionary<int, string>();
        var targetCount = 0;
        var cancelCount = 0;
        var key = "CloudInlet/large.bin";
        var wholeHash = ZeroHash(size);
        foreach (var fail in new[] { false, true })
        {
            partHashes.Clear(); targetCount = 0;
            using var store = new B2CloudStore(new FakeHandler(async (r, ct) =>
            {
                switch (Operation(r))
                {
                    case "b2_authorize_account": return Authorization();
                    case "b2_start_large_file":
                        using (var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct)))
                            Assert.AreEqual(wholeHash, payload.RootElement.GetProperty("fileInfo").GetProperty("large_file_sha1").GetString());
                        return Json(new { fileId = "large" });
                    case "b2_get_upload_part_url": return UploadTarget("part" + Interlocked.Increment(ref targetCount));
                    case "b2_finish_large_file":
                        using (var payload = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct)))
                        {
                            var ordered = payload.RootElement.GetProperty("partSha1Array").EnumerateArray().Select(x => x.GetString()).ToArray();
                            Assert.AreEqual(3, ordered.Length);
                            for (var i = 0; i < ordered.Length; i++) Assert.AreEqual(partHashes[i + 1], ordered[i]);
                        }
                        return Json(new { fileId = "large", fileName = key, contentLength = size, contentSha1 = "none", action = "upload", uploadTimestamp = 0,
                            fileInfo = new { large_file_sha1 = wholeHash, src_last_modified_millis = Modified.ToUnixTimeMilliseconds().ToString() } });
                    case "b2_cancel_large_file": Interlocked.Increment(ref cancelCount); return Json(new { fileId = "large" });
                }
                var number = int.Parse(r.Headers.GetValues("X-Bz-Part-Number").Single());
                if (fail) return Json(new { code = "storage_cap_exceeded" }, HttpStatusCode.Forbidden);
                await Task.Delay(10, ct);
                await r.Content!.CopyToAsync(Stream.Null, ct);
                partHashes[number] = r.Headers.GetValues("X-Bz-Content-Sha1").Single();
                Assert.AreEqual(ZeroHash(r.Content.Headers.ContentLength!.Value), partHashes[number]);
                return Json(new { fileId = "large", partNumber = number, contentLength = r.Content.Headers.ContentLength, contentSha1 = partHashes[number] });
            }));
            store.Configure(0, 0, 2);
            await store.ConnectAsync(new("id", "private"));
            using var source = new ZeroStream(size);
            if (fail)
                await Assert.ThrowsExceptionAsync<B2RequestException>(() => store.UploadAsync("bucket", key, source, size, wholeHash, Modified));
            else
            {
                var uploaded = await store.UploadAsync("bucket", key, source, size, wholeHash, Modified);
                Assert.AreEqual(size, uploaded.Size);
                Assert.AreEqual(2, targetCount, "Each multipart worker should reuse its upload URL.");
            }
        }
        Assert.AreEqual(1, cancelCount);
    }

    private static string Operation(HttpRequestMessage request) => request.RequestUri!.Segments.Last().Trim('/');
    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Authorization(string[]? capabilities = null, object[]? buckets = null,
        string? prefix = null, string token = "account") => Json(new
    {
        accountId = "account", authorizationToken = token,
        apiInfo = new { storageApi = new
        {
            apiUrl = "https://api.invalid", downloadUrl = "https://download.invalid", absoluteMinimumPartSize = 5_000_000, recommendedPartSize = 100_000_000,
            allowed = new { buckets, capabilities = capabilities ?? ["listBuckets", "listFiles", "readFiles", "writeFiles"], namePrefix = prefix }
        } }
    });
    private static HttpResponseMessage UploadTarget(string target) => Json(new { uploadUrl = "https://upload.invalid/" + target, authorizationToken = target });
    private static object Object(string key, string action = "upload", string id = "version") => new
    {
        fileId = id, fileName = key, contentLength = action is "upload" or "copy" ? Data.Length : 0, contentSha1 = action is "upload" or "copy" ? DataSha : null,
        action, uploadTimestamp = 0, fileInfo = new { src_last_modified_millis = Modified.ToUnixTimeMilliseconds().ToString() }
    };
    private static HttpResponseMessage ObjectResponse(string key, string id = "version") => Json(Object(key, id: id));
    private static HttpResponseMessage Download(byte[] body, ContentRangeHeaderValue? range = null)
    {
        var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentLength = body.Length;
        response.Content.Headers.ContentRange = range;
        response.Headers.TryAddWithoutValidation("X-Bz-Content-Sha1", DataSha);
        response.Headers.TryAddWithoutValidation("X-Bz-File-Id", File.FileId);
        return response;
    }

    private sealed class DeletionLog : List<CloudDeletionProgress>, IProgress<CloudDeletionProgress>
    {
        public void Report(CloudDeletionProgress value) => Add(value);
    }
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool AtEnd { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = base.ReadAsync(buffer, cancellationToken);
            if (Position == Length) AtEnd = true;
            return read;
        }
    }
    private sealed class StalledReadStream(byte[] initialBytes) : MemoryStream(initialBytes)
    {
        public bool Disposed { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
    private sealed class StalledWriteStream : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
    }
    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
    private static string ZeroHash(long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var chunk = new byte[64 * 1024];
        while (length > 0) { var count = (int)Math.Min(chunk.Length, length); hash.AppendData(chunk, 0, count); length -= count; }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private sealed class ZeroStream(long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            count = (int)Math.Min(count, length - Position);
            Array.Clear(buffer, offset, count); Position += count; return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, length - Position);
            buffer.Span[..count].Clear(); Position += count; return ValueTask.FromResult(count);
        }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
