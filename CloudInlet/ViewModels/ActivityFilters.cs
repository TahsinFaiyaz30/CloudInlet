using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.ViewModels;

public enum ActivityFilter
{
    All, Uploading, Downloading, Preparing, Verifying, Discovering, Copying, Moving, Deleting, BackingUp,
    Queued, Paused, Retrying, Review, Interrupted, Errors, Conflicts,
    Uploaded, Downloaded, Backups, FolderSync, Restored, Removed, Completed, Cancelled, Information
}

public static class ActivityFilters
{
    public static IReadOnlyList<ActivityFilter> Order { get; } = Enum.GetValues<ActivityFilter>();

    public static string Label(ActivityFilter tab) => tab switch
    {
        ActivityFilter.All => "All activity", ActivityFilter.BackingUp => "Backing up", ActivityFilter.FolderSync => "Folder sync",
        _ => tab.ToString()
    };

    public static ActivityFilter For(object item) => item switch
    {
        TransferItem { Transfer.Control.IsPaused: true } => ActivityFilter.Paused,
        TransferItem { Transfer.Phase: TransferPhase.Paused } => ActivityFilter.Paused,
        TransferItem { Transfer.Kind: ActivityKind.Copy } => ActivityFilter.Copying,
        TransferItem { Transfer.Kind: ActivityKind.Move } => ActivityFilter.Moving,
        TransferItem { Transfer.Kind: ActivityKind.Delete } => ActivityFilter.Deleting,
        TransferItem file => file.Transfer.Phase switch
        {
            TransferPhase.Hashing => ActivityFilter.Preparing, TransferPhase.Uploading => ActivityFilter.Uploading,
            TransferPhase.Downloading => ActivityFilter.Downloading, TransferPhase.Verifying => ActivityFilter.Verifying,
            TransferPhase.Paused => ActivityFilter.Paused, TransferPhase.Retrying => ActivityFilter.Retrying, _ => ActivityFilter.Queued
        },
        CloudJobItem cloud => cloud.Job.State switch
        {
            TransferJobState.Discovering => ActivityFilter.Discovering, TransferJobState.Paused => ActivityFilter.Paused,
            TransferJobState.Attention => ActivityFilter.Interrupted, TransferJobState.Completed => ActivityFilter.Completed,
            TransferJobState.Cancelled => ActivityFilter.Cancelled, _ when cloud.Job.Plan.IsFolderBackup => ActivityFilter.BackingUp,
            _ => cloud.Job.Plan.Operation == TransferOperation.Copy ? ActivityFilter.Copying : ActivityFilter.Moving
        },
        ActivityItem history => history.Event.Kind switch
        {
            ActivityKind.Cancelled => ActivityFilter.Cancelled,
            ActivityKind.Move or ActivityKind.Copy => ActivityFilter.Completed,
            ActivityKind.Review => ActivityFilter.Review, ActivityKind.Waiting or ActivityKind.Retrying => ActivityFilter.Retrying,
            ActivityKind.Upload => history.Event.Completed ? ActivityFilter.Uploaded : ActivityFilter.Uploading,
            ActivityKind.Download => history.Event.Completed ? ActivityFilter.Downloaded : ActivityFilter.Downloading,
            ActivityKind.Restore => ActivityFilter.Restored, ActivityKind.Delete => ActivityFilter.Removed,
            ActivityKind.Backup => ActivityFilter.Backups, ActivityKind.FolderSync => ActivityFilter.FolderSync,
            ActivityKind.Error => ActivityFilter.Errors, ActivityKind.Conflict => ActivityFilter.Conflicts, _ => ActivityFilter.Information
        },
        _ => throw new ArgumentException("Unknown activity entry.", nameof(item))
    };

    public static bool Matches(object item, string[] terms)
    {
        var content = item switch
        {
            TransferItem file => file.Location + " " + file.StatusLine,
            CloudJobItem cloud => cloud.Route + " " + cloud.Location + " " + cloud.Status + " " + cloud.Job.Error,
            ActivityItem history => history.Location + " " + history.StatusLine + " " + history.Detail,
            _ => ""
        };
        var text = Label(For(item)) + " " + content;
        return terms.All(term => text.Contains(term, StringComparison.CurrentCultureIgnoreCase));
    }
}
