using System.Collections.ObjectModel;
using System.ComponentModel;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Transfers;

namespace CloudInlet.ViewModels;

public sealed class ClientViewModel : INotifyPropertyChanged
{
    private readonly ClientController _controller;
    private readonly bool _tray;
    private ActivityEvent[] _lastActivity = [];
    private AppSettings[] _targetProfiles = [];
    private bool _targetPreview, _targetWeb;
    private int _targetVersion;
    private readonly Dictionary<string, TransferItem> _transferItems = new(StringComparer.Ordinal);
    private IReadOnlyList<CloudJobItem> _cloudJobs = [];
    public ActivityFilter SelectedActivityFilter { get; private set; } = ActivityFilter.All;
    public IReadOnlyList<ActivityFilter> AvailableActivityFilters { get; private set; } = [];
    public string ActivityQuery { get; private set; } = "";
    public ClientPreview? Preview { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ActivityItem> Activity { get; } = [];
    public ObservableCollection<ActivityItem> RecentActivity { get; } = [];
    public ObservableCollection<TransferItem> ActiveTransfers { get; } = [];
    public ObservableCollection<TransferItem> QueuedTransfers { get; } = [];
    public ObservableCollection<TransferItem> RecentTransfers { get; } = [];
    public ObservableCollection<object> ActivityRows { get; private set; } = [];
    public string StatusTitle { get; private set; } = "Ready to connect";
    public string StatusDescription { get; private set; } = "Open Cloud services to connect your storage.";
    public string StatusGlyph { get; private set; } = "\uE753";
    public string PendingLabel { get; private set; } = "Connect your account to start syncing";
    public string LastSyncLabel { get; private set; } = "No sync completed yet";
    public string LastSyncFullLabel { get; private set; } = "";
    public string BucketLabel { get; private set; } = "Cloud storage";
    public string PauseLabel { get; private set; } = "Pause syncing";
    public bool IsTransferPauseActive => Preview is { } preview
        ? preview.ManualPauseActive || preview.Snapshot.State == ClientState.Paused : _controller.IsTransferPauseActive;
    public bool HasActivity { get; private set; }
    public bool IsConfigured { get; private set; }
    public bool IsProgressVisible { get; private set; }
    public bool IsProgressIndeterminate { get; private set; }
    public double Progress { get; private set; }
    public string ProgressLabel { get; private set; } = "";
    public string StorageSummary { get; private set; } = "";
    public bool HasStatusDetail { get; private set; }
    public bool HasLastSync { get; private set; }
    public bool HasPending { get; private set; }
    public bool HasStorageSummary { get; private set; }
    public bool HasTransfers { get; private set; }
    public bool HasQueue { get; private set; }
    public bool HasActivityRows { get; private set; }
    public bool HasTransferSummary { get; private set; }
    public string TransferSummary { get; private set; } = "";
    public string ActivityStatusSummary => string.Join(" · ", new[]
    {
        HasStatusDetail ? StatusDescription : "", HasLastSync ? LastSyncLabel : "", TransferSummary, TransferSpeedSummary
    }.Where(part => part.Length > 0).Distinct());
    public bool HasReview { get; private set; }
    public string AdditionalTransfersSummary { get; private set; } = "";
    public bool HasAdditionalTransfers { get; private set; }
    public string QueueSummary { get; private set; } = "";
    public string QueueCoverage { get; private set; } = "";
    public string TransferSpeedSummary { get; private set; } = "";
    public bool HasTransferSpeed { get; private set; }

    public ClientViewModel(ClientController controller, bool tray = false)
    {
        _tray = tray;
        _controller = controller;
        Refresh();
    }

    // Changed can originate from the background worker or a Cloud Files callback.
    // Both windows refresh this model on their own dispatcher.
    public void Refresh(IReadOnlyList<TransferJobSnapshot>? cloudJobs = null)
    {
        var snapshot = Preview?.Snapshot ?? _controller.Snapshot;
        var settings = Preview?.Settings ?? _controller.Settings;
        var profiles = Preview is null ? _controller.BackupProfiles.Where(p => p.Settings.IsConfigured).Select(p => p.Settings).ToArray() : [settings];
        IsConfigured = profiles.Any(p => p.IsConfigured);
        var progress = ProgressPresentation.ForSnapshot(snapshot);
        StatusTitle = snapshot.State switch
        {
            ClientState.NotConnected => "Ready to connect",
            ClientState.Connecting => "Connecting to your cloud",
            ClientState.Syncing when snapshot.Transfers.Count > 0 && snapshot.Transfers.All(row => row.Control?.IsPaused == true)
                => snapshot.Transfers.Any(row => row.Control?.IsPausing == true) ? "Pausing transfers…" : "Transfers paused",
            ClientState.Syncing when snapshot.Deletion is not null => "Syncing your files",
            ClientState.Syncing => progress.Label.Length == 0 ? "Checking for changes" : "Syncing your files",
            ClientState.UpToDate => "Your files are up to date",
            ClientState.Paused => "Syncing is paused",
            // An aggregated status may start with the affected folder or account name.
            ClientState.Attention when snapshot.Message.Contains("Backup continues. ", StringComparison.Ordinal)
                => "Review conflicting names",
            ClientState.Attention when snapshot.Message.StartsWith("Sync stopped for selected items.", StringComparison.Ordinal)
                => "Items stopped",
            ClientState.Offline => "Waiting for a connection",
            _ => "Your attention is needed"
        };
        StatusGlyph = snapshot.State switch
        {
            ClientState.UpToDate => "\uE73E",
            ClientState.Syncing or ClientState.Connecting => "\uE895",
            ClientState.Paused => "\uE769",
            ClientState.Attention => "\uE7BA",
            ClientState.Offline => "\uEB55",
            _ => "\uE753"
        };
        StatusDescription = snapshot.Message;
        HasStatusDetail = (snapshot.State is ClientState.Attention or ClientState.Offline or ClientState.Paused or ClientState.Syncing) &&
            !string.IsNullOrWhiteSpace(snapshot.Message) && snapshot.Message != StatusTitle &&
            snapshot.Message is not ("Sync paused" or "Syncing is paused" or "Paused" or "Syncing" or "Syncing your files");
        HasLastSync = snapshot.LastSync.HasValue && snapshot.State == ClientState.UpToDate;
        HasPending = IsConfigured && snapshot.Pending > 0;
        HasStorageSummary = IsConfigured && (snapshot.LastSync.HasValue || snapshot.FileCount > 0);
        PendingLabel = snapshot.Pending > 0 ? $"{snapshot.Pending:N0} file{(snapshot.Pending == 1 ? "" : "s")} waiting to sync" : "";
        LastSyncLabel = snapshot.LastSync is { } time ? FormatLastSync(time) : "";
        LastSyncFullLabel = snapshot.LastSync is { } fullTime ? fullTime.ToLocalTime().ToString("f") : "";
        StorageSummary = HasStorageSummary ? $"{snapshot.FileCount:N0} files · {FormatSize(snapshot.CloudBytes)} in cloud · {FormatSize(snapshot.LocalBytes)} on this PC" : "";
        BucketLabel = IsConfigured ? settings.BucketName : "Cloud storage";
        PauseLabel = IsTransferPauseActive ? "Resume syncing" : "Pause syncing";
        IsProgressVisible = snapshot.DeletionItem is null && (snapshot.State is ClientState.Syncing or ClientState.Connecting) && progress.Label.Length > 0;
        Progress = progress.Value;
        ProgressLabel = progress.Label;
        IsProgressIndeterminate = progress.IsIndeterminate;
        TransferSpeedSummary = snapshot.State != ClientState.Paused ? string.Join(" · ", new[]
        {
            snapshot.UploadBytesPerSecond > 0 ? $"↑ {FormatSpeed(snapshot.UploadBytesPerSecond)}" : "",
            snapshot.DownloadBytesPerSecond > 0 ? $"↓ {FormatSpeed(snapshot.DownloadBytesPerSecond)}" : ""
        }.Where(value => value.Length > 0)) : "";
        HasTransferSpeed = TransferSpeedSummary.Length > 0;
        var issues = Preview is null ? _controller.ActiveSyncIssues() :
            Preview.Activity.Where(item => item.SyncActionId.HasValue).GroupBy(item => item.SyncActionId!.Value)
                .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Time)!);
        HasReview = issues.Values.Any(e => e.Kind == ActivityKind.Review) ||
            snapshot.Message.StartsWith("Review required:", StringComparison.Ordinal);
        var events = ActivityTimeline.Rows(Preview?.Activity ?? _controller.Activity, issues, snapshot.Transfers, _tray ? 3 : int.MaxValue);
        if (!_lastActivity.SequenceEqual(events))
        {
            _lastActivity = events;
            // Keep the same row, focus and expansion when a retry changes state or succeeds.
            var attempts = new Dictionary<ActivityTimeline.Target, ActivityItem>();
            foreach (var row in Activity)
                if (ActivityTimeline.Unfinished(row.Event) && ActivityTimeline.Identify(row.Event) is { } target)
                    attempts.TryAdd(target, row);
            var retained = Activity.Where(row => !ActivityTimeline.Unfinished(row.Event) || ActivityTimeline.Identify(row.Event) is null)
                .GroupBy(row => row.Event).ToDictionary(group => group.Key, group => new Queue<ActivityItem>(group));
            var history = new List<ActivityItem>(events.Length);
            foreach (var item in events)
            {
                if (ActivityTimeline.Identify(item) is { } key && attempts.Remove(key, out var attempt) && item.Time >= attempt.Event.Time)
                {
                    attempt.Update(item);
                    history.Add(attempt);
                }
                else history.Add(retained.TryGetValue(item, out var matches) && matches.Count > 0
                    ? matches.Dequeue() : new ActivityItem(item));
            }
            ReplaceIfChanged(Activity, history);
            ReplaceIfChanged(RecentActivity, history.Take(3).ToArray());
        }
        HasActivity = events.Length > 0;
        RefreshTransfers(snapshot);
        var preview = Preview is not null;
        var web = _controller.Web.IsConfigured;
        if (_targetVersion == 0 || _targetPreview != preview || _targetWeb != web ||
            !Enumerable.SequenceEqual<AppSettings>(_targetProfiles, profiles, ReferenceEqualityComparer.Instance))
        {
            _targetProfiles = profiles;
            _targetPreview = preview;
            _targetWeb = web;
            _targetVersion++;
        }
        foreach (var row in Activity)
        {
            row.Actions.SetIssue(row.Event.SyncActionId is { } id && issues.ContainsKey(id) ? id : null, row.Event.Kind == ActivityKind.Review);
            if (row.TargetVersion == _targetVersion) continue;
            row.TargetVersion = _targetVersion;
            row.Actions.SetTarget(row.Event.SelectionName is not null ? null :
                profiles.Select(p => ActivityLocationResolver.ForActivity(row.Event, p)).FirstOrDefault(t => t is not null), preview, web);
        }
        foreach (var row in _transferItems.Values)
        {
            if (row.TargetVersion == _targetVersion) continue;
            row.TargetVersion = _targetVersion;
            row.Actions.SetTarget(row.Transfer.SelectionName is not null ? null : row.Transfer.LocalRoot is null
                ? ActivityLocationResolver.ForTransfer(row.Transfer, settings)
                : profiles.Select(p => ActivityLocationResolver.ForTransfer(row.Transfer, p)).FirstOrDefault(t => t is not null), preview, web);
        }
        if (HasTransferSummary && snapshot.State == ClientState.Syncing && HasTransfers)
        {
            StatusDescription = TransferSummary;
            HasStatusDetail = true;
        }
        RefreshCloudJobs(cloudJobs ?? []);
        RefreshActivityRows();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public void SelectActivityFilter(ActivityFilter filter)
    {
        if (SelectedActivityFilter == filter) return;
        SelectedActivityFilter = filter;
        RefreshActivityRows();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public void SetActivityQuery(string query)
    {
        query = query.Trim();
        if (ActivityQuery == query) return;
        if (ActivityQuery.Length == 0 && query.Length > 0) SelectedActivityFilter = ActivityFilter.All;
        ActivityQuery = query;
        RefreshActivityRows();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }


    private void RefreshTransfers(SyncSnapshot snapshot)
    {
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        var attempts = Activity.Where(row => ActivityTimeline.Unfinished(row.Event) && row.Event.Location is not null)
            .Select(row => row.Event.Location!.RootPath + "|" + row.Event.Location.RelativePath.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = new List<TransferItem>();
        var queued = new List<TransferItem>();
        var explainedRetries = 0;
        int activeRows = 0, queueRows = 0, retryCount = 0, pausedCount = 0;
        foreach (var transfer in snapshot.Transfers)
        {
            // A retry already has a row with its explanation and action.
            if (transfer.Phase == TransferPhase.Retrying && transfer.LocalRoot is { } root &&
                attempts.Contains(root + "|" + transfer.RelativePath.Replace('\\', '/')))
            {
                explainedRetries++;
                continue;
            }
            var waiting = snapshot.State == ClientState.Paused ||
                transfer.Phase is TransferPhase.Queued or TransferPhase.Paused or TransferPhase.Retrying;
            if (_tray && (waiting || active.Count >= 3))
            {
                // Only the first three live transfers have containers in the tray.
                // Count the other states without creating rows or probing locations.
                if (waiting) queueRows++; else activeRows++;
                if (transfer.Phase == TransferPhase.Retrying) retryCount++;
                if (transfer.Phase == TransferPhase.Paused) pausedCount++;
                continue;
            }
            if (!liveIds.Add(transfer.Id)) continue;
            // A root needing attention does not stop another root's live
            // traffic. Global pause suppresses all displayed wire rates.
            var displayed = snapshot.State == ClientState.Paused ? transfer with { Phase = TransferPhase.Paused, BytesPerSecond = 0 } : transfer;
            if (!_transferItems.TryGetValue(transfer.Id, out var row))
            {
                row = new TransferItem(displayed);
                _transferItems.Add(transfer.Id, row);
            }
            else row.Update(displayed);
            if (displayed.Phase is TransferPhase.Queued or TransferPhase.Paused or TransferPhase.Retrying) queued.Add(row);
            else active.Add(row);
        }
        foreach (var id in _transferItems.Keys.Where(id => !liveIds.Contains(id)).ToArray()) _transferItems.Remove(id);
        ReplaceIfChanged(ActiveTransfers, active);
        ReplaceIfChanged(QueuedTransfers, queued);
        ReplaceIfChanged(RecentTransfers, active.Take(3).ToArray());
        var paused = snapshot.State == ClientState.Paused;
        var activeCount = paused ? 0 : Math.Max(snapshot.ActiveTransfers, active.Count + activeRows);
        var queueCount = Math.Max(snapshot.QueuedTransfers - explainedRetries + (paused ? snapshot.ActiveTransfers : 0), queued.Count + queueRows);
        HasTransfers = activeCount > 0;
        HasQueue = queueCount > 0;
        HasTransferSummary = HasTransfers || HasQueue;
        AdditionalTransfersSummary = activeCount > RecentTransfers.Count ? $"{activeCount - RecentTransfers.Count:N0} more in progress" : "";
        HasAdditionalTransfers = AdditionalTransfersSummary.Length > 0;
        retryCount = paused ? 0 : retryCount + queued.Count(item => item.Transfer.Phase == TransferPhase.Retrying);
        pausedCount = paused ? queueCount : pausedCount + queued.Count(item => item.Transfer.Phase == TransferPhase.Paused);
        var waitingCount = queueCount - retryCount - pausedCount;
        TransferSummary = string.Join(" · ", new[]
        {
            activeCount > 0 ? $"{activeCount:N0} in progress" : "",
            waitingCount > 0 ? $"{waitingCount:N0} queued" : "",
            pausedCount > 0 ? $"{pausedCount:N0} paused" : "",
            retryCount > 0 ? $"{retryCount:N0} awaiting retry" : ""
        }.Where(value => value.Length > 0));
        QueueSummary = queueCount > 0 ? $"{queueCount:N0} file{(queueCount == 1 ? "" : "s")} queued" : "";
        QueueCoverage = queued.Count > 0 && queueCount > queued.Count ? $"Showing details for the next {queued.Count:N0} of {queueCount:N0} pending files." : "";
    }

    private void RefreshCloudJobs(IReadOnlyList<TransferJobSnapshot> snapshots)
    {
        if (snapshots.Count == 0) { _cloudJobs = []; return; }
        var previous = _cloudJobs.ToDictionary(item => item.Job.Plan.Id, StringComparer.Ordinal);
        var recent = snapshots.Where(job => job.State is TransferJobState.Completed or TransferJobState.Cancelled)
            .OrderByDescending(job => job.Plan.CreatedUtc).Take(20);
        var displayed = snapshots.Where(job => job.State is not (TransferJobState.Completed or TransferJobState.Cancelled))
            .OrderByDescending(job => job.Plan.CreatedUtc).Concat(recent);
        _cloudJobs = displayed.Select(job =>
        {
            if (!previous.TryGetValue(job.Plan.Id, out var item)) return new CloudJobItem(job, Preview is null);
            item.Update(job, Preview is null);
            return item;
        }).ToArray();
    }

    private void RefreshActivityRows()
    {
        var waitingJobs = _cloudJobs.Where(job => job.CanResume);
        var finishedJobs = _cloudJobs.Where(job => !job.IsRunning && !job.CanResume).ToArray();
        var jobIds = _cloudJobs.Select(row => row.Job.Plan.Id).ToHashSet(StringComparer.Ordinal);
        IEnumerable<object> history = Activity.Where(row => row.Event.TransferJobId is not { } id || !jobIds.Contains(id));
        if (finishedJobs.Length > 0)
            history = history.Concat(finishedJobs).OrderByDescending(row =>
                row is ActivityItem file ? file.Event.Time : ((CloudJobItem)row).Job.Plan.CreatedUtc);
        var all = ActiveTransfers.Cast<object>().Concat(_cloudJobs.Where(job => job.IsRunning))
            .Concat(QueuedTransfers).Concat(waitingJobs).Concat(history).ToArray();
        var present = all.Select(ActivityFilters.For).ToHashSet();
        AvailableActivityFilters = ActivityFilters.Order.Where(tab => tab == ActivityFilter.All || tab == SelectedActivityFilter || present.Contains(tab)).ToArray();
        var terms = ActivityQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var visible = all.Where(item => (SelectedActivityFilter == ActivityFilter.All || ActivityFilters.For(item) == SelectedActivityFilter)
            && (terms.Length == 0 || ActivityFilters.Matches(item, terms))).ToArray();
        if (!ActivityRows.SequenceEqual(visible))
        {
            // Preserve scroll position for live updates. A disjoint view gets a fresh virtualized source.
            var retained = ActivityRows.ToHashSet();
            var overlap = visible.Count(retained.Contains);
            // Hundreds of single WinUI collection events can starve scrolling for
            // seconds. Keep incremental edits for normal churn, bind once for a burst.
            if (overlap == 0 || ActivityRows.Count + visible.Length - 2 * overlap > 48)
                ActivityRows = new ObservableCollection<object>(visible);
            else ReplaceIfChanged(ActivityRows, visible);
        }
        HasActivityRows = visible.Length > 0;
    }

    private static void ReplaceIfChanged<T>(ObservableCollection<T> collection, IReadOnlyList<T> rows)
    {
        // Progress updates reuse row objects. Keeping their containers avoids
        // resetting scroll position and rebuilding a virtualized list each tick.
        if (collection.SequenceEqual(rows)) return;
        var retained = new HashSet<T>(rows);
        var current = new HashSet<T>(collection);
        for (var index = collection.Count - 1; index >= 0; index--)
            if (!retained.Contains(collection[index])) collection.RemoveAt(index);
        for (var index = 0; index < rows.Count; index++)
        {
            if (index < collection.Count && EqualityComparer<T>.Default.Equals(collection[index], rows[index])) continue;
            var previous = current.Contains(rows[index]) ? collection.IndexOf(rows[index]) : -1;
            if (previous >= 0) collection.Move(previous, index); else collection.Insert(index, rows[index]);
        }
    }

    public void SetPreview(ClientPreview? preview)
    {
        if (preview is not null && !Environment.GetCommandLineArgs().Contains("--ui-smoke"))
            throw new InvalidOperationException("Presentation fixtures are available only during isolated UI validation.");
        Preview = preview;
        Refresh();
    }

    public static string FormatSize(long bytes) => ProgressPresentation.FormatSize(bytes);

    public static string FormatSpeed(double bytesPerSecond)
    {
        string[] units = ["B/s", "KiB/s", "MiB/s", "GiB/s", "TiB/s"];
        var value = double.IsFinite(bytesPerSecond) ? Math.Max(0, bytesPerSecond) : 0;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private static string FormatLastSync(DateTimeOffset time)
    {
        var elapsed = DateTimeOffset.UtcNow - time;
        if (elapsed.TotalMinutes < 1) return "Last synced just now";
        if (elapsed.TotalHours < 1) return $"Last synced {(int)elapsed.TotalMinutes} min ago";
        if (elapsed.TotalHours < 24) return $"Last synced {(int)elapsed.TotalHours} hr ago";
        return $"Last synced {time.ToLocalTime():g}";
    }
}

public sealed class ActivityItem(ActivityEvent activity) : IActivityActionRow, INotifyPropertyChanged
{
    public ActivityEvent Event { get; private set; } = activity;
    internal void Update(ActivityEvent item)
    {
        if (item == Event) return;
        TargetVersion = 0;
        Event = item;
        if (!ActivityTimeline.Unfinished(item)) _expanded = false;
        PropertyChanged?.Invoke(this, new(null));
    }
    internal int TargetVersion { get; set; }
    public ActivityRowActions Actions { get; } = new();
    // History and live transfers share the same WinUI template. Missing
    // bindings otherwise leave the default (visible) buttons on completed rows.
    public Microsoft.UI.Xaml.Visibility DetailsVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility PauseVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility CancelVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public string PauseLabel => "";
    public string PauseGlyph => "";
    public string SpeedText => "";
    public Microsoft.UI.Xaml.Visibility SpeedVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility ProgressVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility ProgressLabelVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public string ProgressLabel => "";
    public double Progress => 0;
    public bool IsIndeterminate => false;
    public string Location => Event.SelectionName is null ? Path : Event.Location?.BackupName ?? "";
    public string ProgressAccessibleName => "";
    public string Title => Event.Kind switch
    {
        ActivityKind.Upload => Event.Completed ? "Uploaded" : "Uploading",
        ActivityKind.Download => Event.Completed ? "Downloaded" : "Downloading",
        ActivityKind.Delete when Event.Message.StartsWith("Permanently deleted", StringComparison.Ordinal) => "Permanently deleted",
        ActivityKind.Cancelled => "Cancelled",
        ActivityKind.Copy => "Copied",
        ActivityKind.Move => "Moved",
        ActivityKind.Delete when Event.Message.EndsWith("to cloud Trash.", StringComparison.Ordinal) => "Moved to Trash",
        ActivityKind.Delete => "Removed",
        ActivityKind.Restore => "Restored",
        ActivityKind.Backup when Event.Message.Contains("enabled", StringComparison.OrdinalIgnoreCase) => "Backup enabled",
        ActivityKind.Backup when Event.Message.Contains("stopped", StringComparison.OrdinalIgnoreCase) || Event.Message.Contains("restored to", StringComparison.OrdinalIgnoreCase) => "Backup stopped",
        ActivityKind.Backup when Event.Message.Contains("Recovered", StringComparison.OrdinalIgnoreCase) => "Backup recovered",
        ActivityKind.Backup => "Folder backup",
        ActivityKind.FolderSync => "Folder sync",
        ActivityKind.Conflict => "Conflict preserved",
        ActivityKind.Review => "Review requested",
        ActivityKind.Waiting => "Waiting for file",
        ActivityKind.Retrying => "Retrying",
        ActivityKind.Error => "Needs attention",
        _ => "CloudInlet"
    };
    public string FileName => Event.SelectionName ?? (string.IsNullOrEmpty(Event.Path) ? Event.Message : Event.Path.Replace('\\', '/').Split('/').Last());
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool _expanded;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail) && Detail != FileName;
    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
            PropertyChanged?.Invoke(this, new(nameof(TrayDetailVisibility)));
        }
    }
    public Microsoft.UI.Xaml.Visibility TrayDetailVisibility => HasDetail && Expanded ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string Detail => Event.Message;
    public string Path => Event.Path;
    public string TimeText => Event.Time.LocalDateTime.Date == DateTime.Today ? Event.Time.ToLocalTime().ToString("t") : Event.Time.ToLocalTime().ToString("g");
    public string TimeFullText => Event.Time.ToLocalTime().ToString("f");
    public string SizeText => Event.Bytes > 0 ? ClientViewModel.FormatSize(Event.Bytes) : "";
    public string Summary => string.Join(" · ", new[] { Title, SizeText, TimeText }.Where(value => value.Length > 0));
    public string StatusLine => Summary;
    public Microsoft.UI.Xaml.Visibility DetailVisibility => Event.Kind is ActivityKind.Cancelled or ActivityKind.Error or ActivityKind.Conflict or ActivityKind.Delete or ActivityKind.Waiting or ActivityKind.Retrying or ActivityKind.Review
        ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string Glyph => Event.Kind switch
    {
        ActivityKind.Upload => "\uE898",
        ActivityKind.Download => "\uE896",
        ActivityKind.Cancelled => "\uE711",
        ActivityKind.Copy => "\uE8C8",
        ActivityKind.Move => "\uE8DE",
        ActivityKind.Delete => "\uE74D",
        ActivityKind.Restore => "\uE777",
        ActivityKind.Backup or ActivityKind.FolderSync => "\uE8B7",
        ActivityKind.Review => "\uE8A1",
        ActivityKind.Waiting => "\uE823",
        ActivityKind.Retrying => "\uE72C",
        ActivityKind.Conflict or ActivityKind.Error => "\uE7BA",
        _ => "\uE946"
    };
    public override string ToString() => $"{Title}: {FileName}. {Detail}. {TimeText}.";
}

public sealed class TransferItem : INotifyPropertyChanged, IActivityActionRow
{
    private TransferSnapshot _transfer;
    public TransferSnapshot Transfer => _transfer;
    internal int TargetVersion { get; set; }
    public ActivityRowActions Actions { get; } = new();
    public event PropertyChangedEventHandler? PropertyChanged;
    public TransferItem(TransferSnapshot transfer) => _transfer = transfer;
    public string Id => _transfer.Id;
    public string FileName => _transfer.SelectionName ?? _transfer.RelativePath.Replace('\\', '/').Split('/').Last();
    public string Path => _transfer.RelativePath;
    public string Location => _transfer.SelectionName is not null ? _transfer.RootName :
        string.IsNullOrEmpty(_transfer.RootName) ? Path : $"{_transfer.RootName} · {Path}";
    public string Glyph => _transfer.Kind switch
    {
        ActivityKind.Copy => "\uE8C8",
        ActivityKind.Move => "\uE8DE",
        ActivityKind.Delete => "\uE74D",
        ActivityKind.Download => "\uE896",
        _ => "\uE898"
    };
    public Microsoft.UI.Xaml.Visibility DetailsVisibility => _transfer.Details is null
        ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public Microsoft.UI.Xaml.Visibility PauseVisibility => _transfer.Control is { CanPause: true, IsStopping: false, IsClosed: false }
        ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility CancelVisibility => _transfer.Control is { IsStopping: false, IsClosed: false }
        ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string PauseLabel => _transfer.Control?.IsPaused == true ? "Resume" : "Pause";
    public string PauseGlyph => _transfer.Control?.IsPaused == true ? "\uE768" : "\uE769";
    public void TogglePause()
    {
        _transfer.Control?.TogglePause();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public void Cancel()
    {
        _transfer.Control?.Cancel();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public string Phase => _transfer.Control?.IsStopping == true ? "Stopping…" :
        _transfer.Control?.IsPausing == true ? "Pausing…" :
        _transfer.Control?.IsPaused == true ? "Paused" : _transfer.OperationLabel ?? _transfer.Phase switch
    {
        TransferPhase.Queued => _transfer.Kind == ActivityKind.Download ? "Queued for download" : "Queued for upload",
        TransferPhase.Hashing => _transfer.Kind == ActivityKind.Download ? "Preparing download" : "Preparing upload",
        TransferPhase.Uploading => "Uploading",
        TransferPhase.Downloading => "Downloading",
        TransferPhase.Verifying => _transfer.Kind == ActivityKind.Download ? "Verifying download" : "Verifying upload",
        TransferPhase.Retrying => _transfer.Kind == ActivityKind.Download ? "Download awaiting next sync" : "Upload awaiting next sync",
        TransferPhase.Paused => _transfer.Kind == ActivityKind.Download ? "Download paused" : "Upload paused",
        _ => "Transferring"
    };
    public string Summary => _transfer.TotalBytes > 0 && IsIndeterminate
        ? $"{Phase} · {ClientViewModel.FormatSize(_transfer.TotalBytes)}" : Phase;
    public string ProgressLabel => ProgressPresentation.ForTransfer(_transfer).Label;
    public Microsoft.UI.Xaml.Visibility ProgressLabelVisibility => ProgressLabel.Length > 0 && _transfer.Phase != TransferPhase.Queued
        ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string SpeedText => _transfer.Control?.IsPaused != true && _transfer.Phase is TransferPhase.Uploading or TransferPhase.Downloading &&
        _transfer.BytesPerSecond > 0 ? ClientViewModel.FormatSpeed(_transfer.BytesPerSecond) : "";
    public string StatusLine => string.Join(" · ", new[] { Summary, SpeedText,
        ProgressLabelVisibility == Microsoft.UI.Xaml.Visibility.Visible ? ProgressLabel : "" }.Where(value => value.Length > 0));
    public Microsoft.UI.Xaml.Visibility SpeedVisibility => SpeedText.Length > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public double Progress => ProgressPresentation.ForTransfer(_transfer).Value;
    public bool IsIndeterminate => _transfer.Control?.IsPaused != true && ProgressPresentation.ForTransfer(_transfer).IsIndeterminate;
    public Microsoft.UI.Xaml.Visibility ProgressVisibility =>
        _transfer.Phase == TransferPhase.Queued || (_transfer.Phase is TransferPhase.Paused or TransferPhase.Retrying && _transfer.TotalBytes <= 0)
            ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public Microsoft.UI.Xaml.Visibility DetailVisibility => Microsoft.UI.Xaml.Visibility.Collapsed;
    public string Detail => "";
    public string TimeFullText => "";
    public string ProgressAccessibleName => $"{Location}: {Summary}{(ProgressLabel.Length > 0 ? $" · {ProgressLabel}" : "")}{(SpeedText.Length > 0 ? $" · {SpeedText}" : "")}";
    public void Update(TransferSnapshot transfer)
    {
        if (_transfer == transfer && transfer.Control is null) return;
        if (_transfer.RelativePath != transfer.RelativePath || _transfer.RootName != transfer.RootName ||
            _transfer.LocalRoot != transfer.LocalRoot || _transfer.SelectionName != transfer.SelectionName || _transfer.Kind != transfer.Kind)
            TargetVersion = 0;
        _transfer = transfer;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public override string ToString() => $"{Location}. {Summary}.";
}

public sealed class VersionItem(CloudObject file)
{
    public CloudObject File { get; } = file;
    public string Modified { get; } = file.ModifiedUtc.ToLocalTime().ToString("g");
    public string Size { get; } = ClientViewModel.FormatSize(file.Size);
    public string State { get; } = file.Action == "upload" ? "File version" : "Deletion marker";
    public string Identifier { get; } = file.FileId;
    public override string ToString() => $"{State}, {Modified}, {Size}.";
}

public sealed record SyncFolderItem(string Name, string? BackupName, string RootPath)
{
    public override string ToString() => Name;
}

// Rendering fixtures have no connection to controller state, storage, Windows
// registration, or transfer code. Never used outside the --ui-smoke process.
public sealed record ClientPreview(AppSettings Settings, SyncSnapshot Snapshot, IReadOnlyList<ActivityEvent> Activity)
{
    public IReadOnlyDictionary<string, string>? WindowsFolderPaths { get; init; }
    public int ConnectedOneDriveAccounts { get; init; }
    public bool ManualPauseActive { get; init; }

    public static ClientPreview ForState(ClientState state)
    {
        if (state == ClientState.NotConnected)
            return new(new AppSettings(), new(ClientState.NotConnected, "Open Cloud services to connect your storage."), []);
        var connected = Connected(state == ClientState.Syncing);
        var message = state switch
        {
            ClientState.Paused => "Paused for 1 hour. Syncing resumes at 3:30 PM.",
            ClientState.Offline => "CloudInlet will reconnect automatically when this PC is online.",
            ClientState.Attention => "Review required: 24 files were removed from this PC. Review them before syncing these deletions to B2.",
            _ => connected.Snapshot.Message
        };
        return connected with { Snapshot = connected.Snapshot with { State = state, Message = message, Pending = state == ClientState.Attention ? 24 : connected.Snapshot.Pending } };
    }

    public static ClientPreview Connected(bool transferring = false)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "CloudInlet");
        var settings = new AppSettings { KeyId = "presentation-only", BucketId = "presentation-only", BucketName = "Personal files", RootPath = root,
            Backups = [new("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(root, "Desktop")),
                new("Saved Games", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games"), Path.Combine(root, "Saved Games"))],
            CustomBackups = [new("Projects", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects"), "CloudInlet/Projects/")] };
        var now = DateTimeOffset.UtcNow;
        var activity = new ActivityEvent[] {
            new(now.AddMinutes(-1), ActivityKind.Upload, "Documents/Proposal.docx", "Uploaded", 184320)
                { Location = new(root, null, "Documents/Proposal.docx", settings.BucketId, settings.Prefix) },
            new(now.AddMinutes(-3), ActivityKind.Download, "Pictures/Weekend.jpg", "Downloaded on demand", 2460000)
                { Location = new(root, null, "Pictures/Weekend.jpg", settings.BucketId, settings.Prefix) },
            new(now.AddMinutes(-8), ActivityKind.Backup, "Desktop", "Folder backup enabled")
                { Location = new(root, null, "Desktop", settings.BucketId, settings.Prefix) } };
        var snapshot = transferring
            ? new SyncSnapshot(ClientState.Syncing, "Syncing your files", 5, 1284, 7516192768, 3221225472, 98304, 184320, now.AddMinutes(-10))
            {
                ActiveTransfers = 2, QueuedTransfers = 3,
                UploadBytesPerSecond = 2621440, DownloadBytesPerSecond = 524288,
                Transfers = [
                    new("main:proposal", "CloudInlet", "Documents/Proposal.docx", ActivityKind.Upload, TransferPhase.Uploading, 98304, 184320) { BytesPerSecond = 2621440 },
                    new("main:weekend", "CloudInlet", "Pictures/Weekend.jpg", ActivityKind.Download, TransferPhase.Downloading, 1228800, 2460000) { BytesPerSecond = 524288 },
                    new("main:notes", "CloudInlet", "Desktop/Meeting notes.txt", ActivityKind.Upload, TransferPhase.Queued, 0, 5120),
                    new("projects:report", "Projects", "Reports/Proposal.docx", ActivityKind.Upload, TransferPhase.Queued, 0, 122880),
                    new("main:guide", "CloudInlet", "Documents/Guide.pdf", ActivityKind.Download, TransferPhase.Queued, 0, 2457600)]
            }
            : new SyncSnapshot(ClientState.UpToDate, "All files are in sync", 0, 1284, 7516192768, 3221225472, LastSync: now.AddMinutes(-1));
        return new(settings, snapshot, activity);
    }

    public static ClientPreview ActivityActions()
    {
        var preview = Connected();
        var settings = preview.Settings;
        var custom = settings.CustomBackups[0];
        var now = DateTimeOffset.UtcNow;
        const string path = "Screenshots/A longer screenshot file name from a Windows desktop session.png";
        return preview with { Activity = [
            new(now, ActivityKind.Upload, "Pictures/" + path, "Uploaded", 75612)
                { Location = new(settings.RootPath, null, "Pictures/" + path, settings.BucketId, settings.Prefix) },
            new(now.AddMinutes(-1), ActivityKind.Download, custom.Name + "/Reports/Quarterly report.pdf", "Downloaded", 3145728)
                { Location = new(custom.SourcePath, custom.Name, "Reports/Quarterly report.pdf", settings.BucketId, custom.Prefix) },
            new(now.AddMinutes(-2), ActivityKind.Backup, "Desktop", "Folder backup enabled")
                { Location = new(settings.RootPath, null, "Desktop", settings.BucketId, settings.Prefix) },
            new(now.AddMinutes(-3), ActivityKind.Upload, "Pictures/Old account.png", "Retained history from another account", 1234)
                { Location = new(settings.RootPath, null, "Pictures/Old account.png", "previous-bucket", settings.Prefix) },
            new(now.AddMinutes(-4), ActivityKind.Upload, "Pictures/Legacy history.png", "History without a recorded cloud location", 1234)
        ] };
    }

    public static ClientPreview SoftwareBuildHistory()
    {
        var sample = Connected();
        const string project = "Documents/GitHub/cloudbay/CloudInlet/";
        const string framework = "net8.0-windows10.0.19041.0/win-x64/";
        string[] paths = [
            project + "bin/x64/Debug/" + framework + "Microsoft.Graphics.winmd",
            project + "bin/Debug/" + framework + "netstandard.dll",
            project + "bin/Release/" + framework + "System.Net.WebHeaderCollection.dll",
            project + "bin/Release/" + framework + "Views/DashboardPage.xbf",
            project + "obj/x64/Release/" + framework + "intermediatexaml/Generated Files/XamlTypeInfo.g.cs"
        ];
        long[] sizes = [22876, 100629, 67369, 9104, 47213];
        var now = DateTimeOffset.Now;
        return sample with { Activity = paths.Select((path, index) =>
            new ActivityEvent(now.AddMinutes(-index), ActivityKind.Upload, path, "Uploaded", sizes[index])
            { Location = new(sample.Settings.RootPath, null, path, sample.Settings.BucketId, sample.Settings.Prefix) }).ToArray() };
    }

    public static ClientPreview TransferQueue(int queueCount = 360)
    {
        var preview = Connected(transferring: true);
        var active = new TransferSnapshot[]
        {
            new("main:video", "CloudInlet", "Videos/Screen recording from the weekend.mp4", ActivityKind.Upload, TransferPhase.Uploading, 536870912, 2007883776) { BytesPerSecond = 13107200 },
            new("main:download", "CloudInlet", "Pictures/A long file name from the camera collection.jpg", ActivityKind.Download, TransferPhase.Downloading, 1228800, 2460000) { BytesPerSecond = 786432 },
            new("projects:verify", "Projects", "Reports/Quarterly report.pdf", ActivityKind.Upload, TransferPhase.Verifying, 2457600, 2457600)
        };
        var queued = Enumerable.Range(0, Math.Min(253, queueCount)).Select(index => new TransferSnapshot(
            $"queue:{index}", index % 3 == 0 ? "Projects" : "CloudInlet",
            $"Documents/Project {index:D3}/A document with a longer file name {index:D3}.docx",
            index % 2 == 0 ? ActivityKind.Upload : ActivityKind.Download, TransferPhase.Queued, 0, 184320)).ToArray();
        return preview with
        {
            Snapshot = preview.Snapshot with
            {
                ActiveTransfers = active.Length, QueuedTransfers = queueCount, Pending = active.Length + queueCount,
                UploadBytesPerSecond = 13107200, DownloadBytesPerSecond = 786432,
                Transfers = active.Concat(queued).ToArray(), TransferredBytes = 538099712, TransferTotalBytes = 2012801376
            }
        };
    }
}
