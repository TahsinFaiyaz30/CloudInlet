using CloudInlet.Core;
using CloudInlet.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class ActivityTimelineTests
{
    private static readonly ActivityEvent Failure = new(DateTimeOffset.UtcNow, ActivityKind.Error, "Docs/a.txt", "Locked")
    {
        Location = new(@"C:\Backup", null, "Docs/a.txt", "bucket", "backup/"),
        SyncActionId = Guid.NewGuid()
    };

    [TestMethod]
    public void TrayProjectionMatchesTheFirstThreeResolvedRowsEvenInLargeBatches()
    {
        var log = Enumerable.Range(0, 300).Select(i => Failure with
        {
            Time = Failure.Time.AddSeconds(i), Path = $"File {i}", Location = null,
            Kind = i % 7 == 0 ? ActivityKind.Upload : ActivityKind.Information, Completed = i % 7 != 0
        }).ToArray();
        var issues = new Dictionary<Guid, ActivityEvent>();
        CollectionAssert.AreEqual(ActivityTimeline.Rows(log, issues, []).Take(3).ToArray(),
            ActivityTimeline.Rows(log, issues, [], 3));
    }

    [TestMethod]
    public void ChangedFailureMovesToTopAndSuccessOnlyReplacesThatAttemptAcrossReload()
    {
        var earlier = Failure with { Kind = ActivityKind.Upload, SyncActionId = null, Time = Failure.Time.AddMinutes(-1) };
        var other = Failure with { Location = Failure.Location! with { RelativePath = "Downloads/a.txt" }, Time = Failure.Time.AddSeconds(1), SyncActionId = Guid.NewGuid() };
        var retry = Failure with { Kind = ActivityKind.Waiting, Message = "Retrying", Time = other.Time.AddSeconds(1) };
        ActivityEvent[] log = [retry, other, Failure, earlier];
        var before = ActivityTimeline.Rows(log, new Dictionary<Guid, ActivityEvent> { [retry.SyncActionId!.Value] = retry }, []);
        CollectionAssert.AreEqual(new[] { retry, other, earlier }, before);
        var done = earlier with { Time = retry.Time.AddSeconds(1) };
        CollectionAssert.AreEqual(new[] { done, other, earlier },
            ActivityTimeline.Rows([done, ..log], new Dictionary<Guid, ActivityEvent>(), []));
    }

    [TestMethod]
    public void IdenticalNamesInDifferentRootsBucketsPrefixesAndJobsStaySeparate()
    {
        var l = Failure.Location!;
        var changes = new[] { Failure, Failure with { Location = l with { RootPath = @"D:\Backup" } },
            Failure with { Location = l with { Prefix = "Backup/" } }, Failure with { Location = l with { BucketId = "second" } },
            Failure with { TransferJobId = "job1" }, Failure with { TransferJobId = "job2" } };
        var next = Failure with { Location = l with { RelativePath = @"docs\A.TXT" }, Time = Failure.Time.AddSeconds(1) };
        var shown = ActivityTimeline.Rows([..changes, next], new Dictionary<Guid, ActivityEvent>(), []);
        Assert.AreEqual(changes.Length, shown.Length);
        Assert.AreEqual(next, shown[0]);
    }

    [TestMethod]
    public void LiveTransferSupersedesItsWarningAndARevokedReviewIsNeverOffered()
    {
        var review = Failure with { Kind = ActivityKind.Review, Time = Failure.Time.AddSeconds(1), SyncActionId = Guid.NewGuid() };
        var transfer = new TransferSnapshot("a", "Backup", "Docs/a.txt", ActivityKind.Upload, TransferPhase.Uploading, 3, 12)
            { LocalRoot = Failure.Location!.RootPath };
        var issues = new Dictionary<Guid, ActivityEvent> { [Failure.SyncActionId!.Value] = Failure };
        Assert.AreEqual(0, ActivityTimeline.Rows([review, Failure], issues, [transfer]).Length);
        CollectionAssert.AreEqual(new[] { Failure },
            ActivityTimeline.Rows([review, Failure], issues, [transfer with { Phase = TransferPhase.Retrying }]));
    }
}
