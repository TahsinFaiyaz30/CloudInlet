using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.B2;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows.Drives;
using CloudInlet.Connectors;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class ConnectorDriveTests
{
    private static TransferEntry FileEntry(string path) =>
        new("id-" + path, path, "v1", 10, DateTimeOffset.UnixEpoch);

    private sealed class Source(Endpoint endpoint, TransferEntry entry) : ITransferSourceFile
    {
        public TransferEntry Entry => entry;
        public Task ValidateAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref endpoint.Validations) == 2 && endpoint.Changed) throw new IOException("Version changed");
            return Task.CompletedTask;
        }
        public Task<Stream> OpenReadAsync(long offset, long length, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            endpoint.Requests.Add((entry.Id, offset, length));
            return Task.FromResult<Stream>(new MemoryStream(Enumerable.Repeat(endpoint.Value, (int)length).ToArray()));
        }
    }

    // This endpoint deliberately has only the original, recursive discovery API.
    private sealed class Endpoint(string account = "one", byte value = 42) : ITransferEndpoint
    {
        public byte Value => value;
        public bool Changed;
        public int Validations;
        public int Pages;
        public readonly System.Collections.Concurrent.ConcurrentBag<(string, long, long)> Requests = [];
        public TransferLocation Location { get; init; } = new("example", account, "bucket", "", "", "Example");
        public Func<string?, TransferDiscoveryPage> Page = cursor => cursor is null
            ? new([FileEntry("Docs/Report.txt"), FileEntry("aux.csv"), FileEntry("../escape"),
                FileEntry(".cloudinlet/trash/private"), FileEntry("hidden:stream")], "next")
            : new([FileEntry("Top.txt"), FileEntry("Docs/Archive/file"), FileEntry("desktop.ini")], null);
        public Task<TransferDiscoveryPage> DiscoverAsync(string? cursor = null, CancellationToken cancellationToken = default)
        {
            Pages++;
            return Task.FromResult(Page(cursor));
        }
        public ITransferSourceFile OpenSource(TransferEntry entry) => new Source(this, entry);
        public Task<TransferFolderPage> BrowseFoldersAsync(string? cursor, CancellationToken token) => throw new AssertFailedException();
        public Task<TransferReceipt?> ReconcileAsync(TransferUploadRequest request, ITransferSourceFile source,
            TransferCheckpoint? checkpoint, CancellationToken token) => throw new AssertFailedException();
        public Task<TransferReceipt> UploadAsync(TransferUploadRequest request, ITransferSourceFile source,
            TransferCheckpoint? checkpoint, Func<TransferCheckpoint, CancellationToken, Task> saveCheckpoint,
            IProgress<TransferProgress>? progress, CancellationToken token) => throw new AssertFailedException();
        public Task VerifyAsync(TransferReceipt receipt, ITransferSourceFile source, CancellationToken token) => throw new AssertFailedException();
        public Task DeleteSourceAsync(TransferEntry entry, CancellationToken token) => throw new AssertFailedException();
    }

    private const ConnectorCapabilities Read = ConnectorCapabilities.Browse | ConnectorCapabilities.Read;
    private const ConnectorCapabilities Full = Read | ConnectorDrive.WriteCapabilities | ConnectorCapabilities.DeleteExactVersion;

    [TestMethod]
    public void DriveLabelsUseTheSelectedRootAndFolderAcrossConnectors()
    {
        var location = new TransferLocation("example", "private-account", "private-container", "", "", "team-photos");
        Assert.AreEqual("team-photos", ConnectorDrive.DisplayLabel(location));
        Assert.AreEqual("Work archive", ConnectorDrive.DisplayLabel(location with { Path = "2026/Archive/" }, " Work archive "));
        Assert.AreEqual("team-photos", ConnectorDrive.DisplayLabel(location, "<>:"));
        Assert.AreEqual("team-photos · Archive", ConnectorDrive.DisplayLabel(location with { Path = "2026/Archive/" }));
        Assert.AreEqual("team-photos", ConnectorDrive.DisplayLabel(location with { Path = "team-photos/" }));
        Assert.AreEqual("CloudInlet", ConnectorDrive.DisplayLabel(location with { DisplayName = "\n<>:\u202e" }));
        Assert.AreEqual("Photos & Docs", ConnectorDrive.DisplayLabel(location with { DisplayName = " Photos & Docs " }));
    }

    [TestMethod]
    public async Task StartupChecksOnlyTheFirstDirectoryPage()
    {
        var endpoint = new Endpoint();
        await new ConnectorDrive(endpoint, Read).CheckAccessAsync(default);
        Assert.AreEqual(1, endpoint.Pages);
        Assert.AreEqual(0, endpoint.Requests.Count);
    }

    [TestMethod]
    public async Task LegacyDiscoveryTraversesPagesAndExposesOnlySafeDirectChildren()
    {
        var endpoint = new Endpoint();
        var drive = new ConnectorDrive(endpoint, Read);
        var items = await drive.ListAsync(drive.Root, default);
        CollectionAssert.AreEqual(new[] { "Docs", "Top.txt" }, items.Select(x => x.RelativePath).ToArray());
        Assert.AreEqual(2, endpoint.Pages);
        var folder = await drive.FindAsync("docs", default);
        var nested = await drive.ListAsync(folder!, default);
        CollectionAssert.AreEqual(new[] { "Docs/Archive", "Docs/Report.txt" }, nested.Select(x => x.RelativePath).ToArray());
        Assert.AreEqual(0, endpoint.Requests.Count);
        foreach (var path in new[] { "../escape", @"Docs\Report.txt", "hidden:stream", ".cloudinlet/trash/private" })
            await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(() => drive.FindAsync(path, default));
    }

    [TestMethod]
    public async Task IdenticalPathsOnSeparateAccountsReadOnlyTheRequestedRangeOfTheirOwnVersion()
    {
        foreach (var endpoint in new[] { new Endpoint("first", 21), new Endpoint("second", 42) })
        {
            var drive = new ConnectorDrive(endpoint, Read);
            var file = await drive.FindAsync("docs/report.TXT", default);
            using var bytes = new MemoryStream();
            await drive.ReadAsync(file!, 6, 4, bytes, default);
            CollectionAssert.AreEqual(Enumerable.Repeat(endpoint.Value, 4).ToArray(), bytes.ToArray());
            Assert.AreEqual(("id-Docs/Report.txt", 6L, 4L), endpoint.Requests.Single());
            Assert.AreEqual(2, endpoint.Validations);
        }
    }

    [TestMethod]
    public async Task ChangedOrCancelledReadsNeverReportSuccessfulBytes()
    {
        var drive = new ConnectorDrive(new Endpoint { Changed = true }, Read);
        using var bytes = new MemoryStream();
        var file = FileEntry("Top.txt");
        await Assert.ThrowsExceptionAsync<IOException>(() => drive.ReadAsync(file, 0, 4, bytes, default));
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => drive.FindAsync("Top.txt", new(true)));
        Assert.AreEqual(0L, bytes.Length);
    }

    [TestMethod]
    public async Task AmbiguousNamesAndLoopingPagesFailClosed()
    {
        var source = new Endpoint { Page = _ => new([FileEntry("file"), FileEntry("FILE")], null) };
        var drive = new ConnectorDrive(source, Read);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => drive.ListAsync(drive.Root, default));
        source.Page = _ => new([FileEntry("Docs/first"), FileEntry("docs/second")], null);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => drive.ListAsync(drive.Root, default));
        source.Page = _ => new([], "same");
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => drive.ListAsync(drive.Root, default));
    }

    private static HttpClient Redirector(DriveRuntime host)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(host.Address) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Microsoft-WebDAV-MiniRedir/10.0.26100");
        return client;
    }

    [TestMethod]
    public async Task ReadOnlyEndpointRejectsMutationsBeforeContactingProviderAndProtectsShare()
    {
        var endpoint = new Endpoint();
        await using var host = new DriveRuntime('X', new ConnectorDrive(endpoint, Read));
        host.StartListener();
        using var http = Redirector(host);
        foreach (var method in new[] { "PUT", "MOVE", "DELETE", "COPY", "MKCOL" })
        {
            using var response = await http.SendAsync(new(new(method), "Top.txt"));
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        }
        var root = await http.SendAsync(new(new("PROPFIND"), "/"));
        var serviceXml = await root.Content.ReadAsStringAsync();
        Assert.IsFalse(serviceXml.Contains(http.BaseAddress!.AbsolutePath));
        Assert.IsFalse(serviceXml.Contains("Example"));
        using var mounted = await http.SendAsync(new(new("PROPFIND"), "") { Headers = { { "Depth", "0" } } });
        StringAssert.Contains(await mounted.Content.ReadAsStringAsync(), ">Example<");
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/other/Top.txt")).StatusCode);
        Assert.IsFalse((await http.GetAsync("Docs%2FReport.txt")).IsSuccessStatusCode);
        Assert.AreEqual(0, endpoint.Pages);
        using var request = new HttpRequestMessage(HttpMethod.Get, "Top.txt");
        request.Headers.Range = new(6, 9);
        using var range = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.AreEqual(4, (await range.Content.ReadAsByteArrayAsync()).Length);
        http.DefaultRequestHeaders.Add("Origin", "http://example.invalid");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync("Top.txt")).StatusCode);
    }

    // Stand-in for an independently supplied storage plugin. The local adapter
    // requires a digest for exact deletion, so expose it in the test inventory.
    private sealed class TestStorage(string directory) : ITransferEndpoint, ITransferFolderCleanup
    {
        private readonly LocalTransferEndpoint _files = new(LocalTransferEndpoint.ForFolder(directory));
        public TransferLocation Location => _files.Location;
        public bool RejectVerification;
        public async Task<TransferDiscoveryPage> DiscoverAsync(string? cursor = null, CancellationToken token = default)
        {
            var page = await _files.DiscoverAsync(cursor, token);
            return new(page.Entries.Select(entry => entry.IsFolder ? entry : entry with
            {
                Sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(Path.Combine(directory, entry.RelativePath))))
            }).ToArray(), page.NextCursor);
        }
        public Task<TransferFolderPage> BrowseFoldersAsync(string? cursor, CancellationToken token) =>
            _files.BrowseFoldersAsync(cursor, token);
        public ITransferSourceFile OpenSource(TransferEntry entry) => _files.OpenSource(entry);
        public Task<TransferReceipt?> ReconcileAsync(TransferUploadRequest request, ITransferSourceFile source,
            TransferCheckpoint? checkpoint, CancellationToken token) => _files.ReconcileAsync(request, source, checkpoint, token);
        public async Task<TransferReceipt> UploadAsync(TransferUploadRequest request, ITransferSourceFile source,
            TransferCheckpoint? checkpoint, Func<TransferCheckpoint, CancellationToken, Task> saveCheckpoint,
            IProgress<TransferProgress>? progress, CancellationToken token)
        {
            var receipt = await _files.UploadAsync(request, source, checkpoint, saveCheckpoint, progress, token);
            // The local adapter keeps replaced versions next to the file. Model cloud
            // storage by retaining those versions outside the visible subdirectory.
            if (receipt.Data?.GetValueOrDefault("recoveryRelativePath") is { } relative &&
                relative.Contains('/') && relative.EndsWith("/.CloudBay-transfer-" + request.OperationId + ".original", StringComparison.Ordinal))
                File.Move(Path.Combine(directory, relative), Path.Combine(directory, Path.GetFileName(relative)));
            return receipt;
        }
        public Task VerifyAsync(TransferReceipt receipt, ITransferSourceFile source, CancellationToken token) =>
            RejectVerification ? throw new IOException("Simulated verification failure") : _files.VerifyAsync(receipt, source, token);
        public Task DeleteSourceAsync(TransferEntry entry, CancellationToken token) => _files.DeleteSourceAsync(entry, token);
        public Task<bool> RemoveMovedFolderAsync(TransferEntry entry, CancellationToken token)
        {
            var target = Path.GetFullPath(Path.Combine(directory, entry.RelativePath));
            Assert.IsTrue(target.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            Directory.Delete(target, false);
            return Task.FromResult(true);
        }
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task B2TrashMoveRequiresAConfirmedCopyBeforeRetiringTheExactVersion(bool replaceDestination)
    {
        using var server = new B2TransferEndpointTests.Server();
        server.Seed("original", "bucket", "docs/report.bin", 127, B2TransferEndpointTests.Server.Digest(127));
        ListFixtureFiles(server);
        using var store = new B2CloudStore(new B2TransferEndpointTests.Handler(server));
        await store.ConnectAsync(new("fixture", "fixture"));
        var location = new TransferLocation("b2", "account", "bucket", "", "docs", "Docs");
        await store.OpenWindowsSyncAsync(location, default);
        var original = await store.GetCurrentObjectAsync("bucket", "docs/report.bin", default);
        await store.DeleteReviewedAsync("bucket", original!, false, null, default);
        var trash = new List<CloudObject>();
        await foreach (var item in store.ListTrashAsync("bucket", "docs/")!) trash.Add(item.File);
        var file = trash.Single() with { IsTrashPlaceholder = true };
        var operation = new string('7', 64);
        const string target = "docs/other/report.bin";
        await Assert.ThrowsExceptionAsync<IOException>(() => store.CopyForMoveAsync("bucket", file, "other/outside.bin", operation, null, default));
        await Assert.ThrowsExceptionAsync<IOException>(() => store.CopyForMoveAsync("bucket", file with { FileId = "wrong" }, target, operation, null, default));
        var restored = await store.CopyForMoveAsync("bucket", file, target, operation, null, default);
        Assert.IsTrue(server.Files.ContainsKey(file.FileId));
        Assert.AreEqual(2, server.CopyCalls);
        Assert.IsFalse(restored.IsTrashPlaceholder);
        Assert.AreEqual(restored.FileId, (await store.CopyForMoveAsync("bucket", file, target, operation, null, default)).FileId);
        if (replaceDestination)
        {
            server.Seed("replacement", "bucket", target, 123, B2TransferEndpointTests.Server.Digest(123));
            await Assert.ThrowsExceptionAsync<IOException>(() => store.FinishMoveAsync("bucket", file, restored, operation, default));
            Assert.IsTrue(server.Files.ContainsKey(file.FileId));
        }
        else
        {
            await store.FinishMoveAsync("bucket", file, restored, operation, default);
            Assert.IsFalse(server.Files.ContainsKey(file.FileId));
            Assert.IsTrue(server.Files.ContainsKey(restored.FileId));
            Assert.AreEqual(restored.FileId, (await store.CopyForMoveAsync("bucket", file, target, operation, null, default)).FileId);
            await store.FinishMoveAsync("bucket", file, restored, operation, default);
        }
        Assert.AreEqual(2, server.CopyCalls);
        Assert.AreEqual(0, server.DownloadCalls);
        Assert.AreEqual(0, server.UploadCalls);
    }

    private static void ListFixtureFiles(B2TransferEndpointTests.Server server)
    {
        server.ListOverride = body =>
        {
            var prefix = body.GetProperty("prefix").GetString()!;
            var files = server.Files.Values.Select(obj => JsonSerializer.SerializeToElement(obj))
                .Where(obj => obj.GetProperty("fileName").GetString()!.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(obj => obj.GetProperty("fileName").GetString(), StringComparer.Ordinal)
                .Take(body.GetProperty("maxFileCount").GetInt32()).ToArray();
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { files, nextFileName = (string?)null })) };
        };
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DriveMoveOnlyResumesAnInterruptedOperationAfterQuit(bool quit)
    {
        using var server = new B2TransferEndpointTests.Server();
        server.Seed("original", "bucket", "docs/report.bin", 127, B2TransferEndpointTests.Server.Digest(127));
        ListFixtureFiles(server);
        using var store = new B2CloudStore(new B2TransferEndpointTests.Handler(server));
        await store.ConnectAsync(new("fixture", "fixture"));
        var location = new TransferLocation("b2", "account", "bucket", "", "docs", "Docs");
        var binding = await store.OpenWindowsSyncAsync(location, default);
        using var stop = new CancellationTokenSource();
        var work = Directory.CreateTempSubdirectory("CloudInlet-Drive-");
        try
        {
            var drive = new ConnectorDrive(store.OpenEndpoint(location), Full, () => false, binding)
            {
                WorkDirectory = work.FullName, Shutdown = stop.Token,
                DeletionChanged = (_, snapshot) =>
                {
                    if (snapshot?.Transfers.SingleOrDefault() is not { OperationLabel: "Finishing the move" } row) return;
                    if (quit) stop.Cancel(); else row.Control!.Cancel();
                }
            };
            var entry = await drive.FindAsync("report.bin", default);
            try { await drive.TransferAsync(entry!, "result.bin", null, true, stop.Token); Assert.Fail(); }
            catch (OperationCanceledException) { }
            Assert.AreEqual(1, server.CopyCalls);
            Assert.AreEqual(quit, File.Exists(Path.Combine(work.FullName, "pending.dat")));
            Assert.IsFalse(server.HiddenVersions.ContainsKey("docs/report.bin"));
            var restarted = new ConnectorDrive(store.OpenEndpoint(location), Full, () => false, binding)
                { WorkDirectory = work.FullName };
            await restarted.ResumePendingAsync(default);
            Assert.IsFalse(server.HiddenVersions.ContainsKey("docs/report.bin"));
            Assert.AreEqual(!quit, server.Files.ContainsKey("original"));
            Assert.IsFalse(File.Exists(Path.Combine(work.FullName, "pending.dat")));
            Assert.AreEqual(1, server.CopyCalls);
            Assert.AreEqual(0, server.DownloadCalls);
            Assert.AreEqual(0, server.UploadCalls);
        }
        finally { work.Delete(true); }
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ObjectFolderTransferAndTrashPreserveSelectionAndEmptyFolders(bool move)
    {
        using var server = new B2TransferEndpointTests.Server();
        foreach (var (name, size) in new[] { ("tree/report.bin", 127), ("tree/sub/a", 125),
                     ("tree/sub/empty/", 0), ("tree-other/file.bin", 42) })
            server.Seed(name.Replace("/", "-"), "bucket", "docs/parent/" + name, size, B2TransferEndpointTests.Server.Digest(size));
        ListFixtureFiles(server);
        using var store = new B2CloudStore(new B2TransferEndpointTests.Handler(server));
        await store.ConnectAsync(new("fixture", "fixture"));
        var location = new TransferLocation("b2", "account", "bucket", "", "docs", "Docs");
        var binding = await store.OpenWindowsSyncAsync(location, default);
        var events = new List<ActivityEvent>();
        var drive = new ConnectorDrive(store.OpenEndpoint(location), Full, () => false, binding, () => store.OpenEndpoint(location))
        {
            DeletionFinished = events.Add
        };
        var folder = new TransferEntry("", "parent/tree", "", 0, DateTimeOffset.UtcNow, IsFolder: true);
        await drive.TransferAsync(folder, "renamed", null, move, default);
        Assert.AreEqual(0, server.HiddenVersions.Count);
        Assert.AreEqual(move ? 3 : 0, server.DeleteCalls);
        var keys = new List<string>();
        await foreach (var file in store.ListCurrentAsync("bucket", "docs/renamed/", default)) keys.Add(file.Key);
        CollectionAssert.AreEquivalent(new[] { "docs/renamed/report.bin", "docs/renamed/sub/a", "docs/renamed/sub/empty/" }, keys);
        await drive.DeleteAsync(folder with { RelativePath = "renamed" }, default);
        var receipts = new List<TrashOrigin>();
        await foreach (var item in store.ListTrashAsync("bucket", "docs/", default)!) receipts.Add(item.File.TrashOrigin!);
        Assert.AreEqual(3, receipts.Count);
        Assert.IsTrue(receipts.All(origin => origin.Folder == "renamed" && origin.Group is not null));
        Assert.AreEqual(1, receipts.Select(origin => origin.Group).Distinct().Count());
        Assert.IsTrue(server.Files.ContainsKey("tree-other-file.bin"));
        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(6, server.CopyCalls);
        Assert.AreEqual(0, server.DownloadCalls);
        Assert.AreEqual(0, server.UploadCalls);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MountedFolderMoveReusesVerifiedCopiesAfterShutdownButRespectsStop(bool shutdown)
    {
        using var server = new B2TransferEndpointTests.Server();
        for (int i = 0; i < 12; i++)
            server.Seed("file" + i, "bucket", $"docs/tree/file{i}", 10, B2TransferEndpointTests.Server.Digest(10));
        ListFixtureFiles(server);
        using var store = new B2CloudStore(new B2TransferEndpointTests.Handler(server));
        await store.ConnectAsync(new("fixture", "fixture"));
        var location = new TransferLocation("b2", "account", "bucket", "", "docs", "Docs");
        var binding = await store.OpenWindowsSyncAsync(location, default);
        using var stop = new CancellationTokenSource();
        var work = Directory.CreateTempSubdirectory();
        try
        {
            var drive = new ConnectorDrive(store.OpenEndpoint(location), Full, () => false, binding)
            {
                WorkDirectory = work.FullName, Shutdown = stop.Token,
                DeletionChanged = (_, snapshot) =>
                {
                    if (snapshot?.DeletionItem is not { OperationLabel: "Finishing the move" } row) return;
                    if (shutdown) stop.Cancel(); else row.Control!.Cancel();
                }
            };
            var folder = new TransferEntry("", "tree", "", 0, DateTimeOffset.UtcNow, IsFolder: true);
            try { await drive.TransferAsync(folder, "next", null, true, stop.Token); Assert.Fail(); }
            catch (OperationCanceledException) { }
            Assert.AreEqual(12, server.CopyCalls);
            Assert.AreEqual(0, server.HiddenVersions.Count);
            Assert.AreEqual(shutdown, File.Exists(Path.Combine(work.FullName, "folder.dat")));
            var restarted = new ConnectorDrive(store.OpenEndpoint(location), Full, () => false, binding)
                { WorkDirectory = work.FullName };
            await restarted.ResumePendingAsync(default);
            Assert.AreEqual(0, server.HiddenVersions.Count);
            Assert.AreEqual(shutdown ? 12 : 0, server.DeleteCalls);
            Assert.IsFalse(File.Exists(Path.Combine(work.FullName, "folder.dat")));
            Assert.AreEqual(12, server.CopyCalls);
            Assert.AreEqual(0, server.DownloadCalls);
            Assert.AreEqual(0, server.UploadCalls);
        }
        finally { work.Delete(true); }
    }

    [DataTestMethod]
    [DataRow(4_230_000_007L)]
    [DataRow(5_000_000_007L)]
    public async Task ObjectStorageUsesServerCopyAndHonorsTheCurrentTrashPreference(long length)
    {
        using var server = new B2TransferEndpointTests.Server();
        server.Seed("original", "bucket", "docs/report.bin", 127, B2TransferEndpointTests.Server.Digest(127));
        ListFixtureFiles(server);
        using var store = new B2CloudStore(new B2TransferEndpointTests.Handler(server));
        await store.ConnectAsync(new("fixture", "fixture"));
        var location = new TransferLocation("b2", "account", "bucket", "", "docs", "Docs");
        var binding = await store.OpenWindowsSyncAsync(location, default);
        bool permanent = false;
        var updates = new List<SyncSnapshot?>();
        var drive = new ConnectorDrive(store.OpenEndpoint(location), Full, () => permanent, binding, () => store.OpenEndpoint(location))
        {
            DeletionChanged = (_, snapshot) => updates.Add(snapshot)
        };
        var original = await drive.FindAsync("report.bin", default);
        await drive.TransferAsync(original!, "renamed.bin", null, true, default);
        Assert.AreEqual(1, server.CopyCalls);
        Assert.IsFalse(server.HiddenVersions.ContainsKey("docs/report.bin"));
        Assert.IsFalse(server.Files.ContainsKey("original"));
        Assert.IsTrue(updates.OfType<SyncSnapshot>().SelectMany(s => s.Transfers).Any(item =>
            item.RelativePath == "renamed.bin" && item.Kind == ActivityKind.Move && item.Control is not null));
        Assert.IsNull(updates.Last());
        updates.Clear();
        Assert.IsNull(await drive.FindAsync("report.bin", default));
        var renamed = await drive.FindAsync("renamed.bin", default);
        await drive.DeleteAsync(renamed!, default);
        Assert.IsTrue(updates.Any(s => s?.Deletion?.Stage == CloudDeletionStage.VerifyingTrash && s.Message.Contains("renamed.bin")));
        var live = updates.OfType<SyncSnapshot>().Select(s => s.DeletionItem!).ToList();
        Assert.IsTrue(live.All(item => item.RelativePath == "renamed.bin" && item.Kind == ActivityKind.Delete && item.Deletion is not null));
        Assert.AreEqual(1, live.Select(item => item.Id).Distinct().Count());
        Assert.IsNull(updates.Last());
        updates.Clear();
        Assert.AreEqual(2, server.CopyCalls);
        Assert.IsNull(await drive.FindAsync("renamed.bin", default));
        var trash = JsonSerializer.SerializeToElement(server.Files.Single().Value);
        StringAssert.StartsWith(trash.GetProperty("fileName").GetString(), "docs/.cloudinlet/trash/v1/");
        permanent = true;
        server.Seed("next", "bucket", "docs/another.bin", 127, B2TransferEndpointTests.Server.Digest(127));
        await drive.DeleteAsync((await drive.FindAsync("another.bin", default))!, default);
        Assert.IsTrue(updates.Any(s => s?.Deletion?.VersionsDeleted == 1));
        Assert.IsNull(updates.Last());
        Assert.AreEqual(2, server.CopyCalls);
        Assert.AreEqual(0, server.DownloadCalls);
        Assert.AreEqual(0, server.UploadCalls);
        Assert.AreEqual(1, server.Files.Count);
        Assert.IsFalse(server.Files.ContainsKey("next"));

        permanent = false;
        updates.Clear();
        server.Seed("big", "bucket", "docs/big.bin", length, null);
        await drive.DeleteAsync((await drive.FindAsync("big.bin", default))!, default);
        var confirmed = updates.Select(s => s?.Deletion)
            .Where(p => p is { Stage: CloudDeletionStage.CopyingToTrash, BytesCopied: > 0 })
            .Select(p => p!.BytesCopied).ToArray();
        Assert.IsTrue(confirmed.Length > 1);
        Assert.AreEqual(server.PartCopyCalls, confirmed.Length);
        CollectionAssert.AreEqual(confirmed.Distinct().Order().ToArray(), confirmed);
        Assert.AreEqual(length, confirmed.Last());
        Assert.IsNull(updates.Last());
        Assert.IsFalse(server.Files.ContainsKey("big"));
        Assert.AreEqual(0, server.DownloadCalls);
        Assert.AreEqual(0, server.UploadCalls);
    }

    [TestMethod]
    public async Task FailureToVerifyDestinationKeepsEntireSource()
    {
        var directory = Directory.CreateTempSubdirectory("CloudInlet-drive-copy-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "keep.txt"), "CloudInlet");
            var drive = new ConnectorDrive(new TestStorage(directory.FullName) { RejectVerification = true }, Full);
            var source = await drive.FindAsync("keep.txt", default);
            await Assert.ThrowsExceptionAsync<IOException>(() => drive.TransferAsync(source!, "new.txt", null, true, default));
            Assert.AreEqual("CloudInlet", File.ReadAllText(Path.Combine(directory.FullName, "keep.txt")));
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    [Timeout(90000)]
    public async Task NativeTemporaryDriveReadsPastesMovesRenamesDeletesAndEjects()
    {
        var letter = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(DriveRuntime.IsAvailable);
        if (letter == default) Assert.Inconclusive("This session has no free drive letters.");
        var folder = Directory.CreateTempSubdirectory("CloudInlet-drive-test-");
        string Stored(string name) => Path.Combine(folder.FullName, name);
        string Mapped(string name) => Path.Combine(letter + @":\", name);
        try
        {
            var unique = Guid.NewGuid().ToString("N");
            File.WriteAllText(Stored("source.txt"), unique);
            var drive = new ConnectorDrive(new TestStorage(folder.FullName), Full);
            await using (var host = new DriveRuntime(letter, drive))
            {
                await host.ConnectAsync(default);
                Assert.AreEqual(unique, File.ReadAllText(Mapped("source.txt")));
                // The Windows WebClient exposes a trailing NUL in .NET directory enumerations.
                CollectionAssert.Contains(Directory.GetFiles(Mapped("")).Select(x => x.TrimEnd('\0')).ToArray(), Mapped("source.txt"));
                File.Copy(Stored("source.txt"), Mapped("paste here.txt"));
                Assert.AreEqual(unique, File.ReadAllText(Stored("paste here.txt")));
                File.Move(Mapped("paste here.txt"), Mapped("renamed.txt"));
                Assert.IsFalse(File.Exists(Stored("paste here.txt")));
                Assert.AreEqual(unique, File.ReadAllText(Stored("renamed.txt")));
                Directory.CreateDirectory(Mapped("Subfolder"));
                File.Move(Mapped("renamed.txt"), Mapped("Subfolder/final.txt"));
                Assert.AreEqual(unique, File.ReadAllText(Stored("Subfolder/final.txt")));
                Assert.IsFalse(File.Exists(Stored("renamed.txt")));
                File.Delete(Mapped("Subfolder/final.txt"));
                Assert.IsFalse(File.Exists(Stored("Subfolder/final.txt")));
                File.WriteAllText(Mapped("Subfolder/test.txt"), "first");
                Assert.AreEqual("first", File.ReadAllText(Stored("Subfolder/test.txt")));
                File.WriteAllText(Mapped("Subfolder/test.txt"), "changed");
                Assert.AreEqual("changed", File.ReadAllText(Stored("Subfolder/test.txt")));
                Directory.Move(Mapped("Subfolder"), Mapped("Renamed"));
                Assert.AreEqual("changed", File.ReadAllText(Stored("Renamed/test.txt")));
                Assert.IsFalse(Directory.Exists(Stored("Subfolder")));
                File.Delete(Mapped("Renamed/test.txt"));
                Directory.Delete(Mapped("Renamed"));
                Assert.IsFalse(Directory.Exists(Stored("Renamed")));
                await host.EjectAsync();
            }
            Assert.IsTrue(SpinWait.SpinUntil(() => DriveRuntime.IsAvailable(letter), TimeSpan.FromSeconds(5)));
        }
        finally { folder.Delete(true); }
    }

    private static async Task CheckExplorerLabelAsync(char letter, string expected)
    {
        // A private view of the Shell cache in the writing process is insufficient.
        // Query This PC from a separate STA without printing the mapping address.
        var start = new System.Diagnostics.ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-STA", "-Command",
                "$ErrorActionPreference='Stop'; $shell=New-Object -ComObject Shell.Application; " +
                "$label=$shell.NameSpace(17).ParseName($env:CLOUDINLET_TEST_DRIVE).Name; " +
                "if (!$label.Contains($env:CLOUDINLET_TEST_LABEL) -or $label.Contains('CloudInlet-')) { exit 1 }" }
        };
        start.Environment["CLOUDINLET_TEST_DRIVE"] = letter + ":";
        start.Environment["CLOUDINLET_TEST_LABEL"] = expected;
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(0, process.ExitCode, "Another process must see the saved label in This PC.");
    }

    [TestMethod]
    [Timeout(90000)]
    public async Task NativeExplorerNamesTheSelectedLocationWhenReusingALetter()
    {
        var letter = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(DriveRuntime.IsAvailable);
        if (letter == default) Assert.Inconclusive("This session has no free drive letters.");
        foreach (var name in new[] { "Team photos", "Project B" })
        {
            var endpoint = new Endpoint { Location = new("example", "one", "bucket", "", "", name) };
            await using var host = await DriveRuntime.MountAsync(letter, new(endpoint, Read), default);
            Assert.AreEqual(DriveType.Network, new DriveInfo(letter + @":\").DriveType);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
            string display = shell.NameSpace(17).ParseName(letter + ":").Name;
            Assert.IsTrue(display.Contains(name) && !display.Contains("CloudInlet-"), "Explorer must show the location without the private mapping name.");
            await CheckExplorerLabelAsync(letter, name);
            await host.RefreshLabelAsync(name + " renamed", default);
            await CheckExplorerLabelAsync(letter, name + " renamed");
            Assert.IsTrue(host.Connected);
        }
    }

    [TestMethod]
    public void EjectRetriesOnlyTransientBusyResponsesWithoutForcing()
    {
        var replies = new Queue<int>([2401, 2404, 0]);
        var waits = new List<int>();
        DriveRuntime.DisconnectMapping(() => true, force =>
        {
            Assert.IsFalse(force);
            return replies.Dequeue();
        }, false, waits.Add);
        Assert.AreEqual(0, replies.Count);
        Assert.AreEqual(2, waits.Count);
    }

    [TestMethod]
    public void EjectLeavesBusyDriveMountedAndReportsOtherErrorsImmediately()
    {
        var waits = new List<int>();
        Assert.ThrowsException<IOException>(() => DriveRuntime.DisconnectMapping(() => true, force =>
        {
            Assert.IsFalse(force);
            return 2401;
        }, false, waits.Add));
        Assert.IsTrue(waits.Sum() is > 0 and < 2000);
        var error = Assert.ThrowsException<System.ComponentModel.Win32Exception>(() =>
            DriveRuntime.DisconnectMapping(() => true, _ => 5, false, _ => Assert.Fail("Unexpected retry")));
        Assert.AreEqual(5, error.NativeErrorCode);
    }

    [TestMethod]
    public void EjectStopsWhenAnotherMappingTakesTheLetter()
    {
        var owned = true;
        var attempts = 0;
        DriveRuntime.DisconnectMapping(() => owned, _ => { attempts++; return 2404; }, false, _ => owned = false);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    [Timeout(90000)]
    public async Task NativeTwoAccountsUseIndependentLettersAndEjectSeparately()
    {
        var letters = "ZYXWVUTSRQPONMLKJIHGFED".Where(DriveRuntime.IsAvailable).Take(2).ToArray();
        if (letters.Length != 2) Assert.Inconclusive("Two available drive letters are required.");
        await using var first = await DriveRuntime.MountAsync(letters[0], new(new Endpoint("one", 12), Read), default);
        await using var second = await DriveRuntime.MountAsync(letters[1], new(new Endpoint("two", 34), Read), default);
        var firstPath = letters[0] + @":\Top.txt";
        var secondPath = letters[1] + @":\Top.txt";
        Assert.AreEqual(12, File.ReadAllBytes(firstPath)[0]);
        Assert.AreEqual(34, File.ReadAllBytes(secondPath)[0]);
        try { File.WriteAllText(firstPath, "blocked"); Assert.Fail("A read-only drive must reject writes."); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
        await first.EjectAsync();
        Assert.IsTrue(DriveRuntime.IsAvailable(letters[0]));
        Assert.IsTrue(second.Connected);
        Assert.AreEqual(34, File.ReadAllBytes(secondPath)[0]);
    }

    [TestMethod]
    public async Task ExplorerLockRejectsAReplacedVersionAndMoveOutsideTheDrive()
    {
        var folder = Directory.CreateTempSubdirectory("CloudInlet-drive-versions-");
        try
        {
            var file = Path.Combine(folder.FullName, "locked.txt");
            File.WriteAllText(file, "old");
            await using var host = new DriveRuntime('X', new ConnectorDrive(new TestStorage(folder.FullName), Full));
            host.StartListener();
            using var http = Redirector(host);
            using var move = new HttpRequestMessage(new HttpMethod("MOVE"), "locked.txt");
            move.Headers.Add("Destination", "http://example.invalid/destination.txt");
            Assert.AreEqual(HttpStatusCode.Forbidden, (await http.SendAsync(move)).StatusCode);
            using var head = await http.SendAsync(new(HttpMethod.Head, "locked.txt"));
            using var hold = await http.SendAsync(new(new("LOCK"), "locked.txt"));
            Assert.AreEqual(HttpStatusCode.OK, hold.StatusCode);
            var token = hold.Headers.GetValues("Lock-Token").Single();
            Assert.AreEqual(HttpStatusCode.Locked, (await http.DeleteAsync("locked.txt")).StatusCode);
            File.WriteAllText(file, "newer remote version");
            using var put = new HttpRequestMessage(HttpMethod.Put, "locked.txt") { Content = new StringContent("local edit") };
            put.Headers.Add("If", "(" + token + ")");
            Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await http.SendAsync(put)).StatusCode);
            using var unlock = new HttpRequestMessage(new("UNLOCK"), "locked.txt");
            unlock.Headers.Add("Lock-Token", token);
            Assert.AreEqual(HttpStatusCode.NoContent, (await http.SendAsync(unlock)).StatusCode);
            using var delete = new HttpRequestMessage(HttpMethod.Delete, "locked.txt");
            delete.Headers.IfMatch.Add(head.Headers.ETag!);
            Assert.AreEqual(HttpStatusCode.PreconditionFailed, (await http.SendAsync(delete)).StatusCode);
            Assert.AreEqual("newer remote version", File.ReadAllText(file));
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public async Task DrivePickerExcludesInUseLettersAndRejectsLocalFolders()
    {
        var folder = Directory.CreateTempSubdirectory("CloudInlet-drives-");
        try
        {
            var storage = new ClientStorage(folder.FullName);
            storage.SaveSettings(new() { RootPath = Path.Combine(folder.FullName, "Root"), StartAtSignIn = false });
            await using var controller = new ClientController(storage, _ => Assert.Fail(), manageStartup: false);
            var free = controller.FreeDriveLetters();
            Assert.IsFalse(free.Intersect(Environment.GetLogicalDrives().Select(path => path[0])).Any());
            var local = LocalTransferEndpoint.ForFolder(folder.FullName);
            await Assert.ThrowsExceptionAsync<IOException>(() => controller.MountDriveAsync('C', local, default));
            if (free.Length != 0)
                await Assert.ThrowsExceptionAsync<IOException>(() => controller.MountDriveAsync(free[0], local, default));
            Assert.AreEqual(0, controller.VirtualDrives.Length);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); folder.Delete(true); }
    }
}
