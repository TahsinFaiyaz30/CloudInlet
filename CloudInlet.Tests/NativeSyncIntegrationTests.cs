using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Windows.CloudFiles;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Storage.Provider;

namespace CloudInlet.Tests;

[TestClass]
[DoNotParallelize]
public sealed class NativeSyncIntegrationTests
{
    [TestMethod]
    [Timeout(60000)]
    public async Task NativeTrashOnlyRemovesTheRequestedVersionAfterProviderConfirmation()
    {
        await using var h = await Harness.CreateAsync();
        var first = h.Cloud.Seed(".cloudinlet/trash/v1/a", "earlier");
        var second = h.Cloud.Seed(".cloudinlet/trash/v1/b", "later");
        async IAsyncEnumerable<(string, CloudObject)> Items()
        {
            await Task.Yield();
            yield return ("Docs/note.txt", first);
            yield return ("Docs/note.txt", second);
        }
        await h.Placeholders.RefreshTrashAsync(Items(), default);
        var path = h.Path(".cloudinlet/Docs/note.txt");
        var other = h.Path(".cloudinlet/Docs/note (deleted 1).txt");
        Assert.IsFalse(h.Placeholders.IsHydrated(path));
        Assert.IsTrue(File.Exists(other));
        // Exercise Windows deletion from a separate process using only the isolated test path.
        async Task<int> DeleteOutsideProvider()
        {
            var start = new System.Diagnostics.ProcessStartInfo("pwsh.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                    "$ErrorActionPreference='Stop'; $p=$env:CLOUDINLET_FIXTURE; [IO.File]::Delete($p)" }
            };
            start.Environment["CLOUDINLET_FIXTURE"] = path;
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        Assert.IsFalse(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        // An old installation may have left a read-only placeholder behind.
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        await h.Placeholders.RefreshTrashAsync(Items(), default);
        Assert.IsFalse(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        Assert.IsFalse(h.Placeholders.IsHydrated(path));
        h.Cloud.BlockPurge = true;
        Assert.AreNotEqual(0, await DeleteOutsideProvider(), "An unconfirmed purge must keep its placeholder.");
        Assert.IsTrue(File.Exists(path));
        Assert.AreEqual(first.FileId, h.Cloud.PurgeRequest?.FileId);
        Assert.IsTrue(h.Cloud.PurgeRequest!.IsTrashPlaceholder);
        h.Cloud.BlockPurge = false;
        h.Cloud.PurgeRequest = null;
        Assert.AreEqual(0, await DeleteOutsideProvider());
        Assert.AreEqual(first.FileId, h.Cloud.PurgeRequest?.FileId);
        Assert.IsFalse(File.Exists(path));
        Assert.IsTrue(File.Exists(other));
        Assert.IsFalse(h.Placeholders.IsHydrated(other));
        h.Cloud.PurgeRequest = null;
        path = other;
        h.Cloud.OfflinePurge = true;
        Assert.AreEqual(0, await DeleteOutsideProvider());
        Assert.IsFalse(File.Exists(path));
        Assert.IsTrue(h.History.Any(e => e.Kind == ActivityKind.Waiting && e.Message.Contains("queued")));
        await h.RestartAsync();
        h.Cloud.PurgeRequest = null;
        h.Cloud.OfflinePurge = false;
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(second.FileId, h.Cloud.PurgeRequest?.FileId);
        h.Cloud.PurgeRequest = null;
        await h.Engine.SyncNowAsync();
        Assert.IsNull(h.Cloud.PurgeRequest, "Confirmed requests must not replay.");
        await h.Placeholders.RefreshTrashAsync(Empty(), default);
        Assert.IsNull(h.Cloud.PurgeRequest, "Refreshing a stale projection is never a purge.");
        static async IAsyncEnumerable<(string, CloudObject)> Empty() { await Task.Yield(); yield break; }
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task NativeFolderReceiptsAndStaleVersionsMatchWebAfterRefresh()
    {
        await using var h = await Harness.CreateAsync();
        var first = h.Cloud.Seed(".cloudinlet/trash/v1/a", "older");
        var latest = h.Cloud.Seed(".cloudinlet/trash/v1/b", "newer");
        var marker = h.Cloud.Seed(".cloudinlet/trash/v1/c", "");
        async IAsyncEnumerable<(string, CloudObject)> Items(bool prior, bool fail = false)
        {
            await Task.Yield();
            yield return ("Shares/IT/sub/file.txt", (prior ? first : latest) with { TrashOrigin = new("original", "Shares/IT", "group") });
            yield return ("Shares/empty/", marker with { TrashOrigin = new("folder", "Shares/empty", "empty") });
            if (fail) throw new IOException("Interrupted second page");
        }
        var path = h.Path(".cloudinlet/IT/sub/file.txt");
        await h.Placeholders.RefreshTrashAsync(Items(true), default);
        Assert.IsFalse(Directory.Exists(h.Path(".cloudinlet/Shares")));
        Assert.IsTrue(Directory.Exists(h.Path(".cloudinlet/empty")));
        await Assert.ThrowsExceptionAsync<IOException>(() => h.Placeholders.RefreshTrashAsync(Items(false,true), default));
        Assert.AreEqual(first.FileId, h.Placeholders.ReadMoveIdentity(path)?.FileId);
        await h.Placeholders.RefreshTrashAsync(Items(false), default);
        Assert.AreEqual(latest.FileId, h.Placeholders.ReadMoveIdentity(path)?.FileId);
        Assert.IsFalse(h.Placeholders.IsHydrated(path));
        Assert.AreEqual(1, Directory.GetFiles(h.Path(".cloudinlet/IT/sub")).Length);
        Assert.IsNull(h.Cloud.PurgeRequest);
        var start = new System.Diagnostics.ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference='Stop'; [IO.Directory]::Delete($env:CLOUDINLET_FIXTURE)" }
        };
        start.Environment["CLOUDINLET_FIXTURE"] = h.Path(".cloudinlet/empty");
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode);
        Assert.AreEqual(marker.FileId, h.Cloud.PurgeRequest?.FileId);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task NativeTrashListsWithoutHydrationAndDoesNotRemoveUnrelatedFiles()
    {
        await using var h = await Harness.CreateAsync();
        var file = h.Cloud.Seed(".cloudinlet/trash/v1/receipt", "deleted document");
        async IAsyncEnumerable<(string, CloudObject)> Items(bool include, bool fail = false)
        {
            await Task.Yield();
            if (include) yield return ("Documents/note.txt", file);
            if (fail) throw new IOException("partial listing");
        }
        var root = h.Path(".cloudinlet");
        var path = Path.Combine(root, "Documents", "note.txt");
        await h.Placeholders.RefreshTrashAsync(Items(true), default);
        Assert.IsTrue(File.ReadAllText(Path.Combine(root, "desktop.ini")).Contains("IconResource="));
        Assert.IsTrue(h.Placeholders.IsPlaceholder(path));
        Assert.IsFalse(h.Placeholders.IsHydrated(path));
        await h.Placeholders.RefreshTrashAsync(Items(true), default);
        Assert.IsFalse(h.Placeholders.IsHydrated(path));
        await Assert.ThrowsExceptionAsync<IOException>(() => h.Placeholders.RefreshTrashAsync(Items(false, true), default));
        Assert.IsTrue(File.Exists(path));
        Assert.AreEqual("deleted document", await File.ReadAllTextAsync(path));
        var extra = Path.Combine(root, "personal.txt");
        await File.WriteAllTextAsync(extra, "keep");
        await h.Placeholders.RefreshTrashAsync(Items(false), default);
        Assert.IsFalse(File.Exists(path));
        Assert.AreEqual("keep", await File.ReadAllTextAsync(extra));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task SameMetadataSaveAfterUploadCannotBeMarkedCleanOrEvicted()
    {
        await using var h = await Harness.CreateAsync();
        var path = h.Path("late-save.txt");
        await File.WriteAllTextAsync(path, "AAAA");
        await h.Engine.SyncNowAsync();
        var originalWrite = File.GetLastWriteTimeUtc(path);
        var uploaded = new CloudObject("uploaded-AAAA", "CloudInlet/late-save.txt", 4,
            Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes("AAAA"))).ToLowerInvariant(), new DateTimeOffset(originalWrite));
        await using (var edit = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
            await edit.WriteAsync(Encoding.UTF8.GetBytes("BBBB"));
        File.SetLastWriteTimeUtc(path, originalWrite);
        Assert.IsTrue(h.Placeholders.IsPlaceholder(path), "This case must edit an existing placeholder rather than replace it with an ordinary file.");
        await Assert.ThrowsExceptionAsync<IOException>(() => h.Placeholders.MarkInSyncAsync(path, uploaded));
        Assert.AreEqual("BBBB", await File.ReadAllTextAsync(path));
        Assert.IsTrue(h.Placeholders.HasLocalChanges(path));
        await Assert.ThrowsExceptionAsync<IOException>(() => h.Placeholders.FreeSpaceAsync(path));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("BBBB", h.Cloud.Text("late-save.txt"));
        await h.Placeholders.FreeSpaceAsync(path);
        Assert.AreEqual("BBBB", await File.ReadAllTextAsync(path));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120_000)]
    public async Task SameMetadataLocalEditsAndAtomicReplacementsStillUpload(bool replace)
    {
        await using var h = await Harness.CreateAsync();
        var path = h.Path("same-metadata.txt");
        await File.WriteAllTextAsync(path, "AAAA");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("AAAA", h.Cloud.Text("same-metadata.txt"));
        Assert.IsFalse(h.Placeholders.HasLocalChanges(path));
        var originalWrite = File.GetLastWriteTimeUtc(path);
        if (replace)
        {
            var replacement = h.Path("replacement.tmp");
            await File.WriteAllTextAsync(replacement, "BBBB");
            File.Move(replacement, path, overwrite: true);
            Assert.IsFalse(h.Placeholders.IsPlaceholder(path));
        }
        else
        {
            await using (var edit = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                await edit.WriteAsync(Encoding.UTF8.GetBytes("BBBB"));
            Assert.IsTrue(h.Placeholders.IsPlaceholder(path));
        }
        File.SetLastWriteTimeUtc(path, originalWrite);
        Assert.AreEqual(4L, new FileInfo(path).Length);
        Assert.AreEqual(originalWrite, File.GetLastWriteTimeUtc(path));
        Assert.IsTrue(h.Placeholders.HasLocalChanges(path), "Native dirty state must detect changes even when size and time match the baseline.");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("BBBB", h.Cloud.Text("same-metadata.txt"));
        Assert.IsFalse(h.Placeholders.HasLocalChanges(path));
        await h.Placeholders.FreeSpaceAsync(path);
        Assert.AreEqual("BBBB", await File.ReadAllTextAsync(path));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task NativeKeptFileIsDetachedAndNeverReuploaded()
    {
        await using var h = await Harness.CreateAsync();
        h.Engine.Configure(new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket", ReviewRemoteChanges = true });
        h.Cloud.Seed("report.txt", "keep these bytes");
        await h.Engine.SyncNowAsync();
        var path = h.Path("report.txt");
        Assert.AreEqual("keep these bytes", await File.ReadAllTextAsync(path));
        h.Cloud.Remove("report.txt");
        await h.Engine.SyncNowAsync();
        h.Engine.ApproveDeletions(h.Engine.CaptureDeletionReview(), keepLocal: true);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual("report.txt", h.Engine.LocalOnly.SingleOrDefault(), h.Snapshot.Message);
        Assert.IsFalse(h.Placeholders.IsPlaceholder(path));
        Assert.AreEqual("keep these bytes", await File.ReadAllTextAsync(path));
        await File.WriteAllTextAsync(path, "kept edit");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual("kept edit", await File.ReadAllTextAsync(path));
        Assert.AreEqual("report.txt", h.Engine.LocalOnly.Single());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task NativeEnginePreservesDirtyConflictsAndHydratedRecovery()
    {
        await using var h = await Harness.CreateAsync();
        h.Cloud.Seed("report.txt", "original cloud bytes");
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(h.Placeholders.IsHydrated(h.Path("report.txt")));
        Assert.AreEqual("original cloud bytes", await File.ReadAllTextAsync(h.Path("report.txt")));
        await File.WriteAllTextAsync(h.Path("report.txt"), "local conflict content");
        h.Cloud.Seed("report.txt", "changed cloud content");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("changed cloud content", await File.ReadAllTextAsync(h.Path("report.txt")));
        var conflict = Directory.GetFiles(h.Root, "report (conflict *).txt").Single();
        Assert.AreEqual("local conflict content", await File.ReadAllTextAsync(conflict));
        Assert.AreEqual("local conflict content", h.Cloud.Text(System.IO.Path.GetFileName(conflict)));
        // Uploaded conflict copies must be clean, evictable placeholders with their own B2 identity.
        await h.Placeholders.FreeSpaceAsync(conflict);
        Assert.AreEqual("local conflict content", await File.ReadAllTextAsync(conflict));

        h.Cloud.Remove("report.txt");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.IsFalse(File.Exists(h.Path("report.txt")));
        var recovered = Directory.GetFiles(h.Recovery, "report.txt", SearchOption.AllDirectories).Single();
        Assert.AreEqual("changed cloud content", await File.ReadAllTextAsync(recovered));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task OnlineOnlyRecoveryAndExplicitUnregisterRetainOrdinaryLocalFiles()
    {
        await using var h = await Harness.CreateAsync();
        h.Cloud.Seed("online.txt", "recover online version");
        h.Cloud.Seed("keep.txt", "keep these bytes");
        await h.Engine.SyncNowAsync();
        h.Cloud.Remove("online.txt");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.IsFalse(File.Exists(h.Path("online.txt")));
        var recovered = Directory.GetFiles(h.Path(".cloudbay"), "online.txt", SearchOption.AllDirectories).Single();
        Assert.IsTrue(h.Placeholders.IsPlaceholder(recovered));
        Assert.IsFalse(h.Placeholders.IsHydrated(recovered));
        // Account disconnect includes internal Recovery, then removes every Cloud Files file tag.
        await h.Engine.QuiesceAsync();
        await h.Placeholders.PrepareForUnregisterAsync();
        Assert.IsFalse(h.Placeholders.IsPlaceholder(recovered));
        Assert.IsFalse(h.Placeholders.IsPlaceholder(h.Path("keep.txt")));
        await h.Placeholders.DisconnectAsync();
        StorageProviderSyncRootManager.Unregister(h.Placeholders.RegistrationId!);
        h.Unregistered = true;
        Assert.AreEqual("recover online version", await File.ReadAllTextAsync(recovered));
        Assert.AreEqual("keep these bytes", await File.ReadAllTextAsync(h.Path("keep.txt")));
        Assert.IsFalse((File.GetAttributes(h.Path("keep.txt")) & FileAttributes.ReparsePoint) != 0);
        Assert.IsFalse(StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(r => r.Id == h.Placeholders.RegistrationId));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000)]
    public async Task NativeCutUsesOnlyProviderCopyAndPreservesResidency(bool resident)
    {
        await using var h = await Harness.CreateAsync();
        h.Cloud.Seed("report.txt", "my cloud report");
        await h.Engine.SyncNowAsync();
        if (resident) Assert.AreEqual("my cloud report", await File.ReadAllTextAsync(h.Path("report.txt")));
        Assert.AreEqual(resident, h.Placeholders.IsHydrated(h.Path("report.txt")));
        var before = h.Cloud.DownloadCount;
        Directory.CreateDirectory(h.Path("folder"));
        var target = h.Path("folder/report.txt");
        File.Move(h.Path("report.txt"), target);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(1, h.Cloud.Moves);
        Assert.AreEqual(before, h.Cloud.DownloadCount);
        Assert.AreEqual(0, h.Cloud.FileUploads);
        Assert.IsFalse(h.Engine.ReadVerifiedEntries().ContainsKey("report.txt"));
        Assert.IsFalse(File.Exists(h.Path("report.txt")));
        Assert.AreEqual("my cloud report", h.Cloud.Text("folder/report.txt"));
        Assert.AreEqual(resident, h.Placeholders.IsHydrated(target));
        Assert.AreEqual("my cloud report", await File.ReadAllTextAsync(target));
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task NativeCutStopKeepsTheOriginalUntilAnExplicitRetry()
    {
        await using var h = await Harness.CreateAsync();
        h.Cloud.Seed("report.txt", "original");
        await h.Engine.SyncNowAsync();
        File.Move(h.Path("report.txt"), h.Path("moved.txt"));
        h.Cloud.BeforeCopy = () =>
        {
            var row = h.Snapshot.DeletionItem!;
            Assert.AreEqual(ActivityKind.Move, row.Kind);
            row.Control!.Cancel();
        };
        await h.Engine.SyncNowAsync();
        h.Cloud.BeforeCopy = null;
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.AreEqual(0, h.Cloud.Moves);
        Assert.IsTrue(h.History.Any(item => item.Kind == ActivityKind.Cancelled && item.SyncActionId.HasValue));
        Assert.AreEqual("original", h.Cloud.Text("report.txt"));
        Assert.IsFalse(h.Placeholders.IsHydrated(h.Path("moved.txt")));
        Assert.IsTrue(h.Engine.Retry(h.Engine.PendingRetryIds.Single()));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(1, h.Cloud.Moves);
        Assert.AreEqual(0, h.Cloud.DownloadCount);
        Assert.AreEqual(0, h.Cloud.FileUploads);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task NativeCutRecoversAcceptedCopyAfterRestartWithoutASecondCopy()
    {
        await using var h = await Harness.CreateAsync();
        h.Cloud.Seed("report.txt", "original");
        await h.Engine.SyncNowAsync();
        File.Move(h.Path("report.txt"), h.Path("moved.txt"));
        using var quit = new CancellationTokenSource();
        h.Cloud.AfterCopy = quit.Cancel;
        await h.Engine.SyncNowAsync(quit.Token);
        Assert.AreEqual(1, h.Cloud.Copies);
        Assert.AreEqual(0, h.Cloud.Moves);
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual(1, h.Cloud.Copies);
        Assert.AreEqual(1, h.Cloud.Moves);
        Assert.AreEqual("original", h.Cloud.Text("moved.txt"));
        Assert.AreEqual(0, h.Cloud.DownloadCount);
        Assert.AreEqual(0, h.Cloud.FileUploads);
    }

    [TestMethod]
    [Timeout(60000)]
    public async Task NativeCancelledRecallDoesNotRetryUntilReleased()
    {
        await using var h = await Harness.CreateAsync();
        var item = h.Cloud.Seed("changed.raw", "cloud content");
        await h.Engine.SyncNowAsync();
        // A local timestamp edit requires the original bytes. Fail the provider
        // callback as Cancel would and exercise the actual Windows HRESULT.
        File.SetLastWriteTimeUtc(h.Path("changed.raw"), item.ModifiedUtc.AddMinutes(1).UtcDateTime);
        h.Cloud.CancelDownload = true;
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(1, h.Cloud.DownloadCount, h.Snapshot.Message);
        Assert.IsTrue(h.History.Any(e => e.Kind == ActivityKind.Cancelled && e.SyncActionId.HasValue),
            string.Join(" / ", h.History.Select(e => e.Message)));
        Assert.AreEqual(0, h.Snapshot.QueuedTransfers);
        await h.Engine.RefreshPathsAsync(["changed.raw"]);
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(1, h.Cloud.DownloadCount);
        Assert.AreEqual(0, h.Cloud.FileUploads);
        Assert.AreEqual(0, h.Snapshot.QueuedTransfers);
        h.Cloud.CancelDownload = false;
        Assert.IsTrue(h.Engine.Retry(h.Engine.PendingRetryIds.Single()));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(2, h.Cloud.DownloadCount);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
    }

    private static async Task ShellMoveAsync(string source, string destination)
    {
        // Ask the Windows shell in another process to move a file. A direct
        // File.Move from inside the sync provider misses Explorer's code path.
        var start = new System.Diagnostics.ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-STA", "-Command",
                "$ErrorActionPreference='Stop'; $shell=New-Object -ComObject Shell.Application; " +
                "$folder=$shell.NameSpace($env:CLOUDINLET_TO); $folder.MoveHere($env:CLOUDINLET_FROM, 0x614); " +
                "for($n=0; $n -lt 100 -and [IO.Path]::Exists($env:CLOUDINLET_FROM); $n++) { Start-Sleep -Milliseconds 50 }" }
        };
        start.Environment["CLOUDINLET_FROM"] = System.IO.Path.GetFullPath(source);
        start.Environment["CLOUDINLET_TO"] = System.IO.Path.GetFullPath(destination);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode);
        Assert.IsFalse(System.IO.Path.Exists(source), "Shell did not move the item.");
        Assert.IsTrue(System.IO.Path.Exists(System.IO.Path.Combine(destination, System.IO.Path.GetFileName(source))));
    }

    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [Timeout(60000)]
    public async Task NativeShellCutDoesNotDownloadInAnyFolder(bool trash, bool incremental)
    {
        await using var h = await Harness.CreateAsync();
        var origin = trash ? ".cloudinlet/source" : "source";
        var original = h.Cloud.Seed(trash ? ".cloudinlet/trash/v1/" + new string('a', 64) : "source/movie.raw", "cloud content");
        async IAsyncEnumerable<(string, CloudObject)> Items()
        {
            await Task.Yield();
            yield return ("source/movie.raw", original);
        }
        Directory.CreateDirectory(h.Path("other"));
        await h.Engine.SyncNowAsync();
        if (trash) await h.Placeholders.RefreshTrashAsync(Items(), default);
        var old = origin + "/movie.raw";
        var target = "other/movie.raw";
        Assert.IsFalse(h.Placeholders.IsHydrated(h.Path(old)));
        await ShellMoveAsync(h.Path(old), h.Path("other"));
        Assert.AreEqual(0, h.Cloud.DownloadCount, "The shell itself requested bytes.");
        if (incremental) await h.Engine.RefreshPathsAsync([target]);
        else await h.Engine.SyncNowAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(0, h.Cloud.DownloadCount, "Sync requested bytes. " + h.Snapshot.Message);
        Assert.AreEqual(0, h.Cloud.FileUploads);
        Assert.AreEqual(1, h.Cloud.Moves, h.Snapshot.Message);
        Assert.IsFalse(h.Placeholders.IsHydrated(h.Path(target)));
        Assert.AreEqual("cloud content", h.Cloud.Text(target));
        Assert.IsFalse(File.GetAttributes(h.Path(target)).HasFlag(FileAttributes.ReadOnly));
        Assert.AreEqual("CloudInlet/" + target, h.Placeholders.ReadMoveIdentity(h.Path(target))!.Key);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000)]
    public async Task NativeCutWaitsForEitherNameConflictWithoutDeletingOrHydrating(bool conflictAtSource)
    {
        await using var h = await Harness.CreateAsync();
        const string source = "source/movie.raw", target = "other/movie.raw";
        h.Cloud.Seed(source, "original");
        Directory.CreateDirectory(h.Path("other"));
        await h.Engine.SyncNowAsync();
        File.Move(h.Path(source), h.Path(target));
        var alias = conflictAtSource ? "source/MOVIE.raw" : "other/MOVIE.raw";
        h.Cloud.Seed(alias, "different");
        if (!conflictAtSource) h.Cloud.Seed(target, "also different");
        await File.WriteAllTextAsync(h.Path("unrelated.txt"), "healthy");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("healthy", h.Cloud.Text("unrelated.txt"));
        Assert.AreEqual("original", h.Cloud.Text(source));
        Assert.AreEqual("different", h.Cloud.Text(alias));
        if (!conflictAtSource) Assert.AreEqual("also different", h.Cloud.Text(target));
        Assert.IsFalse(h.Placeholders.IsHydrated(h.Path(target)));
        Assert.AreEqual(0, h.Cloud.Copies);
        Assert.AreEqual(0, h.Cloud.DownloadCount);
        Assert.IsNull(h.Engine.PendingReviewId);

        h.Cloud.Remove(alias);
        if (!conflictAtSource) h.Cloud.Remove(target);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("original", h.Cloud.Text(target));
        Assert.AreEqual(1, h.Cloud.Moves);
        Assert.AreEqual(0, h.Cloud.DownloadCount);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000)]
    public async Task NativeFolderCutMovesTheTreeIncludingMarkersWithoutRecallOrTrash(bool interrupt)
    {
        await using var h = await Harness.CreateAsync();
        Directory.CreateDirectory(h.Path("next"));
        foreach (var folder in new[] { "from/", "from/sub/", "from/sub/empty/" }) h.Cloud.Seed(folder, "");
        for (int i = 0; i < 16; i++) h.Cloud.Seed("from/sub/file" + i, "bytes-" + i);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
        await ShellMoveAsync(h.Path("from"), h.Path("next"));
        if (interrupt)
        {
            using var quit = new CancellationTokenSource();
            h.Cloud.AfterCopy = quit.Cancel;
            await h.Engine.SyncNowAsync(quit.Token);
            h.Cloud.AfterCopy = null;
            await h.RestartAsync();
        }
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.IsNull(h.Engine.CaptureDeletionReview());
        Assert.AreEqual(19, h.Cloud.Copies);
        Assert.AreEqual(19, h.Cloud.Moves);
        Assert.AreEqual(0, h.Cloud.FileUploads);
        Assert.AreEqual(0, h.Cloud.DownloadCount);
        Assert.AreEqual(0, h.History.Count(e => e.Kind == ActivityKind.Delete));
        Assert.AreEqual(1, h.History.Count(e => e.Kind == ActivityKind.Move && e.Path == "next/from"));
        Assert.AreEqual("", h.Cloud.Text("next/from/sub/empty/"));
        for (int i = 0; i < 16; i++)
        {
            Assert.IsFalse(h.Placeholders.IsHydrated(h.Path("next/from/sub/file" + i)));
            Assert.AreEqual("bytes-" + i, h.Cloud.Text("next/from/sub/file" + i));
        }
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(19, h.Cloud.Copies);
        Assert.IsFalse(Directory.Exists(h.Path("from")));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "CloudInlet-NativeEngine-" + Guid.NewGuid().ToString("N"));
        public string Root => System.IO.Path.Combine(_directory, "Root");
        public string Recovery => System.IO.Path.Combine(_directory, "Recovery");
        public VersionedCloud Cloud { get; } = new();
        public WindowsPlaceholderService Placeholders { get; } = new();
        public SyncEngine Engine { get; private set; }
        public System.Collections.Concurrent.ConcurrentBag<ActivityEvent> History { get; } = [];
        public bool Unregistered;
        public SyncSnapshot Snapshot { get; private set; } = new(ClientState.NotConnected, "");
        private Harness()
        {
            Directory.CreateDirectory(Root);
            Engine = NewEngine();
        }
        public async Task RestartAsync()
        {
            await Engine.DisposeAsync();
            Engine = NewEngine();
        }
        private SyncEngine NewEngine() => new(Cloud, Placeholders, new SyncManifest(System.IO.Path.Combine(_directory, "state.sqlite")),
                new AppSettings { RootPath = Root, KeyId = "key", BucketId = "bucket" }, Recovery,
                History.Add, value => Snapshot = value);
        public static async Task<Harness> CreateAsync()
        {
            var h = new Harness();
            try
            {
                await h.Placeholders.ConnectAsync(h.Root, "native-engine-" + Guid.NewGuid().ToString("N"),
                    (file, offset, length, destination, ct) => h.Cloud.DownloadAsync(file, destination, offset, length, cancellationToken: ct));
                return h;
            }
            catch { await h.DisposeAsync(); throw; }
        }
        public string Path(string name) => System.IO.Path.Combine(Root, name);
        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            await Placeholders.DisposeAsync();
            if (!Unregistered && Placeholders.RegistrationId is { } registration) StorageProviderSyncRootManager.Unregister(registration);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            // A failed restore can leave the read-only projection outside Trash.
            var moved = Path("other/movie.raw");
            if (File.Exists(moved)) File.SetAttributes(moved, File.GetAttributes(moved) & ~FileAttributes.ReadOnly);
            var trash = Path(".cloudinlet");
            if (Directory.Exists(trash)) File.SetAttributes(trash, File.GetAttributes(trash) & ~FileAttributes.ReadOnly);
            Directory.Delete(_directory, true);
        }
    }

    private sealed class VersionedCloud : ICloudStore, ICloudMoveStore
    {
        public int DownloadCount, FileUploads, Moves, Copies;
        public Action? BeforeCopy, AfterCopy;
        public Task<CloudObject> CopyForMoveAsync(string bucket, CloudObject source, string destination,
            string operationId, IProgress<CloudDeletionProgress>? progress, CancellationToken token)
        {
            BeforeCopy?.Invoke();
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                Assert.AreEqual(source.FileId, _latest[source.Key].FileId);
                if (_latest.TryGetValue(destination, out var existing))
                {
                    Assert.AreEqual(operationId, existing.FileId);
                    return Task.FromResult(existing);
                }
                Copies++;
                var copied = source with { FileId = operationId, Key = destination, IsTrashPlaceholder = false };
                _latest.Add(destination, copied);
                _versions.Add(copied.FileId, _versions[source.FileId]);
                AfterCopy?.Invoke();
                return Task.FromResult(copied);
            }
        }

        public Task FinishMoveAsync(string bucket, CloudObject source, CloudObject destination, string operationId, CancellationToken token)
        {
            lock (_gate)
            {
                Assert.AreEqual(operationId, _latest[destination.Key].FileId);
                Assert.AreEqual(source.FileId, _latest[source.Key].FileId);
                _latest.Remove(source.Key);
                Moves++;
                return Task.CompletedTask;
            }
        }
        private readonly object _gate = new();
        private readonly Dictionary<string, CloudObject> _latest = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _versions = new(StringComparer.Ordinal);
        public CloudObject Seed(string name, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), "CloudInlet/" + name, bytes.Length,
                Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(),
                DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            lock (_gate) { _latest[file.Key] = file; _versions[file.FileId] = bytes; }
            return file;
        }
        public bool BlockPurge, OfflinePurge, CancelDownload;
        public CloudObject? PurgeRequest;
        public Task PurgeTrashItemAsync(string bucketId, string prefix, CloudObject expected, CancellationToken token)
        {
            PurgeRequest = expected;
            if (OfflinePurge) throw new HttpRequestException("The network is offline.");
            if (BlockPurge) throw new IOException("Storage refused this deletion.");
            return Task.CompletedTask;
        }
        public void Remove(string name) { lock (_gate) _latest.Remove("CloudInlet/" + name); }
        public string Text(string name) { lock (_gate) return Encoding.UTF8.GetString(_versions[_latest["CloudInlet/" + name].FileId]); }
        public async IAsyncEnumerable<CloudObject> ListAsync(string bucket, string prefix, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            CloudObject[] files; lock (_gate) files = _latest.Values.ToArray();
            foreach (var file in files) { ct.ThrowIfCancellationRequested(); yield return file; }
        }
        public async Task<CloudObject> UploadAsync(string bucket, string key, Stream source, long length, string sha1, DateTimeOffset modified,
            IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!key.EndsWith('/')) Interlocked.Increment(ref FileUploads);
            using var output = new MemoryStream();
            await source.CopyToAsync(output, cancellationToken);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), key, length, sha1,
                DateTimeOffset.FromUnixTimeMilliseconds(modified.ToUnixTimeMilliseconds()));
            lock (_gate) { _latest[key] = file; _versions[file.FileId] = output.ToArray(); }
            return file;
        }
        public async Task DownloadAsync(CloudObject file, Stream destination, long offset = 0, long? length = null,
            IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref DownloadCount);
            if (CancelDownload) throw new OperationCanceledException();
            byte[] bytes; lock (_gate) bytes = _versions[file.FileId];
            await destination.WriteAsync(bytes.AsMemory((int)offset, (int)(length ?? bytes.Length - offset)), cancellationToken);
        }
        public Task HideAsync(string bucket, string key, CancellationToken ct = default) { lock (_gate) _latest.Remove(key); return Task.CompletedTask; }
        public Task<CloudAccount> ConnectAsync(B2Credentials credentials, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudBucket>> ListBucketsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudObject>> VersionsAsync(string bucket, string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CloudObject> RestoreAsync(string bucket, CloudObject file, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
