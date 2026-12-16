using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class SyncReconciliationProgressTests
{
    [TestMethod]
    public async Task FileCycleFinishesWithOneLocalWalk()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("photos"));
        await File.WriteAllTextAsync(h.Path("photos/photo.txt"), "snapshot");

        await h.Engine.SyncNowAsync();

        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
        Assert.IsTrue(h.Statuses.Any(status => status.Message.StartsWith("Checking local files:", StringComparison.Ordinal)));
        Assert.IsTrue(h.Statuses.Any(status => status.Message == "Checking folder changes: 1 of 1"));
        Assert.IsFalse(h.Statuses.Any(status => status.Message.StartsWith("Checking Windows file status", StringComparison.Ordinal)));
        Assert.IsFalse(h.Statuses.Any(status => status.Message == "Finishing sync"),
            "Folder reconciliation and the final Windows status scan must describe their remaining work.");
        Assert.AreEqual(0, h.Snapshot.Pending);
    }

    [TestMethod]
    public async Task OpenDirectoryDoesNotBlockIndependentSavesOrInvalidateTheInventory()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Desktop"));
        h.Placeholders.HeldDirectory = h.Path("Desktop");
        h.Engine.Start();
        await UntilAsync(() => h.Placeholders.HeldDirectoryAttempts > 0 && h.Snapshot.State == ClientState.UpToDate);
        var scans = h.Statuses.Count(s => s.Message.StartsWith("Checking local files:", StringComparison.Ordinal));
        await File.WriteAllTextAsync(h.Path("another.txt"), "a separate save");
        await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("another.txt") && h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual(scans, h.Statuses.Count(s => s.Message.StartsWith("Checking local files:", StringComparison.Ordinal)));
        h.Placeholders.HeldDirectory = null;
        await h.Placeholders.Marked.Task.WaitAsync(TimeSpan.FromSeconds(40));
        Assert.AreEqual(scans, h.Statuses.Count(s => s.Message.StartsWith("Checking local files:", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AwaitingFolderUploadReportsTheFolderInsteadOfAnonymousFinishing()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("empty"));
        h.Cloud.FolderUploadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Cloud.ContinueFolderUpload = release.Task;
        var cycle = h.Engine.SyncNowAsync();
        try
        {
            await h.Cloud.FolderUploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(ClientState.Syncing, h.Snapshot.State);
            Assert.AreEqual("Backing up folder empty (1 of 1)", h.Snapshot.Message);
            Assert.AreEqual(0, h.Snapshot.Pending, "Folder metadata work must not invent queued file transfers.");
        }
        finally { release.TrySetResult(); await cycle.WaitAsync(TimeSpan.FromSeconds(5)); }

        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
        Assert.AreEqual(1, h.Manifest.ReadDirectories().Count);
    }

    [TestMethod]
    public async Task UnchangedFolderPollDoesNotRewriteTheDurableBaseline()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("empty"));
        await h.Engine.SyncNowAsync();
        var before = h.Manifest.ReadDirectories()["empty"];
        using var observer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.Database }.ToString());
        observer.Open();
        var version = DataVersion(observer);

        await h.Engine.SyncNowAsync();

        Assert.AreEqual(version, DataVersion(observer),
            "An unchanged folder tree must not issue a SQLite write for every folder on each poll.");
        Assert.AreEqual(before, h.Manifest.ReadDirectories()["empty"]);
        Assert.AreEqual(1, h.Cloud.Uploads);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
    }

    [TestMethod]
    public async Task ChangedFolderVersionStillUpdatesItsDurableBaseline()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("empty"));
        await h.Engine.SyncNowAsync();
        var changed = h.Cloud.Seed("empty/", "");

        await h.Engine.SyncNowAsync();

        Assert.AreEqual(changed, h.Manifest.ReadDirectories()["empty"].Remote);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
        Assert.IsTrue(Directory.Exists(h.Path("empty")));
    }

    [TestMethod]
    public async Task UnchangedFileUsesOneBatchedStateInspection()
    {
        await using var h = new Harness();
        var path = h.Path("clean.txt");
        await File.WriteAllTextAsync(path, "clean");
        var remote = h.Cloud.Seed("clean.txt", "clean", new DateTimeOffset(File.GetLastWriteTimeUtc(path)));
        h.Manifest.Put(new("clean.txt", remote, remote.Size, remote.ModifiedUtc));
        h.Placeholders.RejectSeparateDirtyProbe = true;

        await h.Engine.SyncNowAsync();

        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
        Assert.AreEqual(1, h.Placeholders.FileStateReads,
            "Unchanged files are inspected once during an explicit scan.");
        Assert.AreEqual(0, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task WatcherSaveInspectsOneFileAndDoesNotListItsSiblings()
    {
        await using var h = new Harness();
        var files = Enumerable.Range(0, 150).Select(i => $"file-{i}.txt").ToArray();
        foreach (var name in files)
        {
            await File.WriteAllTextAsync(h.Path(name), "initial");
            var remote = h.Cloud.Seed(name, "initial", File.GetLastWriteTimeUtc(h.Path(name)));
            h.Manifest.Put(new(name, remote, remote.Size, remote.ModifiedUtc));
        }
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var fullLists = h.Cloud.Queries.Count(p => p == "CloudInlet/");
        var reads = h.Placeholders.FileStateReads;
        await File.WriteAllTextAsync(h.Path(files[3]), "editor save");
        await UntilAsync(() => h.Cloud.Uploads == 1 && h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual(fullLists, h.Cloud.Queries.Count(p => p == "CloudInlet/"));
        Assert.IsTrue(h.Cloud.Queries.Contains("CloudInlet/" + files[3]));
        Assert.IsTrue(h.Placeholders.FileStateReads - reads < 10);
        Assert.AreEqual(1, h.Cloud.Uploads);
    }
    [TestMethod]
    public async Task DirectoryTimestampNotificationDoesNotRescanCleanChildren()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("assets"));
        for (int i = 0; i < 25; i++)
        {
            var name = $"assets/item-{i}.txt";
            await File.WriteAllTextAsync(h.Path(name), "initial");
            var remote = h.Cloud.Seed(name, "initial", File.GetLastWriteTimeUtc(h.Path(name)));
            h.Manifest.Put(new(name, remote, remote.Size, remote.ModifiedUtc));
        }
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        await h.Engine.WaitForCurrentCycleAsync(default);
        int reads = h.Placeholders.FileStateReads;
        Directory.SetLastWriteTimeUtc(h.Path("assets"), DateTime.UtcNow.AddMinutes(-2));
        await File.WriteAllTextAsync(h.Path("assets/item-0.txt"), "changed");
        await UntilAsync(() => h.Cloud.Uploads == 1 && h.Snapshot.State == ClientState.UpToDate);
        Assert.IsTrue(h.Placeholders.FileStateReads - reads < 10, "Unchanged siblings must stay untouched after a directory timestamp notification.");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DeletingOneLeafAndReplayingNotificationsSkipsTheTreeComparison(bool onlineOnly)
    {
        var feed = new TestFeed();
        await using var h = new Harness(feed);
        await File.WriteAllTextAsync(h.Path("remove.txt"), "removed");
        if (onlineOnly)
        {
            h.Placeholders.OnlineOnly = h.Path("remove.txt");
            var remote = h.Cloud.Seed("remove.txt", "removed", File.GetLastWriteTimeUtc(h.Path("remove.txt")));
            h.Manifest.Put(new("remove.txt", remote, remote.Size, remote.ModifiedUtc));
        }
        await File.WriteAllTextAsync(h.Path("keep.txt"), "kept");
        h.Engine.Start();
        await UntilAsync(() => feed.Cursors.Contains("first") && h.Snapshot.State == ClientState.UpToDate);
        await h.Engine.WaitForCurrentCycleAsync(default);
        var before = h.Statuses.Count;
        var rootLists = h.Listings;
        File.Delete(h.Path("remove.txt"));
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate && h.Snapshot.FileCount == 1);
        h.Placeholders.Journal.Enqueue("remove.txt");
        feed.Changes.Writer.TryWrite(new("echo", ["CloudInlet/remove.txt"], false));
        await UntilAsync(() => feed.Cursors.Contains("echo"));
        var statuses = h.Statuses.Skip(before).ToList();
        Assert.IsTrue(statuses.Any(s => s.Deletion is not null && s.Message.Contains("remove.txt")));
        Assert.IsFalse(statuses.Any(s => s.Message.StartsWith("Checking local files") ||
            s.Message.StartsWith("Comparing local") || s.Message == "Checking cloud storage"));
        Assert.AreEqual(1, h.Events.Count(e => e.Kind == ActivityKind.Delete));
        Assert.AreEqual(rootLists, h.Listings);
        Assert.IsNull(h.Snapshot.Deletion);
        Assert.AreEqual(4L, h.Snapshot.LocalBytes);
        Assert.AreEqual(4L, h.Snapshot.CloudBytes);
        Assert.AreEqual("kept", await File.ReadAllTextAsync(h.Path("keep.txt")));
        if (onlineOnly)
        {
            // A later restore from Web must win over the previous deletion echo.
            var restored = h.Cloud.Seed("remove.txt", "removed");
            feed.Changes.Writer.TryWrite(new("restore", [restored.Key], false));
            await UntilAsync(() => feed.Cursors.Contains("restore") && h.Snapshot.State == ClientState.UpToDate);
            Assert.AreEqual(restored.FileId, h.Manifest.ReadAll("remove.txt")["remove.txt"].Remote.FileId);
            Assert.IsTrue(File.Exists(h.Path("remove.txt")));
            Assert.AreEqual(4L, h.Snapshot.LocalBytes);
            Assert.AreEqual(11L, h.Snapshot.CloudBytes);
            Assert.AreEqual(1, h.Events.Count(e => e.Kind == ActivityKind.Delete));
        }
    }

    [TestMethod]
    public async Task RenamingAFolderChecksTheTwoBranchesWithoutListingTheCloudRoot()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("before"));
        await File.WriteAllTextAsync(h.Path("before/note.txt"), "rename me");
        await File.WriteAllTextAsync(h.Path("sibling.txt"), "unrelated");
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var rootLists = h.Cloud.Queries.Count(q => q == "CloudInlet/");
        Directory.Move(h.Path("before"), h.Path("after"));
        await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("after/note.txt") && h.Snapshot.State == ClientState.UpToDate);
        var final = h.Manifest.ReadAll();
        Assert.IsFalse(final.ContainsKey("before/note.txt"));
        Assert.IsTrue(final.ContainsKey("sibling.txt"));
        Assert.AreEqual(rootLists, h.Cloud.Queries.Count(q => q == "CloudInlet/"));
        CollectionAssert.Contains(h.Cloud.Queries.ToArray(), "CloudInlet/before/");
        CollectionAssert.Contains(h.Cloud.Queries.ToArray(), "CloudInlet/after/");
    }

    [TestMethod]
    public async Task FolderRemovalDiscoversANewCloudChildBeforeRequestingDeletionApproval()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("photos"));
        await File.WriteAllTextAsync(h.Path("photos/mine.txt"), "local");
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var initialListings = h.Cloud.Queries.Count(q => q == "CloudInlet/");
        var other = h.Cloud.Seed("photos/from-phone.txt", "another device");
        Directory.Delete(h.Path("photos"), true);
        await UntilAsync(() => h.Engine.CaptureDeletionReview() is not null);
        Assert.IsTrue(h.Engine.CaptureDeletionReview()!.Versions.Any(v => v.EndsWith(other.FileId, StringComparison.Ordinal)));
        Assert.AreEqual(initialListings, h.Cloud.Queries.Count(q => q == "CloudInlet/"));
        Assert.AreEqual(other.FileId, (await ((ICloudStore)h.Cloud).GetCurrentObjectAsync("bucket", other.Key, default))?.FileId);
    }

    [TestMethod]
    public async Task ACloudFileReplacementUpdatesOnlyItsFileAndKeepsTheRootTotals()
    {
        var feed = new TestFeed();
        await using var h = new Harness(feed);
        await File.WriteAllTextAsync(h.Path("note.txt"), "original");
        await File.WriteAllTextAsync(h.Path("keep.txt"), "unrelated");
        h.Engine.Start();
        await UntilAsync(() => feed.Cursors.Contains("first") && h.Snapshot.State == ClientState.UpToDate);
        var baseline = h.Snapshot;
        var before = h.Statuses.Count;
        var listingCount = h.Listings;
        var changed = h.Cloud.Seed("note.txt", "updated from a browser");
        feed.Changes.Writer.TryWrite(new("second", [changed.Key], false));
        await UntilAsync(() => feed.Cursors.Contains("second") && h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual("updated from a browser", await File.ReadAllTextAsync(h.Path("note.txt")));
        Assert.AreEqual("unrelated", await File.ReadAllTextAsync(h.Path("keep.txt")));
        Assert.AreEqual(baseline.FileCount, h.Snapshot.FileCount);
        Assert.AreEqual(baseline.CloudBytes + changed.Size - 8, h.Snapshot.CloudBytes);
        Assert.AreEqual(baseline.LocalBytes + changed.Size - 8, h.Snapshot.LocalBytes);
        Assert.AreEqual(listingCount, h.Listings);
        Assert.IsFalse(h.Statuses.Skip(before).Any(s => s.Message.StartsWith("Checking folder changes") ||
            s.Message.StartsWith("Checking local files") || s.Message.StartsWith("Comparing local and cloud")));
    }

    [TestMethod]
    public async Task CloudNotificationOpensAnExactVersionReviewAndRecoversAfterRestart()
    {
        var feed=new TestFeed();
        await using var h=new Harness(feed, true);
        await File.WriteAllTextAsync(h.Path("note.txt"),"original");
        h.Engine.Start();
        await UntilAsync(()=>feed.Cursors.Contains("first") && h.Snapshot.State==ClientState.UpToDate);
        var before=h.Cloud.Queries.Count(q=>q=="CloudInlet/");
        var changed=h.Cloud.Seed("note.txt","from another device");
        feed.Changes.Writer.TryWrite(new("second",["CloudInlet/note.txt"],false));
        await UntilAsync(()=>h.Engine.CaptureDeletionReview() is not null);
        Assert.AreEqual(before,h.Cloud.Queries.Count(q=>q=="CloudInlet/"));
        StringAssert.Contains(h.Engine.CaptureDeletionReview()!.Description,"note.txt");
        Assert.AreEqual("original",await File.ReadAllTextAsync(h.Path("note.txt")));
        Assert.AreNotEqual(changed.FileId,h.Manifest.ReadAll()["note.txt"].Remote.FileId);
        await h.RestartAsync();
        await UntilAsync(()=>h.Engine.CaptureDeletionReview() is not null);
        Assert.AreEqual("original",await File.ReadAllTextAsync(h.Path("note.txt")));
    }
    [TestMethod]
    public async Task RestartRecoversAFileWhenWindowsAcceptedItsEventBeforeTheUpload()
    {
        await using var h = new Harness();
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Placeholders.AfterJournalAck = async ct =>
        {
            accepted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        // Simulate Windows losing the already acknowledged notification when the process exits.
        h.Placeholders.Journal.Enqueue("draft.txt");
        await File.WriteAllTextAsync(h.Path("draft.txt"), "saved while closing");
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        h.Placeholders.AfterJournalAck = null;
        Assert.AreEqual(0, h.Cloud.Uploads);
        Assert.IsTrue(h.HasQueuedChange("draft.txt"));
        int observedStatus = 0;
        h.StatusObserved = status =>
        {
            if (status.State == ClientState.UpToDate && h.Cloud.Uploads == 1)
                Interlocked.CompareExchange(ref observedStatus, h.HasQueuedChange("draft.txt") ? -1 : 1, 0);
        };
        await h.RestartAsync();
        await UntilAsync(() => h.Cloud.Uploads == 1 && h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual(1, Volatile.Read(ref observedStatus), "Up-to-date must be published after the recovery queue commits.");
        Assert.IsFalse(h.HasQueuedChange("draft.txt"));
        Assert.AreEqual(1, h.Manifest.ReadAll().Count);
        await h.RestartAsync();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual(1, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task ReviewDoesNotBlockLaterBatchesOrAnUnrelatedSaveAndRestart()
    {
        var feed = new TestFeed();
        await using var h = new Harness(feed, true);
        await File.WriteAllTextAsync(h.Path("one.txt"), "first");
        await File.WriteAllTextAsync(h.Path("two.txt"), "second");
        h.Engine.Start();
        await UntilAsync(() => feed.Cursors.Contains("first") && h.Snapshot.State == ClientState.UpToDate);
        var walks = h.Walks;
        var listings = h.Listings;
        var first = h.Cloud.Seed("one.txt", "updated");
        feed.Changes.Writer.TryWrite(new("second", [first.Key], false));
        await UntilAsync(() => feed.Cursors.Contains("second") && h.Engine.PendingReviewId is not null);
        var stale = h.Engine.CaptureDeletionReview()!;
        Assert.IsTrue(h.HasQueuedChange("one.txt"));
        Assert.IsTrue(h.Events.Any(e => e.Kind == ActivityKind.Review && e.SyncActionId == stale.ActionId));
        await File.WriteAllTextAsync(h.Path("unrelated.txt"), "local save");
        await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("unrelated.txt"));
        Assert.AreEqual(stale.ActionId, h.Engine.PendingReviewId);
        var second = h.Cloud.Seed("two.txt", "another device");
        feed.Changes.Writer.TryWrite(new("third", [second.Key, second.Key], false));
        await UntilAsync(() => feed.Cursors.Contains("third") && h.Engine.CaptureDeletionReview()?.Versions.Count == 2);
        Assert.ThrowsException<IOException>(() => h.Engine.ApproveDeletions(stale));
        Assert.AreEqual(2, h.Events.Count(e => e.Kind == ActivityKind.Review));
        await h.RestartAsync();
        await UntilAsync(() => h.Engine.CaptureDeletionReview()?.Versions.Count == 2);
        Assert.AreEqual(walks, h.Walks);
        Assert.AreEqual(listings, h.Listings);
        Assert.AreEqual("first", await File.ReadAllTextAsync(h.Path("one.txt")));
        Assert.AreEqual("second", await File.ReadAllTextAsync(h.Path("two.txt")));
    }

    [TestMethod]
    public async Task InterruptedJournalKeepsLiveWatcherCoverageAndRecoversOnRestart()
    {
        await using var h = new Harness();
        await File.WriteAllTextAsync(h.Path("saved.txt"), "initial");
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var walks = h.Walks;
        h.Placeholders.JournalUnavailable = true;
        await File.WriteAllTextAsync(h.Path("changed.txt"), "watcher");
        await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("changed.txt"));
        Assert.AreEqual(walks, h.Walks);
        await h.RestartAsync();
        await UntilAsync(() => h.Walks > walks && h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual(2, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task ANewSaveInterruptsAnIdleListingWithoutPublishingAPartialInventory()
    {
        await using var h = new Harness(pollSeconds: 1);
        await File.WriteAllTextAsync(h.Path("unchanged.txt"), "original");
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var walks = h.Walks;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Cloud.ContinueListing = release.Task;
        h.Cloud.ListingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await h.Cloud.ListingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await File.WriteAllTextAsync(h.Path("new.txt"), "new file");
            await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("new.txt"));
            Assert.IsTrue(h.Cloud.ListingCancelled);
            Assert.AreEqual(2, h.Manifest.ReadAll().Count);
            Assert.AreEqual(walks, h.Walks);
            Assert.IsFalse(h.Events.Any(e => e.Kind is ActivityKind.Delete or ActivityKind.Error));
        }
        finally { release.TrySetResult(); }
        await UntilAsync(() => h.Listings >= 3 && h.Snapshot.State == ClientState.UpToDate);
        Assert.AreEqual(2, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task ConflictingFeedEntriesDoNotSuspendBackgroundSavesOrDisappearAfterRestart()
    {
        var feed = new TestFeed();
        await using var h = new Harness(feed);
        await File.WriteAllTextAsync(h.Path("Photo.jpg"), "existing version");
        h.Engine.Start();
        await UntilAsync(() => feed.Cursors.Contains("first") && h.Snapshot.State == ClientState.UpToDate);
        var baseline = h.Manifest.ReadAll()["Photo.jpg"];
        var other = h.Cloud.Seed("photo.jpg", "separate cloud object");
        feed.Changes.Writer.TryWrite(new("collision", [other.Key], false));
        await UntilAsync(() => feed.Cursors.Contains("collision") && h.Snapshot.State == ClientState.Attention);
        var listings = h.Listings;
        var walks = h.Walks;
        await File.WriteAllTextAsync(h.Path("healthy.txt"), "healthy");
        await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("healthy.txt"));
        Assert.AreEqual(listings, h.Listings);
        Assert.AreEqual(walks, h.Walks);
        Assert.AreEqual(baseline, h.Manifest.ReadAll()["Photo.jpg"]);
        Assert.AreEqual(1, h.Events.Count(e => e.Kind == ActivityKind.Error));
        await h.RestartAsync();
        await UntilAsync(() => h.Listings > listings && h.Snapshot.State == ClientState.Attention);
        Assert.AreEqual(baseline, h.Manifest.ReadAll()["Photo.jpg"]);
        await h.Cloud.HideAsync("bucket", other.Key);
        feed.Changes.Writer.TryWrite(new("resolved", [other.Key], false));
        await UntilAsync(() => feed.Cursors.Contains("resolved") && h.Snapshot.State == ClientState.UpToDate);
        Assert.IsFalse(h.Engine.PendingRetryIds.Any());
        Assert.AreEqual("existing version", await File.ReadAllTextAsync(h.Path("Photo.jpg")));
        Assert.AreEqual(2, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task ReadDenialKeepsWorkingSiblingsAndRetryIsBoundToTheLiveIssue()
    {
        await using var h = new Harness();
        await File.WriteAllTextAsync(h.Path("blocked.txt"), "keep me");
        h.Placeholders.Denied = h.Path("blocked.txt");
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.Attention);
        var issue = h.Events.Single(item => item.Kind == ActivityKind.Error);
        Assert.IsTrue(issue.SyncActionId.HasValue);
        var walks = h.Walks;
        var listings = h.Listings;
        await File.WriteAllTextAsync(h.Path("working.txt"), "other save");
        await UntilAsync(() => h.Manifest.ReadAll().ContainsKey("working.txt"));
        Assert.IsTrue(h.HasQueuedChange("blocked.txt"));
        h.Placeholders.Denied = null;
        Assert.IsTrue(h.Engine.Retry(issue.SyncActionId.Value));
        Assert.IsTrue(h.Events.Any(e => e.Kind == ActivityKind.Retrying && e.SyncActionId == issue.SyncActionId));
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        Assert.IsFalse(h.Engine.Retry(issue.SyncActionId.Value));
        Assert.IsFalse(h.HasQueuedChange("blocked.txt"));
        Assert.AreEqual(2, h.Manifest.ReadAll().Count);
        Assert.AreEqual(walks, h.Walks);
        Assert.AreEqual(listings, h.Listings);
    }

    [TestMethod]
    public async Task LargeChangeBurstChecksOneBranchAndKeepsSeparatePaths()
    {
        var feed = new TestFeed();
        await using var h = new Harness(feed);
        Directory.CreateDirectory(h.Path("photos"));
        Directory.CreateDirectory(h.Path("photos-old"));
        await File.WriteAllTextAsync(h.Path("photos-old/untouched.txt"), "other branch");
        await File.WriteAllTextAsync(h.Path("photos/img-9000.txt"), "original");
        await File.WriteAllTextAsync(h.Path("notice.txt"), "before");
        h.Engine.Start();
        await UntilAsync(() => feed.Cursors.Contains("first") && h.Snapshot.State == ClientState.UpToDate);
        var walks = h.Walks;
        var listings = h.Listings;
        var before = h.Cloud.Queries.Count;
        var version = h.Cloud.Seed("photos/img-9000.txt", "from another computer");
        var notice = h.Cloud.Seed("notice.txt", "also changed");
        // Simulate a burst of transient file events. Only the final version still exists.
        await h.Engine.RefreshPathsAsync(Enumerable.Range(1, 9000).Select(i => $"photos/img-{i}.txt").Append("notice.txt"));
        var queries = h.Cloud.Queries.Skip(before).ToArray();
        Assert.AreEqual(walks, h.Walks);
        Assert.AreEqual(listings, h.Listings);
        Assert.AreEqual(1, queries.Count(q => q == "CloudInlet/photos/"));
        Assert.IsFalse(queries.Any(q => q.StartsWith("CloudInlet/photos-old", StringComparison.Ordinal)));
        Assert.IsTrue(queries.Length < 20, $"The burst generated {queries.Length} provider lookups.");
        var files = h.Manifest.ReadAll();
        Assert.AreEqual(version.FileId, files["photos/img-9000.txt"].Remote.FileId);
        Assert.AreEqual(notice.FileId, files["notice.txt"].Remote.FileId);
        Assert.AreEqual("other branch", await File.ReadAllTextAsync(h.Path("photos-old/untouched.txt")));
    }

    [TestMethod]
    public async Task LargeJournalReplayAndAppearanceChangeDoNotForceNewLocalWalks()
    {
        await using var h = new Harness(new TestFeed());
        await File.WriteAllTextAsync(h.Path("unrelated.txt"), "untouched");
        h.Engine.Start();
        await UntilAsync(() => h.Snapshot.State == ClientState.UpToDate);
        var walks = h.Walks;
        var listings = h.Listings;
        await h.Engine.DisposeAsync();
        for (int i = 0; i < 14; i++)
        {
            var name = $"offline-{i}.txt";
            await File.WriteAllTextAsync(h.Path(name), name);
            h.Placeholders.Journal.Enqueue(name);
        }
        h.StartFresh();
        await UntilAsync(() => h.Manifest.ReadAll().Count == 15 && h.Snapshot.State == ClientState.UpToDate);
        h.Engine.Configure(h.Settings with { Theme = "Light" });
        await File.WriteAllTextAsync(h.Path("after.txt"), "after");
        await UntilAsync(() => h.Manifest.ReadAll().Count == 16);
        Assert.AreEqual(walks, h.Walks);
        Assert.AreEqual(listings, h.Listings);
    }

    private sealed class TestFeed : ICloudChangeFeed
    {
        private CloudChangeBatch? _previous;
        public readonly ConcurrentQueue<string> Cursors=new();
        public readonly System.Threading.Channels.Channel<CloudChangeBatch> Changes=System.Threading.Channels.Channel.CreateUnbounded<CloudChangeBatch>();
        public async Task<CloudChangeBatch?> ReadChangesAsync(string bucket,string prefix,string? cursor,bool waitForChanges,CancellationToken ct)
        {
            Cursors.Enqueue(cursor ?? "");
            if(cursor is null) return new("first",[],true);
            if(_previous is { } last && last.Cursor != cursor) return last;
            if(!waitForChanges && !Changes.Reader.TryPeek(out _)) return new(cursor,[],false);
            return _previous = await Changes.Reader.ReadAsync(ct);
        }
    }
    private static async Task UntilAsync(Func<bool> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while(!check()) await Task.Delay(25, deadline.Token);
    }

    private static long DataVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version";
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CloudInlet.Progress.Tests", Guid.NewGuid().ToString("N"));
        public string Root => System.IO.Path.Combine(_directory, "Root");
        public string Database => System.IO.Path.Combine(_directory, "state.sqlite");
        public FakeCloud Cloud { get; } = new();
        public FakePlaceholders Placeholders { get; } = new();
        public SyncManifest Manifest { get; }
        public SyncEngine Engine { get; private set; }
        public ConcurrentQueue<SyncSnapshot> Statuses { get; } = new();
        public SyncSnapshot Snapshot { get; private set; } = new(ClientState.NotConnected, "");
        public Action<SyncSnapshot>? StatusObserved { get; set; }
        private readonly ICloudChangeFeed? _feed;
        private readonly bool _review;
        private readonly int _pollSeconds;
        public Harness(ICloudChangeFeed? feed=null,bool review=false, int pollSeconds = 60)
        {
            Directory.CreateDirectory(Root);
            Manifest = new(Database);
            _feed=feed;_review=review;_pollSeconds=pollSeconds;
            Engine=NewEngine();
        }
        public int Walks => Statuses.Count(s => s.Message.StartsWith("Checking local files:", StringComparison.Ordinal));
        public int Listings => Cloud.Queries.Count(q => q == "CloudInlet/");
        public AppSettings Settings => new() { RootPath = Root, BucketId = "bucket", KeyId = "key", ReviewRemoteChanges = _review, PollSeconds = _pollSeconds };
        public ConcurrentQueue<ActivityEvent> Events { get; } = new();
        public async Task RestartAsync() { await Engine.DisposeAsync(); StartFresh(); }
        public void StartFresh() { Snapshot = new(ClientState.Connecting, ""); Engine = NewEngine(); Engine.Start(); }
        private SyncEngine NewEngine() => new(Cloud, Placeholders, Manifest, Settings,
                System.IO.Path.Combine(_directory, "Recovery"), Events.Enqueue, status => { StatusObserved?.Invoke(status); Snapshot = status; Statuses.Enqueue(status); }, changeFeed:_feed);
        public bool HasQueuedChange(string path)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=Database }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM local_changes WHERE path=$path";
            command.Parameters.AddWithValue("$path",path);
            return Convert.ToInt64(command.ExecuteScalar()) != 0;
        }
        public string Path(string relative) => System.IO.Path.Combine(Root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class FakePlaceholders : IPlaceholderService, ILocalChangeJournal
    {
        public readonly ConcurrentQueue<string> Journal = new();
        public volatile bool JournalUnavailable;
        public volatile string? Denied;
        public Func<CancellationToken, Task>? AfterJournalAck;
        public Task<string> OpenJournalAsync(string root, CancellationToken ct) => Task.FromResult(root);
        public Task<(bool Lost, IReadOnlyList<string> Paths)> ReadJournalAsync(CancellationToken ct) =>
            JournalUnavailable ? throw new NotSupportedException() : Task.FromResult<(bool, IReadOnlyList<string>)>((false, Journal.TryPeek(out var path) ? new[] {path} : Array.Empty<string>()));
        public async Task AcknowledgeJournalAsync(bool reset, CancellationToken ct)
        {
            Journal.TryDequeue(out _);
            if (AfterJournalAck is { } pause) await pause(ct);
        }
        public volatile string? HeldDirectory;
        public int HeldDirectoryAttempts;
        public readonly TaskCompletionSource Marked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task MarkDirectoryInSyncAsync(string path, CancellationToken ct)
        {
            if (path == HeldDirectory)
            {
                Interlocked.Increment(ref HeldDirectoryAttempts);
                throw new IOException("Directory is open", unchecked((int)0x80070020));
            }
            Marked.TrySetResult();
            return Task.CompletedTask;
        }
        public string? OnlineOnly;
        public bool RejectSeparateDirtyProbe;
        public int FileStateReads;
        public PlaceholderFileState GetFileState(string path)
        {
            if (path == Denied) throw new UnauthorizedAccessException("Test read denial");
            FileStateReads++;
            return new(IsPlaceholder(path), IsHydrated(path), false);
        }
        public bool IsPlaceholder(string path) => path == OnlineOnly;
        public bool IsHydrated(string path) => path != OnlineOnly;
        public bool HasLocalChanges(string path) => RejectSeparateDirtyProbe
            ? throw new InvalidOperationException("Separate native state probes were used instead of the batched inspection.") : false;
        public Task MarkInSyncAsync(string path, CloudObject file, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetPinAsync(string path, PinMode mode, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateOrUpdateAsync(string path, CloudObject file, bool inSync, CancellationToken ct = default)
        {
            if (path != OnlineOnly) throw new NotSupportedException();
            using (var placeholder = File.Create(path)) placeholder.SetLength(file.Size);
            File.SetLastWriteTimeUtc(path, file.ModifiedUtc.UtcDateTime);
            return Task.CompletedTask;
        }
        public Task FreeSpaceAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task ConnectAsync(string root, string identity, HydrationHandler hydrate, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCloud : ICloudStore
    {
        private readonly ConcurrentDictionary<string, (CloudObject File, byte[] Bytes)> _files = new(StringComparer.Ordinal);
        public int Uploads;
        public ConcurrentQueue<string> Queries { get; } = new();
        public TaskCompletionSource? FolderUploadStarted;
        public Task? ContinueFolderUpload;
        public Task? ContinueListing;
        public TaskCompletionSource? ListingStarted;
        public volatile bool ListingCancelled;
        public CloudObject Seed(string name, string contents, DateTimeOffset? modified = null)
        {
            var bytes = Encoding.UTF8.GetBytes(contents);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), "CloudInlet/" + name, bytes.Length,
                Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(), modified ?? DateTimeOffset.UtcNow);
            _files[file.Key] = (file, bytes);
            return file;
        }
        public async IAsyncEnumerable<CloudObject> ListAsync(string bucket, string prefix, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Queries.Enqueue(prefix);
            if (prefix == "CloudInlet/" && ListingStarted?.TrySetResult() == true)
            {
                try { await ContinueListing!.WaitAsync(ct); }
                catch (OperationCanceledException) { ListingCancelled = true; throw; }
            }
            await Task.Yield();
            foreach (var item in _files.Values.Where(v => v.File.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()) { ct.ThrowIfCancellationRequested(); yield return item.File; }
        }
        public async Task<CloudObject> UploadAsync(string bucket, string key, Stream source, long length, string sha1, DateTimeOffset modified,
            IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (key.EndsWith('/'))
            {
                FolderUploadStarted?.TrySetResult();
                if (ContinueFolderUpload is { } release) await release.WaitAsync(cancellationToken);
            }
            using var output = new MemoryStream();
            await source.CopyToAsync(output, cancellationToken);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), key, length, sha1, modified);
            _files[key] = (file, output.ToArray());
            Interlocked.Increment(ref Uploads);
            return file;
        }
        public Task HideAsync(string bucket, string key, CancellationToken ct = default)
        { ct.ThrowIfCancellationRequested(); _files.TryRemove(key, out _); return Task.CompletedTask; }
        public Task DownloadAsync(CloudObject file, Stream destination, long offset = 0, long? length = null,
            IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var row = _files[file.Key];
            if (row.File.FileId != file.FileId) throw new IOException("File changed during download.");
            return destination.WriteAsync(row.Bytes, (int)offset, (int)(length ?? row.Bytes.Length - offset), cancellationToken);
        }
        public Task<CloudAccount> ConnectAsync(B2Credentials credentials, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudBucket>> ListBucketsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudObject>> VersionsAsync(string bucket, string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CloudObject> RestoreAsync(string bucket, CloudObject version, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
