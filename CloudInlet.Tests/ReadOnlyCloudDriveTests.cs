using System.Runtime.InteropServices;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows.Drives;
using Fsp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class ReadOnlyCloudDriveTests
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
        public TransferLocation Location { get; } = new("example", account, "bucket", "", "", "Example");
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

    private static object Open(ReadOnlyCloudDrive drive, string path)
    {
        Assert.AreEqual(0, drive.Open(path, 0, 0x120089, out var node, out _, out var info, out _));
        Assert.IsTrue(((FileAttributes)info.FileAttributes).HasFlag(FileAttributes.ReadOnly));
        return node;
    }

    private static string[] List(ReadOnlyCloudDrive drive, string path, string? marker = null)
    {
        var node = Open(drive, path);
        var names = new List<string>();
        object context = null!;
        while (drive.ReadDirectoryEntry(node, null!, null!, marker!, ref context, out var name, out _)) names.Add(name);
        return names.ToArray();
    }

    [TestMethod]
    public async Task LegacyDiscoveryTraversesPagesAndExposesOnlySafeDirectChildren()
    {
        var endpoint = new Endpoint();
        var drive = new ReadOnlyCloudDrive(endpoint, "Cloud", default);
        await drive.CheckRootAsync(default);
        CollectionAssert.AreEqual(new[] { "Docs", "Top.txt" }, List(drive, @"\"));
        CollectionAssert.AreEqual(new[] { "Top.txt" }, List(drive, @"\", "docs"));
        CollectionAssert.AreEqual(new[] { "Top.txt" }, List(drive, @"\", "missing marker"));
        var root = Open(drive, @"\");
        Assert.AreEqual(0, drive.GetDirInfoByName(root, null!, "top.TXT", out var name, out var info));
        Assert.AreEqual("Top.txt", name);
        Assert.AreEqual(10UL, info.FileSize);
        Assert.AreEqual(FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND,
            drive.GetDirInfoByName(root, null!, "docs/report.txt", out _, out _));
        Assert.AreEqual(2, endpoint.Pages);
        CollectionAssert.AreEqual(new[] { "Archive", "Report.txt" }, List(drive, @"\DOCS"));
        Assert.AreEqual(0, endpoint.Requests.Count);
        foreach (var path in new[] { @"\..\escape", @"\Docs/Report.txt", @"\hidden:stream", @"\.cloudinlet\trash\private" })
            Assert.AreEqual(FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND, drive.Open(path, 0, 0, out _, out _, out _, out _));
    }

    [TestMethod]
    public void IdenticalPathsOnSeparateAccountsReadOnlyTheRequestedRangeOfTheirOwnVersion()
    {
        var buffer = Marshal.AllocHGlobal(16);
        try
        {
            foreach (var endpoint in new[] { new Endpoint("first", 21), new Endpoint("second", 42) })
            {
                var drive = new ReadOnlyCloudDrive(endpoint, "Cloud", default);
                var node = Open(drive, @"\docs\report.TXT");
                Assert.AreEqual(0, drive.Read(node, null!, buffer, 6, 16, out var count));
                Assert.AreEqual(4u, count);
                Assert.AreEqual(endpoint.Value, Marshal.ReadByte(buffer, 3));
                Assert.AreEqual(("id-Docs/Report.txt", 6L, 4L), endpoint.Requests.Single());
                Assert.AreEqual(2, endpoint.Validations);
                Assert.AreEqual(FileSystemBase.STATUS_END_OF_FILE, drive.Read(node, null!, buffer, 10, 16, out count));
                Assert.AreEqual(0u, count);
                Assert.AreEqual(1, endpoint.Requests.Count);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [TestMethod]
    public void ChangedOrCancelledReadsNeverReportSuccessfulBytes()
    {
        using var lifetime = new CancellationTokenSource();
        var drive = new ReadOnlyCloudDrive(new Endpoint { Changed = true }, "Cloud", lifetime.Token);
        var node = Open(drive, @"\Top.txt");
        var buffer = Marshal.AllocHGlobal(8);
        try
        {
            uint count = 99;
            Assert.ThrowsException<IOException>(() => drive.Read(node, null!, buffer, 0, 4, out count));
            Assert.AreEqual(0u, count);
            lifetime.Cancel();
            Assert.ThrowsException<OperationCanceledException>(() => drive.Open(@"\Top.txt", 0, 0, out _, out _, out _, out _));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [TestMethod]
    public void MutatingRequestsAreRejectedBeforeContactingTheProvider()
    {
        var endpoint = new Endpoint();
        var drive = new ReadOnlyCloudDrive(endpoint, "Cloud", default);
        const int denied = FileSystemBase.STATUS_MEDIA_WRITE_PROTECTED;
        foreach (var mask in new uint[] { 2, 4, 16, 64, 256, 0x10000, 0x40000, 0x80000, 0x40000000, 0x10000000 })
            Assert.AreEqual(denied, drive.Open(@"\Top.txt", 0, mask, out _, out _, out _, out _));
        Assert.AreEqual(denied, drive.Open(@"\Top.txt", 0x1000, 0, out _, out _, out _, out _));
        Assert.AreEqual(denied, drive.Create("x", 0, 0, 0, [], 0, out _, out _, out _, out _));
        Assert.AreEqual(denied, drive.Write(null!, null!, IntPtr.Zero, 0, 10, false, false, out _, out _));
        Assert.AreEqual(denied, drive.Rename(null!, null!, "x", "y", false));
        Assert.AreEqual(denied, drive.SetFileSize(null!, null!, 0, false, out _));
        Assert.AreEqual(denied, drive.SetDelete(null!, null!, "x", true));
        Assert.AreEqual(denied, drive.SetSecurity(null!, null!, 0, []));
        Assert.AreEqual(0, endpoint.Pages);
    }

    [TestMethod]
    public async Task AmbiguousNamesAndLoopingPagesFailClosed()
    {
        var source = new Endpoint { Page = _ => new([FileEntry("file"), FileEntry("FILE")], null) };
        var drive = new ReadOnlyCloudDrive(source, "Cloud", default);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => drive.CheckRootAsync(default));
        source.Page = _ => new([FileEntry("Docs/first"), FileEntry("docs/second")], null);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => drive.CheckRootAsync(default));
        source.Page = _ => new([], "same");
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => drive.CheckRootAsync(default));
    }

    [TestMethod]
    [Timeout(60000)]
    public void NativeWinFspMountOpensAnIsolatedFileAndRefusesWriteAccess()
    {
        if (!DriveRuntime.Installed) Assert.Inconclusive("The optional WinFsp Windows driver is absent.");
        var occupied = Environment.GetLogicalDrives().Select(path => char.ToUpperInvariant(path[0])).ToHashSet();
        var letter = "ZYXWVUTSRQPONMLKJIHGFED".FirstOrDefault(c => !occupied.Contains(c));
        if (letter == default) Assert.Inconclusive("This Windows session has no free drive letters.");
        var drive = new ReadOnlyCloudDrive(new Endpoint(), "CloudInlet Test", default);
        using var host = DriveRuntime.Prepare(drive, letter);
        var root = letter + @":\";
        Assert.AreEqual(0, host.Mount(letter + ":"));
        Assert.AreEqual("CloudInlet Test", new DriveInfo(root).VolumeLabel);
        CollectionAssert.Contains(Directory.GetDirectories(root), root + "Docs");
        var file = Path.Combine(root, "Docs", "Report.txt");
        CollectionAssert.AreEqual(Enumerable.Repeat((byte)42, 10).ToArray(), File.ReadAllBytes(file));
        try
        {
            using var denied = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            Assert.Fail("The drive permitted write access.");
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException error) when ((error.HResult & 0xffff) == 19) { /* ERROR_WRITE_PROTECT */ }
        host.Unmount();
        Assert.IsTrue(SpinWait.SpinUntil(() => !Environment.GetLogicalDrives().Contains(root), TimeSpan.FromSeconds(5)));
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
