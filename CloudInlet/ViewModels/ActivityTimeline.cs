using CloudInlet.Core;

namespace CloudInlet.ViewModels;

/// <summary>Project the append-only diagnostics into current attempts and completed history.</summary>
internal static class ActivityTimeline
{
    // A Windows name is case insensitive. Cloud namespaces and job IDs need exact matching.
    internal readonly record struct Target(string Root, string Bucket, string Prefix, string Relative, string? Job);
    private static string Windows(string? path) => (path ?? "").Replace('\\', '/').TrimEnd('/').ToUpperInvariant();

    internal static Target? Identify(ActivityEvent item)
    {
        if (item.TransferJobId is { Length: > 0 } job) return new("", "", "", "", job);
        if (item.Location is { } location)
            return new(Windows(location.RootPath), location.BucketId, location.Prefix, Windows(location.RelativePath), null);
        // An unscoped diagnostic (e.g. Windows startup) cannot resolve a file or another diagnostic.
        return string.IsNullOrWhiteSpace(item.Path) ? null : new("", "", "", Windows(item.Path), null);
    }

    internal static bool Unfinished(ActivityEvent item) => !item.Completed ||
        item.Kind == ActivityKind.Cancelled && item.SyncActionId.HasValue ||
        item.Kind is ActivityKind.Error or ActivityKind.Waiting or ActivityKind.Retrying or ActivityKind.Review;

    internal static ActivityEvent[] Rows(IReadOnlyList<ActivityEvent> history,
        IReadOnlyDictionary<Guid, ActivityEvent> live, IReadOnlyList<TransferSnapshot> transfers, int limit = int.MaxValue)
    {
        var moving = transfers.Where(t => t.Phase != TransferPhase.Retrying && t.LocalRoot is not null)
            .Select(t => (Windows(t.LocalRoot), Windows(t.RelativePath))).ToHashSet();
        var seen = new HashSet<Target>();
        var result = new List<ActivityEvent>();
        // Visit newest first. A completed save ends its attempt but must never erase a prior successful save.
        foreach (var item in live.Values.Concat(history.Where(e => e.SyncActionId is not { } id || !live.ContainsKey(id)))
                     .OrderByDescending(e => e.Time))
        {
            if (!item.Completed && item.Kind is ActivityKind.Upload or ActivityKind.Download) continue;
            if (item.Kind == ActivityKind.Review && (item.SyncActionId is not { } id || !live.ContainsKey(id))) continue;
            if (Identify(item) is { } target)
            {
                var first = seen.Add(target);
                if (Unfinished(item) && (!first || moving.Contains((target.Root, target.Relative)))) continue;
            }
            result.Add(item);
            if (result.Count >= limit) break;
        }
        return result.ToArray();
    }
}
