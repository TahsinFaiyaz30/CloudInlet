using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class WebWorkspaceTests
{
    private const string WebOrigin = "https://library.example.invalid";
    private const string WorkspaceId = "wwwwwwwwwwwwwwwwwwwwwwwwwwwwwwww";
    private const string ConnectionId = "cccccccccccccccccccccccccccccccc";
    private const string PairId = "pppppppppppppppppppppppppppppppp";

    [TestMethod]
    public async Task DesktopActivityOnlyPublishesRelativeNamesToTheMatchingLiveAccount()
    {
        using var fixture = new WorkspaceFixture();
        var owner = await fixture.Enroll();
        await fixture.Store.SetAccessModeAsync(null, null, default);
        var location = new TransferLocation("community", "account", "container", "", "public", "Library");
        await fixture.Store.ConnectLiveAsync(location, new("fixture-v1", null, null), "1.0.0", true, null, default);
        var reporter = fixture.Store.ActivityFor(location, "public/Docs/");
        var deletion = new CloudDeletionProgress(CloudDeletionStage.CopyingToTrash, 12, 42);
        var row = CloudDeletion.Item("secret-id", "Desktop", @"C:\private", "photo.jpg", "Copying", deletion);
        var original = fixture.Calls.Count;
        foreach (var excluded in new[] {fixture.Store.ActivityFor(location, "publicity/"),
            fixture.Store.ActivityFor(location with {AccountId = "another"}, "public/")})
        {
            excluded.Publish(row);
            await excluded.DrainAsync();
        }
        Assert.AreEqual(original, fixture.Calls.Count);
        reporter.Observe(new(ClientState.Syncing, "private message") { DeletionItem = row });
        await reporter.DrainAsync();
        var call = fixture.Calls.Last();
        Assert.AreEqual("/api/changes/" + ConnectionId + "/activity", call.Path);
        Assert.AreEqual(WebWorkspace.Proof(owner.OwnerKey), call.Bearer);
        Assert.IsFalse(call.Body.Contains("private") || call.Body.Contains("secret-id"));
        using var report = JsonDocument.Parse(call.Body);
        var entry = report.RootElement.GetProperty("items")[0];
        Assert.AreEqual("Docs/photo.jpg", entry.GetProperty("path").GetString());
        Assert.AreEqual(12, entry.GetProperty("step").GetProperty("bytes").GetInt32());
        reporter.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Delete, "photo.jpg","private message"));
        await reporter.DrainAsync();
        using var final = JsonDocument.Parse(fixture.Calls.Last().Body);
        var result = final.RootElement.GetProperty("items")[0];
        Assert.AreEqual("completed", result.GetProperty("state").GetString());
        Assert.AreEqual(entry.GetProperty("id").GetString(), result.GetProperty("id").GetString());
    }

    [TestMethod]
    public async Task BulkActivityReportsVerifiedCountsWithoutExposingAnArbitraryFirstFile()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        await fixture.Store.SetAccessModeAsync(null, null, default);
        var location = new TransferLocation("community", "account", "container", "", "public", "Library");
        await fixture.Store.ConnectLiveAsync(location, new("fixture-v1", null, null), "1.0.0", true, null, default);
        var row = CloudDeletion.Item("local", "Desktop", null, "public/private.txt", "Moving to cloud Trash",
            new(CloudDeletionStage.Checking, VersionsDeleted: 30, TotalVersions: 100)) with { SelectionName = "100 files" };
        var original = fixture.Calls.Count;
        var limited = fixture.Store.ActivityFor(location, "");
        limited.Publish(row);
        await limited.DrainAsync();
        Assert.AreEqual(original, fixture.Calls.Count);
        var reporter = fixture.Store.ActivityFor(location, "public/");
        reporter.Publish(row);
        await reporter.DrainAsync();
        using var payload = JsonDocument.Parse(fixture.Calls.Last().Body);
        var entry = payload.RootElement.GetProperty("items")[0];
        Assert.AreEqual("100 files", entry.GetProperty("path").GetString());
        Assert.AreEqual(30, entry.GetProperty("step").GetProperty("versions").GetInt32());
        Assert.AreEqual(100, entry.GetProperty("step").GetProperty("totalVersions").GetInt32());
        Assert.IsFalse(fixture.Calls.Last().Body.Contains("private.txt"));
        reporter.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Delete, row.RelativePath, "done") { SelectionName = row.SelectionName });
        await reporter.DrainAsync();
        using var final = JsonDocument.Parse(fixture.Calls.Last().Body);
        var result = final.RootElement.GetProperty("items")[0];
        Assert.AreEqual("completed", result.GetProperty("state").GetString());
        Assert.AreEqual("100 files", result.GetProperty("path").GetString());
        Assert.AreEqual(entry.GetProperty("id").GetString(), result.GetProperty("id").GetString());
    }

    [TestMethod]
    public async Task BulkNamesOnlyReachAWatchingNegotiatedOwnerInsideTheConnectedScope()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        await fixture.Store.SetAccessModeAsync(null, null, default);
        var location = new TransferLocation("community", "account", "container", "", "public", "Library");
        await fixture.Store.ConnectLiveAsync(location, new("fixture-v1", null, null), "1.0.0", true, null, default);
        var reporter = fixture.Store.ActivityFor(location, "");
        var paths = new[] { "public/Docs/A.txt", "private/B.txt", "public/Docs/.cloudinlet/C.txt" };
        TransferSnapshot? latest = null;
        using var batch = new CloudBatch("local", "Root", null, "public/Docs", ActivityKind.Copy, "Copying",
            paths.Length, false, item => latest = item, default, paths: paths);
        foreach (var path in paths)
            batch.ReportItem(path, "Copying", new(CloudDeletionStage.CopyingInStorage, 30, 50));
        var row = latest!;
        fixture.ActivityResponse = _ => new { watching = true, activeFiles = true };
        reporter.Publish(row);
        await reporter.DrainAsync();
        Assert.IsFalse(fixture.Calls.Last().Body.Contains("A.txt"));
        reporter.Publish(row);
        await reporter.DrainAsync();
        using var response = JsonDocument.Parse(fixture.Calls.Last().Body);
        var files = response.RootElement.GetProperty("items")[0].GetProperty("files");
        Assert.AreEqual(1, files.GetArrayLength());
        Assert.AreEqual("Docs/A.txt", files[0].GetProperty("path").GetString());
        Assert.AreEqual(30, files[0].GetProperty("bytes").GetInt32());
        Assert.IsFalse(fixture.Calls.Last().Body.Contains("private"));
    }

    [TestMethod]
    public async Task DesktopActivityPublishesActualBytesAndVerificationForFastRestores()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        await fixture.Store.SetAccessModeAsync(null, null, default);
        var location = new TransferLocation("community", "account", "container", "", "public", "Library");
        await fixture.Store.ConnectLiveAsync(location, new("fixture-v1", null, null), "1.0.0", true, null, default);
        var reporter = fixture.Store.ActivityFor(location, "public/");
        using var control = new CloudOperationControl(default);
        foreach (var n in new long[] { 0, 12, 42 })
        {
            var deletion = new CloudDeletionProgress(n == 42 ? CloudDeletionStage.VerifyingCopy : CloudDeletionStage.CopyingInStorage, n, 42);
            var row = CloudDeletion.Item("secret-id", "Desktop", @"C:\private", "report.pdf", "Restoring", deletion)
                with { Kind = ActivityKind.Restore, Control = control };
            reporter.Publish(row);
            await reporter.DrainAsync();
            using var data = JsonDocument.Parse(fixture.Calls.Last().Body);
            var step = data.RootElement.GetProperty("items")[0].GetProperty("step");
            Assert.AreEqual(n, step.GetProperty("bytes").GetInt64());
            Assert.AreEqual(42L, step.GetProperty("totalBytes").GetInt64());
        }
    }

    [TestMethod]
    public async Task DesktopActivityAcceptsOnlyCommandsForTheMatchingLiveOperation()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        await fixture.Store.SetAccessModeAsync(null, null, default);
        var location = new TransferLocation("community", "account", "container", "", "public", "Library");
        await fixture.Store.ConnectLiveAsync(location, new("fixture-v1", null, null), "1.0.0", true, null, default);
        var reporter = fixture.Store.ActivityFor(location, "public/");
        using var control = new CloudOperationControl(default);
        var row = new TransferSnapshot("private", "PC", "report.pdf", ActivityKind.Upload, TransferPhase.Uploading, 4, 20)
            { Control = control };
        var requested = "pause";
        string? first = null;
        fixture.ActivityResponse = body =>
        {
            using var data = JsonDocument.Parse(body);
            var entry = data.RootElement.GetProperty("items")[0];
            var id = entry.GetProperty("id").GetString()!;
            first ??= id;
            return new { watching = true, commands = new[] { new { id = "different", command = "cancel" }, new { id = first, command = requested } } };
        };
        reporter.Publish(row);
        await reporter.DrainAsync();
        Assert.IsTrue(control.IsPaused);
        Assert.IsFalse(control.IsStopping);
        requested = "resume";
        reporter.Publish(row);
        await reporter.DrainAsync();
        Assert.IsFalse(control.IsPaused);
        requested = "cancel";
        reporter.Publish(row);
        await reporter.DrainAsync();
        Assert.IsTrue(control.IsStopping);
        reporter.Finish(new(DateTimeOffset.UtcNow, ActivityKind.Error, row.RelativePath, "Stopped."));
        await reporter.DrainAsync();
        using var later = new CloudOperationControl(default);
        reporter.Publish(row with { Control = later });
        await reporter.DrainAsync();
        Assert.IsFalse(later.IsStopping, "The next operation on the same path needs a fresh command ID.");
    }

    [TestMethod]
    public void OwnerAndBrowserKeysMatchOtherImplementations()
    {
        var owner = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        Assert.AreEqual("4cjOZxA0ff2AruETrsr-TMQyfY64Ofcn4cNiEh4jsg4", WebWorkspace.Proof(owner));
        Assert.AreEqual("XUKaEsaUlnISIXUW68iR6Go-KQf99jBlXo-iHvoN8Kk", B64(WebWorkspace.Derive("CloudInlet library v1\n"u8, owner)));
        Assert.AreEqual("065jik_2wiz0-BJyLbG-7bDVaup_-1XFHT-EmttiE_s", B64(WebWorkspace.Derive("CloudInlet pair v1\n"u8, owner)));
    }

    [TestMethod]
    public async Task NativeProtectedLinkSealsItsProviderPermissionAndOriginalLocationForTheRightReaders()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        const string password = "12345678";
        Assert.ThrowsException<ArgumentException>(() => WebWorkspace.SharingKey(password[..7], new byte[32]));
        var result = await fixture.Store.CreateShareAsync("Sample", new(1, true, false, [], password),
            [new("item", "file.txt", 3, "v1", false, expiry, "https://storage.example.invalid/read-only", expiry)],
            null, [], expiry, [new("Folder/file.txt", false, "file.txt")], "Backup", null, null, default);
        var request = fixture.Calls.Last(); Assert.AreEqual("/api/shares", request.Path);
        StringAssert.StartsWith(result.Link.Fragment, "#locked=");
        Assert.IsFalse(request.Body.Contains(password) || request.Body.Contains("storage.example") || request.Body.Contains("Folder/file"));
        var secret = Decode(result.Link.Fragment.Split('.')[1]);
        var key = WebWorkspace.SharingKey(password, secret);
        Assert.AreNotEqual(B64(WebWorkspace.Derive("CloudInlet share v1\n"u8, secret)), Read(request.Body, "proof"));
        Assert.AreEqual(B64(WebWorkspace.Derive("CloudInlet share v1\n"u8, key)), Read(request.Body, "proof"));
        StringAssert.Contains(Open(key, Read(request.Body, "box")), "storage.example");
        var vault = WebWorkspace.Derive("CloudInlet library v1\n"u8, fixture.Store.Load()!.OwnerKey);
        StringAssert.Contains(Open(vault, Read(request.Body, "ownerBox")), "Folder/file.txt");
    }

    [TestMethod]
    public async Task PermanentSharingRequiresUnlimitedAccessAndShorteningKeepsKeysLocal()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        var gateway = new GatewayShare(ConnectionId, WebOrigin, "", false, true, true);
        Task<ShareResult> Share(GatewayShare? destination) => fixture.Store.CreateShareAsync("Sample",
            new(0, true, false, [], ""), [], destination, ["item"], null, [new("file.txt", false)], "Backup", null, null, default);
        await Assert.ThrowsExceptionAsync<IOException>(() => Share(null));
        await Assert.ThrowsExceptionAsync<IOException>(() => Share(gateway with { PermanentAllowed = false }));
        await Assert.ThrowsExceptionAsync<IOException>(() => Share(gateway with { AccessUntil = DateTimeOffset.UtcNow.AddDays(7) }));
        var result = await Share(gateway);
        Assert.IsNull(result.Expires);
        using var created = JsonDocument.Parse(fixture.Calls.Last().Body);
        Assert.AreEqual(JsonValueKind.Null, created.RootElement.GetProperty("expiresAt").ValueKind);
        var shortened = await fixture.Store.ShortenShareAsync(result, default);
        var key = result.Link.Fragment.Split('.')[1];
        Assert.AreEqual("#s=" + key, shortened.Fragment);
        Assert.IsTrue(shortened.AbsoluteUri.Length < result.Link.AbsoluteUri.Length);
        var request = fixture.Calls.Last();
        Assert.IsFalse(request.Body.Contains(key));
        Assert.AreEqual(B64(WebWorkspace.Derive("CloudInlet short v1\n"u8, Decode(key))), Read(request.Body, "locator"));
    }

    [TestMethod]
    public void RequiresAnOriginAndAllowsHttpOnlyForLoopback()
    {
        foreach (var invalid in new[] { "http://library.example.invalid", WebOrigin + "/path", WebOrigin + "?q=1", WebOrigin + "#secret",
                     "https://account:password@example.invalid", "file:///test", "javascript:alert(1)" })
            Assert.ThrowsException<ArgumentException>(() => WebWorkspace.Origin(invalid));
        Assert.AreEqual("http://127.0.0.1:4173", WebWorkspace.Origin("http://127.0.0.1:4173/"));
        Assert.AreEqual(WebOrigin, WebWorkspace.Origin(WebOrigin + "/"));
    }

    [TestMethod]
    public async Task InterruptedEnrollmentReusesDpapiOwnerAndRefusesOriginChange()
    {
        using var fixture = new WorkspaceFixture { LosePathOnce = "/api/workspaces" };
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => fixture.Enroll());
        var pending = fixture.Store.Load()!;
        Assert.IsNull(pending.WorkspaceId);
        var restored = new WebWorkspace(fixture.DirectoryPath, fixture.Client);
        var enrolled = await restored.EnrollAsync(WebOrigin, "", default);
        Assert.AreEqual(WorkspaceId, enrolled.WorkspaceId);
        Assert.IsFalse(enrolled.SetupComplete);
        CollectionAssert.AreEqual(pending.OwnerKey, enrolled.OwnerKey);
        var requests = fixture.Calls;
        Assert.AreEqual(2, requests.Count);
        var proof = Read(requests[0].Body, "proof");
        Assert.AreEqual(WebWorkspace.Proof(enrolled.OwnerKey), proof);
        Assert.AreEqual(proof, Read(requests[1].Body, "proof"));
        foreach (var savedFile in Directory.EnumerateFiles(fixture.DirectoryPath))
        {
            var disk = File.ReadAllBytes(savedFile);
            Assert.AreEqual(-1, disk.AsSpan().IndexOf(enrolled.OwnerKey));
            Assert.AreEqual(-1, disk.AsSpan().IndexOf(Encoding.UTF8.GetBytes(WebOrigin)));
        }
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => restored.EnrollAsync("https://other.example.invalid", "", default));
        Assert.AreEqual(2, requests.Count);
    }

    [TestMethod]
    public async Task SignInHistoryImportsOnceAndSeparatesDeletionFromDeviceRevocation()
    {
        using var fixture = new WorkspaceFixture();
        var profile = await fixture.Enroll();
        var now = DateTimeOffset.Now;
        var signedIn = new WebPairingStatus("signedin", PairId, "Phone", "Android 15", "Chrome 136",
            "192.0.2.1", now, "Chrome on Pixel 8", "Pixel 8", "en-BD", "Asia/Dhaka", Username: "reader_name");
        var failed = signedIn with { State = "failed", RequestId = ConnectionId, RequestedAt = now.AddDays(-1) };
        var blocked = signedIn with { State = "blocked", RequestId = WorkspaceId, RequestedAt = now.AddDays(-2) };
        fixture.SignIns = [signedIn, failed, blocked];
        fixture.LosePathOnce = "/api/sign-in-history/received";
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => fixture.Store.ImportSignInsAsync(default));
        Assert.AreEqual(3, fixture.Store.PairingHistory().Count());
        Assert.IsTrue(await fixture.Store.ImportSignInsAsync(default));
        var ack = fixture.Calls.Last();
        Assert.AreEqual(WebWorkspace.Proof(profile.OwnerKey), ack.Bearer);
        Assert.IsTrue(ack.Body.Contains(PairId) && !ack.Body.Contains("reader_name"));
        var history = fixture.Store.PairingHistory().ToArray();
        Assert.AreEqual(3, history.Length);
        Assert.AreEqual("Password matched", history[0].PasswordResult);
        Assert.AreEqual("Password did not match", history[1].PasswordResult);
        Assert.AreEqual("Password matched", history[2].PasswordResult);
        Assert.AreEqual("Blocked", history[2].Result);
        Assert.IsTrue(history.All(h => h.DisplayCode == ""));
        var trusted = new Dictionary<string, WebDevice> { [PairId] = new(PairId, "Browser", default, default, default) };
        var access = PairingHistoryEntry.Resolve(history[0], trusted);
        Assert.IsTrue(access.CanRevoke);
        Assert.IsTrue(access.Matches("reader_NAME 192.0.2 Pixel Dhaka", "Approved", "Phone", now, now, "Password"));
        Assert.IsFalse(access.Matches("", "Approved", "Phone", null, now.AddDays(-1)));
        Assert.IsFalse(access.Matches("", "All results", "Computer", null, null));
        Assert.IsFalse(access.Matches("", "All results", "Phone", null, null, "QR code"));
        Assert.IsFalse(PairingHistoryEntry.Resolve(history[1], trusted).CanRevoke);
        Assert.IsFalse(PairingHistoryEntry.Resolve(history[2], trusted).CanRevoke);
        Assert.IsFalse(PairingHistoryEntry.Resolve(history[0], null).CanRevoke);
        trusted[PairId] = trusted[PairId] with { Revoked = JsonSerializer.SerializeToElement(1) };
        var revoked = PairingHistoryEntry.Resolve(history[0], trusted);
        Assert.IsFalse(revoked.CanRevoke);
        Assert.IsTrue(revoked.Matches("revoked", "Approved", "All devices", null, null));
        Assert.IsTrue(revoked.Matches("", "Revoked", "All devices", null, null));
        var disk = Directory.EnumerateFiles(fixture.DirectoryPath, "*.dpapi", SearchOption.AllDirectories);
        foreach (var path in disk) Assert.IsFalse(Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("reader_name"));
        var calls = fixture.Calls.Count;
        fixture.Store.DeleteHistoryEntries([history[0]]);
        Assert.AreEqual(2, fixture.Store.PairingHistory().Count());
        fixture.Store.DeleteHistoryEntries(history);
        Assert.IsFalse(fixture.Store.PairingHistory().Any());
        Assert.AreEqual(calls, fixture.Calls.Count);
        Assert.ThrowsException<InvalidDataException>(() => fixture.Store.DeleteHistoryEntries(
            [history[0] with { Request = signedIn with { RequestId = ".." } }]));
        await fixture.Store.RevokeDeviceAsync(access.Attempt.DeviceId!, default);
        Assert.AreEqual("/api/devices/" + PairId, fixture.Calls.Last().Path);
        Assert.AreEqual("DELETE", fixture.Calls.Last().Method);
        fixture.SignIns = [signedIn with { Username = "invalid\nuser" }];
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => fixture.Store.ImportSignInsAsync(default));
        Assert.AreEqual("/api/sign-in-history", fixture.Calls.Last().Path);
    }

    [TestMethod]
    public async Task BrowserRequestsAreValidatedSeparatelyAndKeepIndependentHistoryForOneCode()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        var challenge = await fixture.Store.CreatePairingCodeAsync(default);
        var first = new WebPairingStatus("requested", ConnectionId, "Phone", "Android", "Chrome", "192.0.2.1", DateTimeOffset.UtcNow);
        var other = first with { RequestId = PairId, Device = "Tablet", Ip = "192.0.2.2" };
        foreach (var invalid in new[] { first, other with { Device = null }, other with { Browser = "Invalid\nBrowser" },
            other with { Requests = [first] }, other with { RequestId = ".." } })
        {
            fixture.PairingState = new { state = "requested", requests = new[] { first, invalid } };
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => fixture.Store.PairingStatusAsync(challenge, default));
        }
        fixture.PairingState = new { state = "requested", requests = new[] { first, other } };
        var pending = await fixture.Store.PairingStatusAsync(challenge, default);
        CollectionAssert.AreEqual(new[] { first, other }, pending.Candidates);
        foreach (var item in pending.Candidates) fixture.Store.RecordPairing(challenge, item, "Requested");
        fixture.PairingState = new { state = "paired", winnerId = PairId, requests = new[] { first, other } };
        var status = await fixture.Store.PairingStatusAsync(challenge, default);
        foreach (var item in status.Candidates)
            fixture.Store.RecordPairing(challenge, item, item.RequestId == status.WinnerId ? "Paired" : "Declined");
        var history = fixture.Store.PairingHistory().ToDictionary(h => h.Request.RequestId!);
        Assert.AreEqual(2, history.Count);
        Assert.AreEqual("Paired", history[PairId].Result);
        Assert.AreEqual("Declined", history[ConnectionId].Result);
        Assert.AreEqual(history[ConnectionId].DisplayCode, history[PairId].DisplayCode);
        Assert.IsTrue(history.Values.All(h => h.Request.Requests is null));
    }

    [TestMethod]
    public async Task PairingAndPasswordWrapOnlyTheLibraryKey()
    {
        using var fixture = new WorkspaceFixture();
        var profile = await fixture.Enroll();
        var vault = WebWorkspace.Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
        var challenge = await fixture.Store.CreatePairingCodeAsync(default);
        var code = challenge.Code;
        Assert.AreEqual(10, code.Length);
        Assert.IsTrue(code.Any(char.IsLetter) && code.Any(char.IsDigit));
        Assert.AreEqual(WebOrigin + "/", challenge.Website.AbsoluteUri);
        Assert.IsFalse(challenge.QrPayload.Contains(code, StringComparison.Ordinal));
        Assert.IsTrue(challenge.ExpiresAt > DateTimeOffset.UtcNow);
        var pairKey = Rfc2898DeriveBytes.Pbkdf2(code, Encoding.UTF8.GetBytes("CloudInlet pairing code v1\n" + WebOrigin), 600_000, HashAlgorithmName.SHA256, 32);
        Assert.AreEqual(WebOrigin + "/#ci-pair=" + B64(pairKey), challenge.QrPayload);
        var pair = fixture.Calls.Last();
        Assert.AreEqual("/api/pairings", pair.Path);
        Assert.AreEqual(WebWorkspace.Proof(profile.OwnerKey), pair.Bearer);
        Assert.AreEqual(B64(WebWorkspace.Derive("CloudInlet pair v1\n"u8, pairKey)), Read(pair.Body, "proof"));
        Assert.AreEqual(B64(vault), Read(Open(pairKey, Read(pair.Body, "box")), "key"));
        Assert.IsFalse(pair.Body.Contains(B64(profile.OwnerKey), StringComparison.Ordinal));
        Assert.IsFalse(pair.Body.Contains(B64(pairKey), StringComparison.Ordinal));
        Assert.IsFalse(pair.Body.Contains(code, StringComparison.Ordinal));
        Assert.AreEqual("waiting", (await fixture.Store.PairingStatusAsync(challenge, default)).State);
        Assert.IsTrue(JsonDocument.Parse(pair.Body).RootElement.GetProperty("desktopApproval").GetBoolean());
        fixture.PairingState = new { state = "requested", requestId = ConnectionId };
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => fixture.Store.PairingStatusAsync(challenge, default));
        fixture.PairingState = new { state = "requested", requestId = ConnectionId, device = "Phone",
            system = "Android 15", browser = "Chrome 136", ip = "192.0.2.1", requestedAt = DateTimeOffset.UtcNow,
            deviceName = "Chrome on Pixel 8", model = "Pixel 8", language = "en-BD", timeZone = "Asia/Dhaka" };
        var request = await fixture.Store.PairingStatusAsync(challenge, default);
        Assert.AreEqual("Phone", request.Device);
        Assert.AreEqual("Chrome 136", request.Browser);
        Assert.AreEqual("192.0.2.1", request.Ip);
        Assert.AreEqual("Chrome on Pixel 8", request.DeviceName);
        Assert.AreEqual("Pixel 8", request.Model);
        Assert.AreEqual("Asia/Dhaka", request.TimeZone);
        fixture.Store.RecordPairing(challenge, request, "Requested");
        Assert.AreEqual("Hidden until expiry", fixture.Store.PairingHistory().Single().DisplayCode);
        fixture.Store.RecordPairing(challenge, request, "Paired");
        var history = new WebWorkspace(fixture.DirectoryPath, fixture.Client).PairingHistory().Single();
        Assert.AreEqual("Paired", history.Result);
        Assert.AreEqual(code.Insert(5, " "), history.DisplayCode);
        Assert.AreEqual(request, history.Request);
        var audit = Directory.GetFiles(fixture.DirectoryPath, "*.dpapi", SearchOption.AllDirectories).Single(p => p.Contains("pairing-history"));
        var raw = Encoding.UTF8.GetString(File.ReadAllBytes(audit));
        Assert.IsFalse(raw.Contains(code) || raw.Contains("Pixel 8"));
        await fixture.Store.DecidePairingAsync(challenge, request.RequestId!, true, default);
        var decision = fixture.Calls.Last();
        Assert.AreEqual(WebWorkspace.Proof(profile.OwnerKey), decision.Bearer);
        Assert.AreEqual(ConnectionId, Read(decision.Body, "requestId"));
        Assert.IsFalse(decision.Body.Contains(code, StringComparison.Ordinal));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => fixture.Store.DecidePairingAsync(
            challenge with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, ConnectionId, true, default));
        fixture.PairingState = request with { State = "withdrawn" };
        var withdrawn = await fixture.Store.ClosePairingAsync(challenge, default);
        Assert.AreEqual("withdrawn", withdrawn.State);
        Assert.AreEqual("Pixel 8", withdrawn.Model);
        Assert.AreEqual(WebWorkspace.Proof(profile.OwnerKey), fixture.Calls.Last().Bearer);
        Assert.IsFalse(fixture.Calls.Last().Body.Contains(code, StringComparison.Ordinal));
        await fixture.Store.CancelPairingAsync(challenge, default);
        Assert.AreEqual("DELETE", fixture.Calls.Last().Method);
        Assert.AreEqual(WebWorkspace.Proof(profile.OwnerKey), fixture.Calls.Last().Bearer);
        Assert.AreNotEqual(code, (await fixture.Store.CreatePairingCodeAsync(default)).Code);

        const string password = "12345678";
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => fixture.Store.SetAccessModeAsync("reader_1", password[..7], default));
        await fixture.Store.SetAccessModeAsync(" Reader_1 ", password, default);
        var account = fixture.Calls.Last();
        Assert.AreEqual("/api/account", account.Path);
        Assert.AreEqual("reader_1", Read(account.Body, "username"));
        Assert.IsFalse(account.Body.Contains(password, StringComparison.Ordinal));
        var salt = Decode(Read(account.Body, "salt"));
        Assert.AreEqual(16, salt.Length);
        var derived = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 600_000, HashAlgorithmName.SHA256, 64);
        Assert.AreEqual(B64(derived[..32]), Read(account.Body, "loginProof"));
        Assert.AreEqual(B64(vault), Read(Open(derived[32..], Read(account.Body, "box")), "key"));
        Assert.AreEqual("password", (await fixture.Store.AccessModeAsync(default)).Mode);
        Assert.IsTrue(fixture.Store.Load()!.SetupComplete);
        foreach (var savedFile in Directory.EnumerateFiles(fixture.DirectoryPath))
            Assert.AreEqual(-1, File.ReadAllBytes(savedFile).AsSpan().IndexOf(Encoding.UTF8.GetBytes(password)));
        await fixture.Store.SetAccessModeAsync(null, null, default);
        Assert.AreEqual("PUT", fixture.Calls.Last().Method);
        Assert.AreEqual("pairing", (await fixture.Store.AccessModeAsync(default)).Mode);
    }

    [TestMethod]
    public async Task OpeningPublishedFoldersNeverCreatesAPairingGrant()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.Enroll();
        Assert.ThrowsException<InvalidOperationException>(() => fixture.Store.BrowserUri(ConnectionId));
        await fixture.Store.SetAccessModeAsync(null, null, default);
        var location = new TransferLocation("fixture", "account", "bucket", "folder", "library", "My library");
        await fixture.Store.PublishAsync(location, [], default);
        var requestCount = fixture.Calls.Count;
        var passwordUrl = fixture.Store.BrowserUri(ConnectionId);
        Assert.AreEqual(WebOrigin + "/?workspace=" + WorkspaceId + "&location=" + ConnectionId, passwordUrl.AbsoluteUri);
        Assert.AreEqual(requestCount, fixture.Calls.Count);
        var roots = new[] { new WebFolder(location with { Path = "" }, "", ConnectionId),
            new WebFolder(location with { Path = "library/team" }, "", PairId) };
        var item = WebDestination.ForBackup(roots, l => l.AccountId == "account", "scope", "library/team/A + #.pdf", true, false);
        Assert.AreEqual(PairId, item.ConnectionId);
        Assert.AreEqual("A + #.pdf", item.Path);
        var root = WebDestination.ForBackup(roots, _ => true, "scope", "library/team", false, true);
        Assert.AreEqual(ConnectionId, root.ConnectionId);
        Assert.AreEqual("", root.Path);
        var elsewhere = WebDestination.ForBackup(roots, _ => false, "scope", "private/file", true, false);
        Assert.IsNull(elsewhere.ConnectionId);
        Assert.AreEqual("scope", elsewhere.Storage);
        var reveal = fixture.Store.BrowserUri(ConnectionId, item with { ConnectionId = ConnectionId });
        Assert.AreEqual(passwordUrl.Query, reveal.Query);
        Assert.AreEqual("#reveal=A%20%2B%20%23.pdf", reveal.Fragment);
        Assert.AreEqual(requestCount, fixture.Calls.Count);
        Assert.AreEqual(WebOrigin + "/", (await fixture.Store.CreatePairingCodeAsync(default)).Website.AbsoluteUri);
        Assert.ThrowsException<ArgumentException>(() => fixture.Store.BrowserUri("bad&location=other"));
    }

    [TestMethod]
    public async Task RecoveredConnectionUpdatesTheOriginalWithFreshEncryptedGrants()
    {
        using var fixture = new WorkspaceFixture { LosePathOnce = "/api/connections" };
        var profile = await fixture.Enroll();
        var folder = new TransferLocation("mock", "test-account", "container", "folder", "nested", "Folder");
        var file = new WebFile("file", "private.txt", 8, "v1", false, DateTimeOffset.UtcNow,
            "https://objects.example.invalid/private.txt?read=first", DateTimeOffset.UtcNow.AddHours(1));
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => fixture.Store.PublishAsync(folder, [file], default));
        Assert.IsNull(fixture.Store.Load()!.Folders.Single().ConnectionId);
        var refreshed = file with { Version = "v2", Url = "https://objects.example.invalid/private.txt?read=second" };
        await fixture.Store.PublishAsync(folder, [refreshed], default);
        var calls = fixture.Calls.Skip(1).ToList();
        CollectionAssert.AreEqual(new[] { "POST", "POST", "PUT" }, calls.Select(c => c.Method).ToArray());
        Assert.AreEqual(calls[0].Idempotency, calls[1].Idempotency);
        Assert.AreEqual(32, calls[0].Idempotency!.Length);
        Assert.AreEqual("/api/connections/" + ConnectionId, calls[2].Path);
        Assert.IsTrue(calls.All(c => c.Bearer == WebWorkspace.Proof(profile.OwnerKey)));
        Assert.IsTrue(calls.All(c => !c.Body.Contains("private.txt", StringComparison.Ordinal)));
        var box = Read(calls[2].Body, "box");
        var vault = WebWorkspace.Derive("CloudInlet library v1\n"u8, profile.OwnerKey);
        using var catalog = JsonDocument.Parse(Open(vault, box));
        Assert.AreEqual("nested", catalog.RootElement.GetProperty("name").GetString());
        Assert.AreEqual(refreshed.Url, catalog.RootElement.GetProperty("entries")[0].GetProperty("url").GetString());
        Assert.AreEqual(ConnectionId, fixture.Store.Load()!.Folders.Single().ConnectionId);
        await fixture.Store.PublishAsync(folder, [], default);
        var refresh = fixture.Calls.Last();
        Assert.AreEqual("PUT", refresh.Method);
        using var empty = JsonDocument.Parse(Open(vault, Read(refresh.Body, "box")));
        Assert.AreEqual(0, empty.RootElement.GetProperty("entries").GetArrayLength());
        Assert.IsFalse(empty.RootElement.TryGetProperty("expiresAt", out _));
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('/', '_').Replace('+', '-');
    private static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('_', '/').Replace('-', '+').PadRight((value.Length + 3) / 4 * 4, '='));
    private static string Open(byte[] key, string box)
    {
        var sealedBytes = Decode(box);
        var result = new byte[sealedBytes.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(sealedBytes.AsSpan(0, 12), sealedBytes.AsSpan(12, result.Length), sealedBytes.AsSpan(12 + result.Length), result, "CloudInlet vault v1"u8);
        return Encoding.UTF8.GetString(result);
    }
    private static string Read(string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(property).GetString()!;
    }

    private sealed record Request(string Method, string Path, string Body, string? Bearer, string? Idempotency);
    private sealed class WorkspaceFixture : HttpMessageHandler
    {
        public readonly string DirectoryPath = Directory.CreateTempSubdirectory("CloudInlet-Web-Test-").FullName;
        public readonly List<Request> Calls = [];
        public readonly HttpClient Client;
        public readonly WebWorkspace Store;
        public Func<string, object>? ActivityResponse;
        public string? LosePathOnce;
        public WebPairingStatus[] SignIns = [];
        public object PairingState = new { state = "waiting" };
        private string _mode = "pairing";
        public WorkspaceFixture()
        {
            Client = new(this, disposeHandler: false);
            Store = new(DirectoryPath, Client);
        }
        public Task<WebProfile> Enroll() => Store.EnrollAsync(WebOrigin, "", default);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add(new(request.Method.Method, path, body, request.Headers.Authorization?.Parameter,
                request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null));
            if (LosePathOnce == path) { LosePathOnce = null; throw new HttpRequestException("Lost test acknowledgement."); }
            if (path == "/api/account") _mode = "password";
            if (path == "/api/access-mode" && request.Method == HttpMethod.Put) _mode = "pairing";
            object response = path switch
            {
                "/api/sign-in-history" => new { available = true, events = SignIns },
                "/api/sign-in-history/received" => new { received = true },
                "/api/devices/" + PairId => new { revoked = true },
                "/api/shares" => new { id = PairId },
                _ when path == "/api/shares/" + PairId + "/short" => new { id = PairId },
                "/api/workspaces" => new { id = WorkspaceId },
                "/api/live-connections" => new { id = ConnectionId },
                "/api/changes/" + ConnectionId + "/activity" => ActivityResponse?.Invoke(body) ?? new { watching = true },
                "/api/pairings" => new { id = PairId, expiresAt = DateTimeOffset.UtcNow.AddMinutes(5) },
                "/api/pairings/" + PairId + "/status" => PairingState,
                "/api/pairings/" + PairId + "/close" => PairingState,
                "/api/pairings/" + PairId + "/decision" => new { state = "approved" },
                "/api/pairings/" + PairId => new { discarded = true },
                "/api/account" or "/api/access-mode" => new { mode = _mode, username = _mode == "password" ? "reader_1" : null },
                "/api/connections" or "/api/connections/" + ConnectionId => new { id = ConnectionId },
                _ => throw new InvalidOperationException("Unexpected test request.")
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(response, response.GetType()) };
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Client.Dispose(); Directory.Delete(DirectoryPath, recursive: true); }
            base.Dispose(disposing);
        }
    }
}
