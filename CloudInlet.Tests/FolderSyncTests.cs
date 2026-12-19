using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class FolderSyncTests
{
    [TestMethod]
    public async Task LowercaseNotificationsKeepActualWindowsFolderAndFileNames()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Documents/GitHub/Lumyphra/src"));
        await h.Engine.SyncNowAsync();
        const string file = "Documents/GitHub/Lumyphra/src/Detail.RS";
        File.WriteAllText(h.Path(file), "new");
        await h.Engine.RefreshPathsAsync([file.ToLowerInvariant()]);
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/" + file);
        Assert.AreEqual(file, h.Manifest.ReadAll()[file].RelativePath);

        Directory.CreateDirectory(h.Path("Documents/GitHub/NewName/Child"));
        File.WriteAllText(h.Path("Documents/GitHub/NewName/Child/ReadMe.md"), "child");
        await h.Engine.RefreshPathsAsync(["documents/github/newname"]);
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/Documents/GitHub/NewName/Child/ReadMe.md");
        Assert.IsFalse(h.Cloud.Keys.Any(key => key.StartsWith("CloudInlet/documents/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task StaleManifestSpellingRepairsLocallyWithoutReplacingRemoteVersions()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Portfolio"));
        File.WriteAllText(h.Path("Portfolio/Notes.txt"), "content");
        await h.Engine.SyncNowAsync();
        var entry = h.Manifest.ReadAll().Values.Single();
        var directory = h.Manifest.ReadDirectories().Values.Single();
        h.Manifest.Put(entry with { RelativePath = "portfolio/notes.txt" });
        h.Manifest.PutDirectory(directory with { RelativePath = "portfolio" });
        Assert.AreEqual("portfolio/notes.txt", h.Manifest.ReadAll().Keys.Single());
        Assert.AreEqual("portfolio", h.Manifest.ReadDirectories().Keys.Single());
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(entry, h.Manifest.ReadAll().Values.Single());
        Assert.AreEqual(directory, h.Manifest.ReadDirectories().Values.Single());
    }

    [TestMethod]
    public async Task NestedEmptyFoldersUploadZeroByteMarkersAndRemainStableAcrossRestart()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("empty/child/grandchild"));
        await h.Engine.SyncNowAsync();
        CollectionAssert.AreEquivalent(new[] { "CloudInlet/empty/", "CloudInlet/empty/child/", "CloudInlet/empty/child/grandchild/" }, h.Cloud.Keys);
        Assert.IsTrue(h.Cloud.Objects.All(f => f.Size == 0 && f.Sha1 == "da39a3ee5e6b4b0d3255bfef95601890afd80709"));
        Assert.AreEqual(3, h.Manifest.ReadDirectories().Count);
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(3, h.Cloud.Uploads);
        Assert.IsTrue(Directory.Exists(h.Path("empty/child/grandchild")));
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
    }

    [TestMethod]
    public async Task RemoteNestedEmptyFoldersAreCreatedWithoutDownloadingFiles()
    {
        await using var h = new Harness();
        h.Cloud.Seed("remote/", "");
        h.Cloud.Seed("remote/child/", "");
        await h.Engine.SyncNowAsync();
        Assert.IsTrue(Directory.Exists(h.Path("remote/child")));
        Assert.AreEqual(0, Directory.GetFiles(h.Root, "*", SearchOption.AllDirectories).Length);
        Assert.AreEqual(0, h.Cloud.Uploads);
        Assert.AreEqual(0, h.Cloud.Downloads);
        Assert.AreEqual(2, h.Manifest.ReadDirectories().Count);
    }

    [TestMethod]
    public async Task LocalEmptyFolderRenameAndDeletionHideMarkersWithoutDeletingVersions()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("old"));
        await h.Engine.SyncNowAsync();
        Directory.Move(h.Path("old"), h.Path("renamed"));
        await h.Engine.SyncNowAsync();
        CollectionAssert.Contains(h.Cloud.Hidden, "CloudInlet/old/");
        CollectionAssert.AreEqual(new[] { "CloudInlet/renamed/" }, h.Cloud.Keys);
        Assert.IsTrue(h.Cloud.VersionKeys.Contains("CloudInlet/old/"));
        Directory.Delete(h.Path("renamed"));
        await h.Engine.SyncNowAsync();
        CollectionAssert.Contains(h.Cloud.Hidden, "CloudInlet/renamed/");
        Assert.AreEqual(0, h.Manifest.ReadDirectories().Count);
        Assert.IsTrue(h.Cloud.VersionKeys.Contains("CloudInlet/renamed/"));
    }

    [TestMethod]
    public async Task DeletedLocalTreeIsRetriedWhenTheCloudStillListsIt()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Desktop/old"));
        File.WriteAllText(h.Path("Desktop/old/file.txt"), "fixture");
        await h.Engine.SyncNowAsync();
        Directory.Delete(h.Path("Desktop/old"), true);
        h.Cloud.IgnoreHide = true;
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.IsTrue(h.Manifest.ReadAll().ContainsKey("Desktop/old/file.txt"));
        h.Cloud.IgnoreHide = false;
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(h.Cloud.Keys.Any(k => k.StartsWith("CloudInlet/Desktop/old/", StringComparison.Ordinal)));
        Assert.IsFalse(Directory.Exists(h.Path("Desktop/old")));
        Assert.IsTrue(h.Cloud.VersionKeys.Contains("CloudInlet/Desktop/old/file.txt"));
    }

    [TestMethod]
    public async Task RemoteDeletionRemovesOnlyEmptyNestedDirectories()
    {
        await using var h = new Harness();
        h.Cloud.Seed("parent/", "");
        h.Cloud.Seed("parent/child/", "");
        await h.Engine.SyncNowAsync();
        h.Cloud.Remove("parent/"); h.Cloud.Remove("parent/child/");
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(Directory.Exists(h.Path("parent")));
        Assert.AreEqual(0, h.Manifest.ReadDirectories().Count);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
    }

    [TestMethod]
    public async Task CloudFolderMarkerDeletionCannotRemoveNonemptyLocalFolder()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("folder"));
        await File.WriteAllTextAsync(h.Path("folder/safe.txt"), "keep this data");
        await h.Engine.SyncNowAsync();
        h.Cloud.Remove("folder/");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual("keep this data", await File.ReadAllTextAsync(h.Path("folder/safe.txt")));
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/folder/safe.txt");
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
    }

    [DataTestMethod]
    [DataRow("same", "same/")]
    [DataRow("parent", "parent/child/")]
    [DataRow("parent", "parent/child.txt")]
    public async Task RemoteFileFolderCollisionsProtectOnlyTheConflictingBranch(string file, string conflicting)
    {
        await using var h = new Harness();
        await File.WriteAllTextAsync(h.Path("local.txt"), "local data");
        h.Cloud.Seed(file, "remote file");
        h.Cloud.Seed(conflicting, conflicting.EndsWith('/') ? "" : "remote descendant");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.AreEqual(1, h.Cloud.Uploads);
        CollectionAssert.AreEquivalent(new[] { "CloudInlet/local.txt", "CloudInlet/" + file, "CloudInlet/" + conflicting }, h.Cloud.Keys);
        Assert.IsFalse(File.Exists(h.Path(file)) || Directory.Exists(h.Path(file)));
        Assert.AreEqual(0, h.Cloud.Downloads);
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        Assert.AreEqual("local data", await File.ReadAllTextAsync(h.Path("local.txt")));
    }

    [TestMethod]
    public async Task AmbiguousFolderMarkersProtectTheirSubtreeAndCanBeResolvedAfterRestart()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("parent/Docs"));
        await File.WriteAllTextAsync(h.Path("parent/Docs/keep.txt"), "local");
        await File.WriteAllTextAsync(h.Path("parent/other.txt"), "unaffected");
        h.Cloud.Seed("parent/Docs/", "");
        h.Cloud.Seed("parent/DOCS/", "");
        h.Cloud.Seed("parent/DOCS/archive.txt", "remote");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.IsTrue(h.Snapshot.LastSync.HasValue);
        Assert.AreEqual(1, h.Cloud.Uploads);
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/parent/other.txt");
        Assert.IsFalse(h.Cloud.Keys.Any(k => k.EndsWith("/keep.txt", StringComparison.Ordinal)));
        Assert.AreEqual(0, h.Cloud.Downloads);
        Assert.IsFalse(File.Exists(h.Path("parent/Docs/archive.txt")));
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(1, h.Cloud.Uploads);
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        h.Cloud.Remove("parent/Docs/");
        // This fixture has no native placeholder provider. Fetch the actual remaining file.
        h.Engine.Configure(new AppSettings { RootPath = h.Root, BucketId = "bucket", KeyId = "key", FilesOnDemand = false });
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual("remote", await File.ReadAllTextAsync(h.Path("parent/Docs/archive.txt")));
        Assert.IsTrue(h.Cloud.Keys.Any(k => k.EndsWith("/keep.txt", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ConflictCannotEnterApprovedDeletionOrRetireAnAncestorMarker()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("photos"));
        await h.Engine.SyncNowAsync();
        await File.WriteAllTextAsync(h.Path("photos/cover.jpg"), "protected");
        for (var i = 0; i < 12; i++) await File.WriteAllTextAsync(h.Path($"remove-{i}"), "remove");
        await h.Engine.SyncNowAsync();
        var marker = h.Manifest.ReadDirectories()["photos"];
        var photo = h.Manifest.ReadAll()["photos/cover.jpg"];
        h.Cloud.Seed("Photos/COVER.jpg", "different version");
        Directory.Delete(h.Path("photos"), true);
        for (var i = 0; i < 12; i++) File.Delete(h.Path($"remove-{i}"));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(12, h.Snapshot.Pending);
        h.Engine.ApproveDeletions();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(12, h.Cloud.Hidden.Count);
        Assert.IsTrue(h.Cloud.Hidden.All(k => k.StartsWith("CloudInlet/remove-", StringComparison.Ordinal)));
        Assert.AreEqual(marker, h.Manifest.ReadDirectories()["photos"]);
        Assert.AreEqual(photo, h.Manifest.ReadAll()["photos/cover.jpg"]);
        CollectionAssert.AreEquivalent(new[] { "CloudInlet/photos/", "CloudInlet/photos/cover.jpg", "CloudInlet/Photos/COVER.jpg" }, h.Cloud.Keys);
        Assert.IsFalse(Directory.Exists(h.Path("photos")));
    }

    [TestMethod]
    public async Task CloudFolderConflictingWithLocalFileRetainsBothWithoutCreatingCloudCollision()
    {
        await using var h = new Harness();
        await File.WriteAllTextAsync(h.Path("same"), "local file bytes");
        h.Cloud.Seed("same/", "");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.AreEqual("local file bytes", await File.ReadAllTextAsync(h.Path("same")));
        CollectionAssert.AreEqual(new[] { "CloudInlet/same/" }, h.Cloud.Keys);
        Assert.AreEqual(0, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task CloudFileConflictingWithLocalFolderRetainsLocalDescendants()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("same"));
        await File.WriteAllTextAsync(h.Path("same/child.txt"), "local child");
        h.Cloud.Seed("same", "remote file");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.AreEqual("local child", await File.ReadAllTextAsync(h.Path("same/child.txt")));
        Assert.AreEqual(0, h.Cloud.Uploads);
        Assert.AreEqual(0, h.Cloud.Downloads);
    }

    [TestMethod]
    public async Task BulkEmptyFolderDeletionNeedsReviewAndIncompleteListingCannotHideMarkers()
    {
        await using var h = new Harness();
        for (var i = 0; i < 12; i++) Directory.CreateDirectory(h.Path($"folder-{i}"));
        await h.Engine.SyncNowAsync();
        foreach (var path in Directory.GetDirectories(h.Root)) Directory.Delete(path);
        h.Cloud.FailList = true;
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        h.Cloud.FailList = false;
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.AreEqual(12, h.Snapshot.Pending);
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        h.Engine.ApproveDeletions();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(12, h.Cloud.Hidden.Count);
        Assert.AreEqual(0, h.Manifest.ReadDirectories().Count);
    }

    [TestMethod]
    public async Task NonemptyTrailingSlashObjectDoesNotBlockUnrelatedLocalUpload()
    {
        await using var h = new Harness();
        await File.WriteAllTextAsync(h.Path("local.txt"), "keep");
        h.Cloud.Seed("invalid/", "cannot be a folder");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.AreEqual(1, h.Cloud.Uploads);
        CollectionAssert.AreEquivalent(new[] { "CloudInlet/invalid/", "CloudInlet/local.txt" }, h.Cloud.Keys);
        Assert.IsFalse(Directory.Exists(h.Path("invalid")));
    }

    [TestMethod]
    public async Task RemoteAndLocalFileAlreadyPresentNeedsNoExtraMarkerOrBackupNotification()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("already/there"));
        await File.WriteAllTextAsync(h.Path("already/there/file.txt"), "fixture");
        h.Cloud.Seed("already/there/file.txt", "fixture");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
        Assert.AreEqual(0, h.Cloud.Uploads);
        Assert.IsFalse(h.Activity.Any(a => a.Kind == ActivityKind.Backup));
        Directory.CreateDirectory(h.Path("empty/subfolder"));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(1, h.Activity.Count(a => a.Kind == ActivityKind.FolderSync));
        Assert.IsFalse(h.Activity.Any(a => a.Kind == ActivityKind.Backup));
    }

    [TestMethod]
    public async Task NewB2ChildInDeletedLocalFolderRequiresReviewOfTheExactVersion()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("removed"));
        await File.WriteAllTextAsync(h.Path("removed/old.txt"), "old");
        await h.Engine.SyncNowAsync();
        Directory.Delete(h.Path("removed"), true);
        h.Cloud.Seed("removed/new.txt", "new");
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(Directory.Exists(h.Path("removed")));
        var review = h.Engine.CaptureDeletionReview()!;
        StringAssert.Contains(review.Description, "removed/new.txt");
        h.Engine.ApproveDeletions(review);
        h.Cloud.Seed("removed/new.txt", "later version");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(Directory.Exists(h.Path("removed")));
        h.Engine.ApproveDeletions(h.Engine.CaptureDeletionReview());
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(Directory.Exists(h.Path("removed")));
        Assert.AreEqual(0, h.Cloud.Keys.Length);
        Assert.IsTrue(h.Cloud.VersionKeys.Contains("CloudInlet/removed/new.txt"));
    }

    [TestMethod]
    public async Task KeepLocalAfterWebDeletionSurvivesRestartWithoutReupload()
    {
        await using var h = new Harness();
        var settings = new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket", FilesOnDemand = false, ReviewRemoteChanges = true };
        h.Engine.Configure(settings);
        h.Cloud.Seed("Shares/IT/a.txt", "original");
        await h.Engine.SyncNowAsync();
        h.Cloud.Remove("Shares/IT/a.txt");
        await h.Engine.SyncNowAsync();
        var review = h.Engine.CaptureDeletionReview()!;
        Assert.AreEqual(1, review.LocalDeletions.Count);
        Assert.IsNotNull(review.ActionId);
        Assert.AreEqual(review.ActionId, h.Engine.PendingLocalCopyDecision);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(review.ActionId, h.Engine.PendingLocalCopyDecision);
        h.Engine.ApproveDeletions(review, keepLocal: true);
        await h.Engine.SyncNowAsync();
        await h.RestartAsync();
        h.Engine.Configure(settings);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual("original", File.ReadAllText(h.Path("Shares/IT/a.txt")));
        Assert.AreEqual(0, h.Cloud.Keys.Length);
        Assert.IsNull(h.Engine.CaptureDeletionReview());
        await h.Engine.ResumeLocalBackupAsync(h.Engine.LocalOnly.Single());
        h.Cloud.Seed("Shares/IT/a.txt", "original");
        await h.Engine.SyncNowAsync();
        Assert.IsTrue(h.Manifest.ReadAll().ContainsKey("Shares/IT/a.txt"));
        Assert.AreEqual(0, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task RemovingReviewedCopiesPrunesOnlyEmptyDeletedFolders()
    {
        await using var h = new Harness();
        h.Engine.Configure(new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket", FilesOnDemand = false, ReviewRemoteChanges = true });
        h.Cloud.Seed("Shares/IT/Sub/a.txt", "original");
        h.Cloud.Seed("Shares/sibling.txt", "safe");
        await h.Engine.SyncNowAsync();
        h.Cloud.Trash = ("Shares/IT/Sub/a.txt", h.Manifest.ReadAll()["Shares/IT/Sub/a.txt"].Remote);
        h.Cloud.Remove("Shares/IT/Sub/a.txt");
        await h.Engine.SyncNowAsync();
        Assert.IsTrue(File.Exists(h.Path("Shares/IT/Sub/a.txt")));
        h.Engine.ApproveDeletions(h.Engine.CaptureDeletionReview());
        await h.Engine.SyncNowAsync();
        await h.Engine.SyncNowAsync();
        Assert.IsFalse(Directory.Exists(h.Path("Shares/IT")));
        Assert.AreEqual("safe", File.ReadAllText(h.Path("Shares/sibling.txt")));
        Assert.AreEqual(1, h.Cloud.Keys.Length);
        Assert.AreEqual(0, h.Cloud.Uploads);
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
    }

    [TestMethod]
    public async Task KeepDeletedFolderStaysLocalUntilExplicitResume()
    {
        await using var h = new Harness();
        var settings = new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket", FilesOnDemand = false, ReviewRemoteChanges = true };
        h.Engine.Configure(settings);
        h.Cloud.Seed("Shares/IT/old.txt", "local");
        h.Cloud.Seed("Shares/outside.txt", "outside");
        await h.Engine.SyncNowAsync();
        h.Cloud.Trash = ("Shares/IT/old.txt", h.Manifest.ReadAll()["Shares/IT/old.txt"].Remote);
        h.Cloud.Remove("Shares/IT/old.txt");
        File.WriteAllText(h.Path("Shares/IT/pending.txt"), "created during review");
        await h.Engine.SyncNowAsync();
        h.Engine.ApproveDeletions(h.Engine.CaptureDeletionReview(), keepLocal: true);
        await h.Engine.SyncNowAsync();
        await h.RestartAsync();
        h.Engine.Configure(settings);
        Directory.CreateDirectory(h.Path("Shares/IT/new"));
        File.WriteAllText(h.Path("Shares/IT/new/file.txt"), "another file");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual("Shares/IT/", h.Engine.LocalOnly.Single());
        Assert.AreEqual(0, h.Cloud.Uploads);
        await h.Engine.ResumeLocalBackupAsync("Shares/IT/");
        await h.Engine.SyncNowAsync();
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/Shares/IT/new/file.txt");
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/Shares/IT/pending.txt");
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/Shares/IT/old.txt");
    }

    [TestMethod]
    public async Task ReviewedEmptyFolderCanBeKeptAndNewFilesCannotBypassItViaSharing()
    {
        await using var h = new Harness();
        h.Engine.Configure(new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket", FilesOnDemand = false, ReviewRemoteChanges = true });
        h.Cloud.Seed("Shares/IT/", "");
        await h.Engine.SyncNowAsync();
        h.Cloud.Trash = ("Shares/IT/", h.Manifest.ReadDirectories()["Shares/IT"].Remote);
        h.Cloud.Remove("Shares/IT/");
        await h.Engine.SyncNowAsync();
        var review = h.Engine.CaptureDeletionReview()!;
        Assert.AreEqual(1, review.LocalDeletions.Count);
        h.Engine.ApproveDeletions(review, keepLocal:true);
        await h.Engine.SyncNowAsync();
        Assert.IsTrue(Directory.Exists(h.Path("Shares/IT")));
        File.WriteAllText(h.Path("Shares/IT/document.txt"), "private");
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(0, h.Cloud.Uploads);
        await Assert.ThrowsExceptionAsync<IOException>(() => h.Engine.PrepareShareAsync(
            [h.Path("Shares/IT/document.txt")], new Progress<string>(), default));
        Assert.AreEqual(0, h.Cloud.Uploads);
        await h.Engine.ResumeLocalBackupAsync("Shares/IT/");
        await h.Engine.SyncNowAsync();
        CollectionAssert.Contains(h.Cloud.Keys, "CloudInlet/Shares/IT/document.txt");
    }

    [TestMethod]
    public async Task BulkInboundReviewOnlyContainsLocalCopies()
    {
        await using var h = new Harness();
        h.Engine.Configure(new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket", FilesOnDemand = false, ReviewRemoteChanges = true });
        for (int i = 0; i < 12; i++) h.Cloud.Seed($"a{i}.txt", "unchanged");
        await h.Engine.SyncNowAsync();
        for (int i = 0; i < 12; i++) h.Cloud.Remove($"a{i}.txt");
        await h.Engine.SyncNowAsync();
        var review = h.Engine.CaptureDeletionReview()!;
        Assert.IsTrue(review.Versions.SetEquals(review.LocalDeletions));
        Assert.AreEqual(12, review.LocalDeletions.Count);
        h.Engine.ApproveDeletions(review, keepLocal:true);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(12, h.Engine.LocalOnly.Count);
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        Assert.AreEqual(0, h.Cloud.Uploads);
    }

    [TestMethod]
    public async Task DeletedWindowsFolderGroupsChildrenAtTheSelectedRoot()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Shares/IT/sub"));
        File.WriteAllText(h.Path("Shares/IT/report.txt"), "one");
        File.WriteAllText(h.Path("Shares/IT/sub/data.txt"), "two");
        await h.Engine.SyncNowAsync();
        // Windows also uploads the two directory markers for exclusion and
        // recovery. They belong to the same deletion as the two file versions.
        CollectionAssert.AreEquivalent(new[] { "Shares", "Shares/IT", "Shares/IT/sub" }, h.Manifest.ReadDirectories().Keys.ToArray());
        Directory.Delete(h.Path("Shares/IT"), true);
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(4, h.Cloud.Groups.Count);
        Assert.AreEqual(1, h.Cloud.Groups.Select(g => g.Id).Distinct().Count());
        CollectionAssert.AreEquivalent(new[] { 0, 1, 1, 2 }, h.Cloud.Groups.Select(g => g.Depth).ToArray());
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UpgradeOnlyAdoptsTrashGroupWithMatchingSourceVersion(bool matching)
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Shares/IT"));
        File.WriteAllText(h.Path("Shares/IT/a"), "one");
        File.WriteAllText(h.Path("Shares/IT/b"), "two");
        await h.Engine.SyncNowAsync();
        var version = h.Cloud.Objects.Single(f => f.Key.EndsWith("/a"));
        var id = Guid.NewGuid();
        h.Cloud.TrashGroup = id.ToString("N");
        h.Cloud.Trash = ("Shares/IT/a", matching ? version : version with { FileId = "older" });
        h.Cloud.Remove("Shares/IT/a");
        Directory.Delete(h.Path("Shares/IT"), true);
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual(2, h.Cloud.Groups.Count);
        Assert.AreEqual(matching, h.Cloud.Groups.Select(g => g.Id).Distinct().Single() == id);
        Assert.IsFalse(h.Cloud.Hidden.Contains(version.Key));
    }

    [TestMethod]
    public async Task ChildOnlyNotificationsRetireTheTwoMissingRootsInParallel()
    {
        await using var h = new Harness();
        foreach (var root in new[] { "Left/Photos", "Right/Photos" })
        {
            Directory.CreateDirectory(h.Path(root + "/sub"));
            File.WriteAllText(h.Path(root + "/sub/one.bin"), "first");
            File.WriteAllText(h.Path(root + "/two.bin"), "second");
        }
        await h.Engine.SyncNowAsync();
        Directory.Delete(h.Path("Left/Photos"), true);
        Directory.Delete(h.Path("Right/Photos"), true);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Cloud.OnDelete = async (item, token) =>
        {
            if (item.Key.Contains("/Left/")) first.TrySetResult();
            else second.TrySetResult();
            await Task.WhenAll(first.Task, second.Task).WaitAsync(TimeSpan.FromSeconds(6), token);
        };
        var details = new System.Collections.Concurrent.ConcurrentDictionary<string, CloudBatchDetails>();
        h.Observe = snapshot =>
        {
            if (snapshot.DeletionItem?.Details is { } selection)
                details[snapshot.DeletionItem.RelativePath] = selection;
            foreach (var other in snapshot.AdditionalDeletions)
                if (other.Details is { } batch) details[other.RelativePath] = batch;
        };
        await h.Engine.RefreshPathsAsync(["Left/Photos/sub/one.bin", "Right/Photos/two.bin"]);
        Assert.AreEqual(2, details.Count);
        foreach (var (name, group) in details)
        {
            var page = group.Read();
            Assert.AreEqual(4, page.Completed);
            CollectionAssert.AreEquivalent(new[] { name + "/", name + "/sub/", name + "/sub/one.bin", name + "/two.bin" },
                page.Rows.Select(r => r.Path).ToArray());
        }
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual(2, h.Cloud.Groups.Select(g => g.Id).Distinct().Count());
        Assert.AreEqual(8, h.Cloud.Groups.Count);
        CollectionAssert.AreEquivalent(new[] { "Left/Photos", "Right/Photos" },
            h.Activity.Where(a => a.Kind == ActivityKind.Delete).Select(a => a.Path).ToArray());
        CollectionAssert.AreEquivalent(new[] { "CloudInlet/Left/", "CloudInlet/Right/" }, h.Cloud.Keys);
        Assert.AreEqual(0, h.Cloud.Downloads);
        Assert.IsTrue(h.Cloud.Peak >= 2);
    }

    [TestMethod]
    public async Task IndividualProgressIsBoundedAndDistinguishesSuccessFailureAndQueue()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var paths = Enumerable.Range(0, 2211).Select(i => $"Documents/part-{i}.dat").ToArray();
        TransferSnapshot? snapshot = null;
        using var batch = new CloudBatch("id", "PC", null, paths[0], ActivityKind.Delete, "Trash", paths.Length, true,
            s => snapshot = s, timeout.Token, paths: paths);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = CloudBatch.RunAsync(paths, 4, _ => batch, async (p, group, ct) =>
        {
            group.ReportItem(p, "Copying", new(CloudDeletionStage.CopyingToTrash, 50, 100));
            first.TrySetResult();
            await resume.Task.WaitAsync(ct);
            if (p == paths[9]) throw new IOException("one item failed");
        }, (_, _) => { }, timeout.Token, path => path);
        await first.Task.WaitAsync(timeout.Token);
        try
        {
            var view = snapshot!.Details!;
            Assert.IsTrue(view.ActiveItems().Length is >= 1 and <= 4);
            Assert.AreEqual(50L, view.Read("PART-0.DAT", BatchItemState.Active).Rows.Single().Progress!.BytesCopied);
            Assert.IsTrue(view.Read(state: BatchItemState.Queued).Matches >= 2207);
            Assert.AreEqual(30, view.Read(offset: 30).Rows.Length);
            Assert.AreEqual(100, view.Read(size: int.MaxValue).Rows.Length);
            Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(snapshot).Contains(paths[9], StringComparison.Ordinal));
        }
        finally { resume.TrySetResult(); await run; }
        var details = snapshot!.Details!;
        Assert.AreEqual(paths[9], details.Read(state: BatchItemState.Failed).Rows.Single().Path);
        Assert.AreEqual(2210, details.Read().Completed);
        Assert.AreEqual(0, details.ActiveItems().Length);
        batch.ReportItem(paths[9], "late", new(CloudDeletionStage.Checking));
        Assert.AreEqual(1, details.Read().Failed);
        batch.BeginPhase("Finishing");
        Assert.AreEqual(paths.Length, details.Read(state: BatchItemState.Queued).Matches);
        batch.Dispose();
        batch.ReportItem(paths[0], "late", new(CloudDeletionStage.CopyingInStorage, 1, 5));
        Assert.AreEqual(paths.Length, details.Read(state: BatchItemState.Stopped).Matches);
        Assert.AreEqual(0, details.ActiveItems().Length);
    }

    [TestMethod]
    public async Task PausingOneFolderLeavesSlotsForTheWholeOtherSelection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = new CloudBatch("1", "PC", null, "one", ActivityKind.Delete, "Trash", 10, false, _ => { }, timeout.Token);
        using var second = new CloudBatch("2", "PC", null, "two", ActivityKind.Delete, "Trash", 10, false, _ => { }, timeout.Token);
        first.Control.SetPaused(true);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int other = 0;
        var run = CloudBatch.RunAsync(Enumerable.Range(0, 20), 2, i => i < 10 ? first : second,
            (_, _, _) => Task.CompletedTask, (i, _) =>
            {
                if (i >= 10 && ++other == 10) finished.TrySetResult();
            }, timeout.Token);
        try
        {
            await finished.Task.WaitAsync(timeout.Token);
            Assert.AreEqual(0, first.Completed);
            Assert.IsFalse(run.IsCompleted);
        }
        finally { first.Control.SetPaused(false); await run; }
        Assert.AreEqual(10, first.Completed);
        Assert.AreEqual(10, second.Completed);
    }

    [TestMethod]
    public async Task ThousandLooseFilesUseBoundedWorkersOneActivityAndNoInventedTrashFolder()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Keep"));
        const int count = 1024;
        for (int i = 0; i < count; i++)
        {
            var name = "Keep/" + i + ".txt";
            var obj = h.Cloud.Seed(name, "content");
            h.Manifest.Put(new(name, obj, obj.Size, obj.ModifiedUtc));
        }
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        h.Engine.ApproveDeletions(h.Engine.CaptureDeletionReview());
        h.Cloud.OnDelete = async (_, token) => await Task.Delay(1, token);
        var live = new List<int>();
        h.Observe = s =>
        {
            if (s.Deletion is { TotalVersions: count } d) live.Add(d.VersionsDeleted);
        };
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.IsTrue(h.Cloud.Peak is >= 2 and <= 8);
        Assert.AreEqual(count, h.Cloud.Hidden.Distinct().Count());
        Assert.AreEqual(0, h.Cloud.Groups.Count);
        Assert.AreEqual(0, h.Manifest.ReadAll().Count);
        Assert.AreEqual($"{count:N0} files",
            h.Activity.Single(a => a.Kind == ActivityKind.Delete).SelectionName);
        Assert.IsTrue(Directory.Exists(h.Path("Keep")));
        Assert.AreEqual(0, live.First());
        Assert.AreEqual(count, live.Last());
        Assert.IsTrue(live.Count < count && live.SequenceEqual(live.Order()));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedApprovedFolderResumesOnlyUnfinishedVersionsWithItsOriginalGroup(bool registerAgain)
    {
        await using var h = new Harness();
        for (var i = 0; i < 85; i++)
        {
            var name = "Projects/sub/" + i;
            var obj = h.Cloud.Seed(name, "content");
            h.Manifest.Put(new(name, obj, obj.Size, obj.ModifiedUtc));
        }
        await h.Engine.SyncNowAsync();
        h.Engine.ApproveDeletions(h.Engine.CaptureDeletionReview());
        using var stop = new CancellationTokenSource();
        int started = 0;
        h.Cloud.OnDelete = (_, token) =>
        {
            if (Interlocked.Increment(ref started) == 43) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await h.Engine.SyncNowAsync(stop.Token);
        Assert.IsTrue(h.Cloud.Hidden.Count is > 0 and < 85);
        var group = h.Cloud.Groups[0].Id;
        if (registerAgain) h.Manifest.PrepareForNewRegistration();
        h.Cloud.OnDelete = null;
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.AreEqual(85, h.Cloud.Hidden.Count);
        Assert.AreEqual(85, h.Cloud.Hidden.Distinct().Count());
        Assert.IsTrue(h.Cloud.Groups.All(g => g.Id == group && g.Depth == 2));
        Assert.AreEqual(0, h.Manifest.ReadAll().Count);
    }

    [TestMethod]
    public async Task RegistrationRecoveryResumesOnlyThePendingFolderAndProtectsOtherFiles()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Docs/Sub"));
        File.WriteAllText(h.Path("Docs/Sub/a"), "one");
        Directory.CreateDirectory(h.Path("Other"));
        await h.Engine.SyncNowAsync();
        Directory.Delete(h.Path("Docs"), true);
        h.Cloud.OnDelete = (_, _) => Task.FromException(new HttpRequestException("Offline"));
        await h.Engine.SyncNowAsync();
        h.Manifest.PrepareForNewRegistration();
        Directory.Delete(h.Path("Other"));
        h.Cloud.OnDelete = null;
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State, h.Snapshot.Message);
        Assert.IsFalse(h.Cloud.Keys.Any(k => k.StartsWith("CloudInlet/Docs/")));
        Assert.IsFalse(Directory.Exists(h.Path("Docs")));
        Assert.IsTrue(h.Cloud.Keys.Contains("CloudInlet/Other/"));
        Assert.IsTrue(Directory.Exists(h.Path("Other")));
    }

    [TestMethod]
    public async Task SwitchingToPermanentDeleteCannotEscalateAnInterruptedTrashMove()
    {
        await using var h = new Harness();
        File.WriteAllText(h.Path("report"), "private");
        await h.Engine.SyncNowAsync();
        File.Delete(h.Path("report"));
        h.Cloud.OnDelete = (_, _) => Task.FromException(new HttpRequestException("Offline"));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        h.Cloud.OnDelete = null;
        h.Engine.Configure(new AppSettings { RootPath = h.Root, KeyId = "key", BucketId = "bucket",
            PermanentlyDeleteCloudHistory = true });
        for (var i = 0; i < 2; i++)
        {
            await h.Engine.SyncNowAsync();
            Assert.IsNotNull(h.Engine.CaptureDeletionReview());
            Assert.IsNull(h.Engine.PendingLocalCopyDecision);
            Assert.IsTrue(h.Cloud.Keys.Contains("CloudInlet/report"));
        }
    }

    [TestMethod]
    public async Task DisconnectionKeepsParentAndNeverDeletesChangedCloudVersionOnReplay()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Docs/Sub"));
        File.WriteAllText(h.Path("Docs/Sub/a"), "one");
        File.WriteAllText(h.Path("Docs/Sub/b"), "two");
        await h.Engine.SyncNowAsync();
        Directory.Delete(h.Path("Docs"), true);
        h.Cloud.OnDelete = (file, _) => file.Key.EndsWith("/a") ?
            Task.FromException(new HttpRequestException("Offline")) : Task.CompletedTask;
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.IsTrue(h.Cloud.Keys.Contains("CloudInlet/Docs/"));
        Assert.IsTrue(h.Cloud.Keys.Contains("CloudInlet/Docs/Sub/"));
        Assert.IsFalse(h.Activity.Any(a => a.Kind == ActivityKind.Delete && a.Path == "Docs"));
        h.Cloud.OnDelete = null;
        h.Cloud.Seed("Docs/Sub/a", "replacement");
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.IsNotNull(h.Engine.CaptureDeletionReview());
        Assert.IsTrue(h.Cloud.Keys.Contains("CloudInlet/Docs/Sub/a"));
        Assert.IsTrue(h.Cloud.Keys.Contains("CloudInlet/Docs/"));
    }

    [TestMethod]
    public async Task UserStopHoldsTheWholeFolderAcrossRestartUntilExplicitRetry()
    {
        await using var h = new Harness();
        Directory.CreateDirectory(h.Path("Notes"));
        File.WriteAllText(h.Path("Notes/first"), "one");
        File.WriteAllText(h.Path("Notes/second"), "two");
        await h.Engine.SyncNowAsync();
        Directory.Delete(h.Path("Notes"), true);
        h.Observe = s => s.DeletionItem?.Control?.Cancel();
        await h.Engine.SyncNowAsync();
        h.Observe = null;
        await h.RestartAsync();
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(0, h.Cloud.Hidden.Count);
        Assert.AreEqual(ClientState.Attention, h.Snapshot.State);
        Assert.IsTrue(h.Engine.Retry(h.Engine.PendingRetryIds.Single()));
        await h.Engine.SyncNowAsync();
        Assert.AreEqual(3, h.Cloud.Hidden.Count);
        Assert.AreEqual(ClientState.UpToDate, h.Snapshot.State);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CloudInlet.Folder.Tests", Guid.NewGuid().ToString("N"));
        public string Root => System.IO.Path.Combine(_directory, "Root");
        public MarkerCloud Cloud { get; } = new();
        public SyncManifest Manifest { get; }
        public SyncEngine Engine { get; private set; }
        public SyncSnapshot Snapshot { get; private set; } = new(ClientState.NotConnected, "");
        public List<ActivityEvent> Activity { get; } = [];
        public Action<SyncSnapshot>? Observe;
        public Harness()
        {
            Directory.CreateDirectory(Root);
            Manifest = new(System.IO.Path.Combine(_directory, "state.sqlite"));
            Engine = CreateEngine();
        }
        private SyncEngine CreateEngine() => new(Cloud, new NoPlaceholders(), Manifest,
            new AppSettings { RootPath = Root, KeyId = "key", BucketId = "bucket" }, System.IO.Path.Combine(_directory, "Recovery"),
            activity => { lock (Activity) Activity.Add(activity); }, value => { Snapshot = value; Observe?.Invoke(value); });
        public string Path(string name) => System.IO.Path.Combine(Root, name.Replace('/', System.IO.Path.DirectorySeparatorChar));
        public async Task RestartAsync() { await Engine.DisposeAsync(); Engine = CreateEngine(); }
        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, true);
        }
    }

    private sealed class NoPlaceholders : IPlaceholderService
    {
        public bool IsPlaceholder(string path) => false;
        public bool IsHydrated(string path) => true;
        public Task CreateOrUpdateAsync(string path, CloudObject file, bool inSync, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MarkInSyncAsync(string path, CloudObject file, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetPinAsync(string path, PinMode mode, CancellationToken ct = default) => Task.CompletedTask;
        public Task FreeSpaceAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
        public Task ConnectAsync(string root, string identity, HydrationHandler hydrate, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MarkerCloud : ICloudStore
    {
        public (string Name, CloudObject File)? Trash;
        public string TrashGroup = "group";
        public async IAsyncEnumerable<(string Path, CloudObject File)> ListTrashAsync(string bucketId, string prefix,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.Yield();
            if (Trash is { } item)
                yield return (item.Name, item.File with { TrashOrigin = new(item.File.FileId, "Shares/IT", TrashGroup) });
        }
        public bool IgnoreHide;
        private readonly object _gate = new();
        private readonly Dictionary<string, (CloudObject File, byte[] Bytes)> _latest = new(StringComparer.Ordinal);
        private readonly HashSet<string> _versionKeys = new(StringComparer.Ordinal);
        public int Uploads, Downloads;
        public bool FailList;
        public List<string> Hidden { get; } = [];
        public string[] Keys { get { lock (_gate) return _latest.Keys.ToArray(); } }
        public string[] VersionKeys { get { lock (_gate) return _versionKeys.ToArray(); } }
        public CloudObject[] Objects { get { lock (_gate) return _latest.Values.Select(v => v.File).ToArray(); } }
        public CloudObject Seed(string name, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), "CloudInlet/" + name, bytes.Length,
                Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(), DateTimeOffset.UtcNow);
            lock (_gate) { _latest[file.Key] = (file, bytes); _versionKeys.Add(file.Key); }
            return file;
        }
        public void Remove(string name) { lock (_gate) _latest.Remove("CloudInlet/" + name); }
        public async IAsyncEnumerable<CloudObject> ListAsync(string bucket, string prefix, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (FailList) throw new IOException("Interrupted listing.");
            foreach (var file in Objects) { ct.ThrowIfCancellationRequested(); if (file.Key.StartsWith(prefix, StringComparison.Ordinal)) yield return file; }
        }
        public async Task<CloudObject> UploadAsync(string bucket, string key, Stream source, long length, string sha1, DateTimeOffset modified,
            IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            using var output = new MemoryStream();
            await source.CopyToAsync(output, cancellationToken);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), key, length, sha1, modified);
            lock (_gate) { Uploads++; _latest[key] = (file, output.ToArray()); _versionKeys.Add(key); }
            return file;
        }
        public async Task DownloadAsync(CloudObject file, Stream destination, long offset = 0, long? length = null,
            IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            byte[] bytes; lock (_gate) { Downloads++; bytes = _latest[file.Key].Bytes; }
            await destination.WriteAsync(bytes.AsMemory((int)offset, (int)(length ?? bytes.Length - offset)), cancellationToken);
        }
        public List<(Guid Id, int Depth)> Groups { get; } = [];
        private int _active;
        public int Peak;
        public Func<CloudObject, CancellationToken, Task>? OnDelete;
        public async Task DeleteReviewedAsync(string bucket, CloudObject expected, bool permanently,
            IProgress<CloudDeletionProgress>? progress, CancellationToken token)
        {
            if (progress is ICloudTrashGroup { GroupId: { } id } folder) lock (_gate) Groups.Add((id, folder.Depth));
            if (OnDelete is not null && !permanently)
            {
                lock (_gate) Peak = Math.Max(Peak, ++_active);
                try
                {
                    await OnDelete(expected, token);
                    token.ThrowIfCancellationRequested();
                    lock (_gate)
                    {
                        Assert.AreEqual(expected.FileId, _latest[expected.Key].File.FileId);
                        Hidden.Add(expected.Key);
                        _latest.Remove(expected.Key);
                    }
                }
                finally { lock (_gate) _active--; }
            }
            else if (permanently) await ((ICloudStore)this).DeleteHistoryReviewedAsync(bucket, expected, token);
            else await ((ICloudStore)this).HideReviewedAsync(bucket, expected, token);
        }
        public Task HideAsync(string bucket, string key, CancellationToken ct = default)
        { lock (_gate) { Hidden.Add(key); if (!IgnoreHide) _latest.Remove(key); } return Task.CompletedTask; }
        public Task<CloudAccount> ConnectAsync(B2Credentials credentials, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudBucket>> ListBucketsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudObject>> VersionsAsync(string bucket, string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CloudObject> RestoreAsync(string bucket, CloudObject version, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
