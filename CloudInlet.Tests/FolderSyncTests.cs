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

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CloudInlet.Folder.Tests", Guid.NewGuid().ToString("N"));
        public string Root => System.IO.Path.Combine(_directory, "Root");
        public MarkerCloud Cloud { get; } = new();
        public SyncManifest Manifest { get; }
        public SyncEngine Engine { get; private set; }
        public SyncSnapshot Snapshot { get; private set; } = new(ClientState.NotConnected, "");
        public List<ActivityEvent> Activity { get; } = [];
        public Harness()
        {
            Directory.CreateDirectory(Root);
            Manifest = new(System.IO.Path.Combine(_directory, "state.sqlite"));
            Engine = CreateEngine();
        }
        private SyncEngine CreateEngine() => new(Cloud, new NoPlaceholders(), Manifest,
            new AppSettings { RootPath = Root, KeyId = "key", BucketId = "bucket" }, System.IO.Path.Combine(_directory, "Recovery"),
            activity => { lock (Activity) Activity.Add(activity); }, value => Snapshot = value);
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
        public async IAsyncEnumerable<(string Path, CloudObject File)> ListTrashAsync(string bucketId, string prefix,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.Yield();
            if (Trash is { } item)
                yield return (item.Name, item.File with { TrashOrigin = new(item.File.FileId, "Shares/IT", "group") });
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
        public void Seed(string name, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var file = new CloudObject(Guid.NewGuid().ToString("N"), "CloudInlet/" + name, bytes.Length,
                Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(), DateTimeOffset.UtcNow);
            lock (_gate) { _latest[file.Key] = (file, bytes); _versionKeys.Add(file.Key); }
        }
        public void Remove(string name) { lock (_gate) _latest.Remove("CloudInlet/" + name); }
        public async IAsyncEnumerable<CloudObject> ListAsync(string bucket, string prefix, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (FailList) throw new IOException("Interrupted listing.");
            foreach (var file in Objects) { ct.ThrowIfCancellationRequested(); yield return file; }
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
        public Task DeleteReviewedAsync(string bucket, CloudObject expected, bool permanently,
            IProgress<CloudDeletionProgress>? progress, CancellationToken token)
        {
            if (progress is ICloudTrashGroup { GroupId: { } id } folder) Groups.Add((id, folder.Depth));
            return permanently ? ((ICloudStore)this).DeleteHistoryReviewedAsync(bucket, expected, token) :
                ((ICloudStore)this).HideReviewedAsync(bucket, expected, token);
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
