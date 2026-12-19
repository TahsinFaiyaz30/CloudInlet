namespace CloudInlet.Core;

public enum TransferPhase { Queued, Hashing, Uploading, Downloading, Verifying, Retrying, Paused }
public sealed record TransferSnapshot(string Id, string RootName, string RelativePath,
    ActivityKind Kind, TransferPhase Phase, long Bytes, long TotalBytes)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public CloudOperationControl? Control { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Sync.CloudBatchDetails? Details { get; init; }
    public double BytesPerSecond { get; init; }
    public string? LocalRoot { get; init; }
    public CloudDeletionProgress? Deletion { get; init; }
    public string? OperationLabel { get; init; }
    public string? SelectionName { get; init; }
}
public enum UploadMode { Intelligent, MaximumThroughput, Manual }
public enum ActivityKind { Upload, Download, Delete, Restore, Conflict, Backup, Information, Error, FolderSync, Review, Waiting, Retrying, Move, Copy, Cancelled }
/// <summary>The exact root and cloud namespace that produced an event. Contains no credentials.</summary>
public sealed record ActivityLocation(string RootPath, string? BackupName, string RelativePath, string BucketId, string Prefix);
public sealed record ActivityEvent(DateTimeOffset Time, ActivityKind Kind, string Path, string Message,
    long Bytes = 0, bool Completed = true)
{
    public ActivityLocation? Location { get; init; }
    public string? TransferJobId { get; init; }
    public string? SelectionName { get; init; }
    // A historical row must never authorize work against a later issue at the same path.
    public Guid? SyncActionId { get; init; }
}
public enum PinMode { OnlineOnly, Available, AlwaysAvailable }
public enum ClientState { NotConnected, Connecting, Syncing, UpToDate, Paused, Offline, Attention }
public sealed record SyncSnapshot(ClientState State, string Message, int Pending = 0,
    int FileCount = 0, long CloudBytes = 0, long LocalBytes = 0,
    long TransferredBytes = 0, long TransferTotalBytes = 0, DateTimeOffset? LastSync = null)
{
    public CloudDeletionProgress? Deletion { get; init; }
    public TransferSnapshot? DeletionItem { get; init; }
    public IReadOnlyList<TransferSnapshot> AdditionalDeletions { get; init; } = [];
    public IReadOnlyList<TransferSnapshot> Transfers { get; init; } = [];
    /// <summary>False while any participating transfer is still discovering its full inventory.</summary>
    public bool TransferTotalKnown { get; init; } = true;
    public int ActiveTransfers { get; init; }
    public int QueuedTransfers { get; init; }
    public double UploadBytesPerSecond { get; init; }
    public double DownloadBytesPerSecond { get; init; }
}

public sealed record BackupFolder(string Name, string OriginalPath, string DestinationPath);
public sealed record CustomBackupFolder(string Name, string SourcePath, string Prefix);
/// <summary>A literal file or folder selection, scoped to one local sync root.</summary>
public sealed record SelectedExclusion(string RootPath, string RelativePath, bool IsFolder, bool Enabled = true);
public enum ExclusionTarget { Files, Folders, All }
/// <summary>A name or path pattern built by the UI, optionally scoped to one local root.</summary>
public sealed record GuidedExclusion(string Pattern, ExclusionTarget Target, string? RootPath = null,
    string? RelativeDirectory = null, bool Enabled = true);
/// <summary>Verified local-root migration keeps its existing sync baseline and selects the native identity explicitly.</summary>
public sealed record SyncRootBinding(string RootPath, string StateName, bool CanonicalRegistration, string AccountId, string BucketId, string Prefix);
public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public string KeyId { get; init; } = "";
    public string BucketId { get; init; } = "";
    public string BucketName { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string? PreviousBackupAccountId { get; init; }
    public string RootPath { get; init; } = BuildInfo.DefaultRootPath;
    public string Prefix { get; init; } = "CloudInlet/";
    public bool StartAtSignIn { get; init; } = true;
    public bool ReviewRemoteChanges { get; init; }
    public bool PermanentlyDeleteCloudHistory { get; init; }
    public bool FilesOnDemand { get; init; } = true;
    public bool PauseOnMetered { get; init; } = true;
    public bool PauseOnBatterySaver { get; init; } = true;
    public int UploadConcurrency { get; init; } = 4;
    public int DownloadConcurrency { get; init; } = 4;
    public UploadMode UploadMode { get; init; } = UploadMode.Intelligent;
    public long UploadBytesPerSecond { get; init; }
    public long DownloadBytesPerSecond { get; init; }
    public int PollSeconds { get; init; } = 60;
    public string Theme { get; init; } = "System";
    public Notifications.NotificationPreferences Notifications { get; init; } = new();
    public List<string> Exclusions { get; init; } = ["~$*"];
    /// <summary>Disabled legacy expressions retain their original syntax and matching semantics.</summary>
    public List<string> DisabledLegacyExclusions { get; init; } = [];
    public List<SelectedExclusion> SelectedExclusions { get; init; } = [];
    public List<GuidedExclusion> GuidedExclusions { get; init; } = [];
    public List<BackupFolder> Backups { get; init; } = [];
    public List<CustomBackupFolder> CustomBackups { get; init; } = [];
    public List<SyncRootBinding> RootBindings { get; init; } = [];
    public bool IsConfigured => BucketId.Length > 0 && KeyId.Length > 0;
}

public delegate Task HydrationHandler(CloudObject file, long offset, long length, Stream destination, CancellationToken cancellationToken);
