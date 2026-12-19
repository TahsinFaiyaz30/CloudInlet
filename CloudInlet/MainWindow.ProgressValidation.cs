using CloudInlet.Core.Transfers;
using CloudInlet.Core;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task ValidateSyncActivityAsync(TrayWindow tray, string output, ElementTheme theme)
    {
        var sample = ClientPreview.ForState(ClientState.Attention);
        var preview = sample with
        {
            Settings = sample.Settings with { Theme = theme.ToString() },
            Snapshot = sample.Snapshot with { Pending = 1, Message = "Review required: 1 change in 1 sync folder awaiting approval." },
            Activity = [
                sample.Activity[0] with { Kind = ActivityKind.Review, SyncActionId = Guid.NewGuid(), Message = "A newer version is available. Review the change before updating this PC." },
                sample.Activity[1] with { Kind = ActivityKind.Waiting, SyncActionId = Guid.NewGuid(), Message = "Another app is using this file. CloudInlet will retry automatically." },
                sample.Activity[0] with { Time = DateTimeOffset.UtcNow.AddDays(-1) }
            ]
        };
        _viewModel.SetPreview(preview);
        ApplyTheme(theme.ToString());
        AppWindow.Resize(new SizeInt32(1000, 740));
        AppWindow.Show();
        Activate();
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        ShowActivity();
        Refresh();
        await Task.Delay(550);
        if (ActivityStatus.Visibility != Visibility.Visible || ActivityReview.Visibility != Visibility.Visible ||
            _viewModel.RecentActivity.Count(i => i.Actions.IssueVisibility == Visibility.Visible) != 2)
            throw new InvalidOperationException("Activity lost a pending action.");
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"activity-{theme}.png"));
        var existing = _viewModel.RecentActivity.Single(row => row.Event.Kind == ActivityKind.Waiting);
        existing.Expanded = true;
        var retry = preview.Activity[1] with { Kind = ActivityKind.Error, Message = "File still in use.", Time = DateTimeOffset.UtcNow };
        _viewModel.SetPreview(preview with { Activity = [retry, .. preview.Activity] });
        if (_viewModel.Activity.Count != 3 || _viewModel.ActivityRows[0] != existing ||
            _viewModel.RecentActivity[0] != existing || existing.Detail != retry.Message || !existing.Expanded)
            throw new InvalidOperationException("Retry must update the same row at the top of both views.");
        var completed = retry with { Kind = ActivityKind.Download, Message = "Downloaded", SyncActionId = null, Time = retry.Time.AddSeconds(1) };
        _viewModel.SetPreview(preview with { Activity = [completed, preview.Activity[0], preview.Activity[2]] });
        if (_viewModel.Activity.Count != 3 || _viewModel.ActivityRows[0] != existing || _viewModel.RecentActivity[0] != existing ||
            existing.Title != "Downloaded" || existing.Actions.IssueId.HasValue || existing.Expanded)
            throw new InvalidOperationException("A successful retry must replace the warning and clear its action.");
        await ValidateBusyActivityAsync(tray, output, theme);
        _viewModel.SetPreview(preview);
        ShowOverview();
        await Task.Delay(400);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"home-{theme}.png"));
        AppWindow.Hide();
        tray.SetPreview(preview);
        tray.ShowAtTray(keepOpenForInspection: true);
        await Task.Delay(450);
        await UiSmokeCapture.SaveAsync((FrameworkElement)tray.Content, Path.Combine(output, $"mini-{theme}.png"));
        tray.AppWindow.Hide();
    }

    private async Task ValidateBusyActivityAsync(TrayWindow tray, string output, ElementTheme theme)
    {
        var sample = ClientPreview.TransferQueue(12480);
        var history = Enumerable.Range(0, 300).Select(i => sample.Activity[0] with
        {
            Time = DateTimeOffset.UtcNow.AddSeconds(-i), Path = $"Photos/Archive/image-{i}.jpg"
        }).ToArray();
        var queue = sample with { Settings = sample.Settings with { Theme = theme.ToString() }, Activity = history };
        _viewModel.SetPreview(queue);
        Refresh(activityOnly: true);
        SelectActivityFilter(ActivityFilter.Queued);
        var retained = _viewModel.ActivityRows;
        // WinUI estimates row heights on the first long jump. Establish a visible
        // baseline before the updates, then leave the scroll position alone.
        await RevealActivityRowAsync(retained[^1]);
        var times = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            var transfers = queue.Snapshot.Transfers.ToArray();
            transfers[0] = transfers[0] with { Bytes = transfers[0].Bytes + 1024 * i };
            var tick = System.Diagnostics.Stopwatch.StartNew();
            _viewModel.SetPreview(queue with { Snapshot = queue.Snapshot with { Transfers = transfers } });
            PresentActivityFilters();
            times.Add(tick.Elapsed.TotalMilliseconds);
            await Task.Delay(60);
        }
        if (_viewModel.SelectedActivityFilter != ActivityFilter.Queued || _viewModel.ActivityRows != retained ||
            retained.Count != 253 || !IsActivityRowVisible(retained[^1]))
            throw new InvalidOperationException("Progress must retain the queue filter, list and scroll position.");
        await File.AppendAllTextAsync(Path.Combine(output, "bulk-refresh.txt"),
            $"{theme}: 12,480 pending, 300 events. UI update work (ms) {string.Join(", ", times.Select(t => t.ToString("F1")))}. Scroll retained.{Environment.NewLine}");
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"busy-activity-{theme}.png"));
        SelectActivityFilter(ActivityFilter.All);
        var churn = new List<double>();
        for (int i = 1; i <= 8; i++)
        {
            var transfers = queue.Snapshot.Transfers.Skip(3).Skip(i * 6).Take(180).ToArray();
            var tick = System.Diagnostics.Stopwatch.StartNew();
            _viewModel.SetPreview(queue with
            {
                Snapshot = queue.Snapshot with { Transfers = [.. queue.Snapshot.Transfers.Take(3), .. transfers],
                    QueuedTransfers = 12480 - i * 6 },
                Activity = history.Skip(i * 6).ToArray()
            });
            PresentActivityFilters();
            churn.Add(tick.Elapsed.TotalMilliseconds);
            await Task.Delay(70);
        }
        if (_viewModel.QueuedTransfers.Count != 180 || _viewModel.Activity.Count != 252)
            throw new InvalidOperationException("Activity lost a live update during rapid queue turnover.");
        await File.AppendAllTextAsync(Path.Combine(output, "bulk-refresh.txt"),
            $"{theme}: Queue and history turnover update work (ms) {string.Join(", ", churn.Select(t => t.ToString("F1")))}.{Environment.NewLine}");
        tray.SetPreview(queue);
        tray.ShowAtTray(keepOpenForInspection: true);
        await Task.Delay(250);
        await UiSmokeCapture.SaveAsync((FrameworkElement)tray.Content, Path.Combine(output, $"busy-tray-{theme}.png"));
        tray.AppWindow.Hide();

        var paths = Enumerable.Range(0, 2211).Select(i => $"Documents/Research/Measurements/sample-{i:D4}.dat").ToArray();
        TransferSnapshot? transfer = null;
        using var batch = new Core.Sync.CloudBatch("sample", "CloudInlet", null, paths[0], ActivityKind.Delete,
            "Moving to cloud Trash", paths.Length, true, row => transfer = row, CancellationToken.None, paths: paths);
        for (int i = 0; i < 3; i++)
            batch.ReportItem(paths[i], "Copying", new(CloudDeletionStage.CopyingToTrash, 1024 * (i + 1), 8192));
        var grouped = queue with { Snapshot = queue.Snapshot with { Transfers = [transfer!], ActiveTransfers = 1,
            Pending = 1, QueuedTransfers = 0, UploadBytesPerSecond = 0, DownloadBytesPerSecond = 0 }, Activity = [] };
        _viewModel.SetPreview(grouped);
        Refresh(activityOnly: true);
        await Task.Delay(220);
        var row = _viewModel.RecentTransfers.Single();
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"bulk-activity-{theme}.png"));
        await BatchProgressView.ShowAsync(RootGrid, row, Path.Combine(output, $"bulk-files-{theme}.png"));
        tray.SetPreview(grouped);
        tray.ShowAtTray(keepOpenForInspection: true);
        await Task.Delay(220);
        await UiSmokeCapture.SaveAsync((FrameworkElement)tray.Content, Path.Combine(output, $"bulk-tray-{theme}.png"));
        await BatchProgressView.ShowAsync((FrameworkElement)tray.Content, row, Path.Combine(output, $"bulk-tray-files-{theme}.png"));
        tray.AppWindow.Hide();
    }

    internal async Task<ClientPreview> ShowActivityPreviewAsync(ElementTheme theme)
    {
        PresentActivitySample(theme);
        AppWindow.Title = AppTitleBar.Title = Environment.GetCommandLineArgs().Contains("--backup-preview")
            ? "CloudInlet · Folder backup preview" : "CloudInlet · Test preview";
        AppWindow.Show();
        Activate();
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        ShowActivity();
        return _viewModel.Preview!;
    }

    private void PresentActivitySample(ElementTheme theme)
    {
        var history = ClientPreview.SoftwareBuildHistory();
        var live = ClientPreview.Connected(transferring: true).Snapshot;
        var now = DateTimeOffset.UtcNow;
        var plan = new TransferJobPlan("preview-copy", new("b2", "fixture", "bucket", "", "Design", "Studio archive"),
            new("onedrive", "fixture", "drive", "fixture-folder", "Design review", "Team OneDrive"), TransferOperation.Copy,
            TransferConflictPolicy.Skip, [], now);
        var copy = new TransferJobSnapshot(plan, TransferJobState.Running, true, 8, 3, 0,
            8 * 1048576, 3 * 1048576, 5 * 1048576, 4, 524288, []);
        _cloudTransferJobsPreview = [copy, copy with { Plan = plan with { Id = "preview-interrupted", CreatedUtc = now.AddDays(-1) },
            State = TransferJobState.Attention, Error = "The destination disconnected during this transfer.", BytesPerSecond = 0 }];
        _viewModel.SetPreview(history with
        {
            Snapshot = live with
            {
                QueuedTransfers = live.QueuedTransfers + 2, Pending = live.Pending + 3, ActiveTransfers = live.ActiveTransfers + 1,
                Transfers = [..live.Transfers,
                    new("verify", "Projects", "Design/Print proof.pdf", ActivityKind.Download, TransferPhase.Verifying, 8192, 8192),
                    new("paused", "Projects", "Design/Colour study.png", ActivityKind.Upload, TransferPhase.Paused, 32768, 65536),
                    new("retry", "Projects", "Design/Review notes.docx", ActivityKind.Upload, TransferPhase.Retrying, 0, 16384)]
            },
            Activity = [..history.Activity,
                new(now.AddHours(-2), ActivityKind.Conflict, "Documents/Draft.docx", "Saved both versions of this document."),
                new(now.AddMinutes(-40), ActivityKind.Error, "Design/Proof.pdf", "Access was denied while opening this file."),
                new(now.AddHours(-3), ActivityKind.Restore, "Pictures/Print proof.png", "Restored an earlier version.")],
            Settings = history.Settings with { Theme = theme.ToString() }
        });
        ApplyTheme(theme.ToString());
        Refresh();
    }

    private async Task RunCloudJobProgressUiValidationAsync(string output, ElementTheme theme, string suffix)
    {
        var prior = _viewModel.Preview;
        var plan = new TransferJobPlan("progress-fixture", new("b2", "fixture", "bucket", "", "", "Backblaze B2"),
            new("onedrive", "fixture", "drive", "", "", "OneDrive"), TransferOperation.Copy, TransferConflictPolicy.Skip, [], DateTimeOffset.UtcNow);
        var measured = new TransferJobSnapshot(plan, TransferJobState.Running, true, 4, 1, 1, 2097152, 1048576, 1048576, 2, 0, []);
        try
        {
            _viewModel.SetPreview(ClientPreview.Connected() with { Settings = ClientPreview.Connected().Settings with { Theme = theme.ToString() } });
            RequestNavigationRoute("activity");
            foreach (var width in new[] { 800, 1300 })
            {
                AppWindow.Resize(new SizeInt32(width, 840));
                foreach (var fixture in new[]
                {
                    (Name: "known", Job: measured),
                    (Name: "discovering", Job: measured with { DiscoveryComplete = false, State = TransferJobState.Discovering }),
                    (Name: "zero-byte", Job: measured with { TotalBytes = 0, TransferredBytes = 0, RemainingBytes = 0 })
                })
                {
                    _cloudTransferJobsPreview = [fixture.Job];
                    Refresh();
                    SelectActivityFilter(fixture.Job.State == TransferJobState.Discovering ? ActivityFilter.Discovering : ActivityFilter.Copying);
                    await Task.Delay(180); RootGrid.UpdateLayout();
                    var item = _viewModel.ActivityRows.OfType<CloudJobItem>().Single();
                    var container = (FrameworkElement)ActivityList.ContainerFromItem(item);
                    var caption = FindDescendant<TextBlock>(container, text => text.Name == "CloudJobProgressDetail");
                    var bar = FindDescendant<ProgressBar>(container);
                    if (caption is not { ActualHeight: > 0, Visibility: Visibility.Visible } ||
                        caption.Text != ProgressPresentation.ForCloudJob(fixture.Job).Label ||
                        bar?.IsIndeterminate != !fixture.Job.DiscoveryComplete || caption.ActualWidth > ActivityList.ActualWidth)
                        throw new InvalidOperationException("Cloud job progress must show truthful percentage and sizes/counts, stay indeterminate during discovery, and fit the Activity panel.");
                    await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"cloud-job-progress-{fixture.Name}-{width}{suffix}.png"));
                }
            }
            _cloudTransferJobsPreview = null;
            var discovery = ClientPreview.Connected();
            _viewModel.SetPreview(discovery with
            {
                Settings = discovery.Settings with { Theme = theme.ToString() },
                Snapshot = discovery.Snapshot with
                {
                    State = CloudInlet.Core.ClientState.Syncing, Message = "Discovering cloud files", TransferTotalKnown = false,
                    TransferredBytes = 1048576, TransferTotalBytes = 2097152
                }
            });
            AppWindow.Resize(new SizeInt32(800, 840)); RequestNavigationRoute("overview"); Refresh();
            await Task.Delay(180); RootGrid.UpdateLayout();
            if (!TransferProgress.IsIndeterminate || TransferProgressDetail is not { ActualHeight: > 0, Visibility: Visibility.Visible } ||
                TransferProgressDetail.Text != "1 MiB transferred · 2 MiB discovered so far")
                throw new InvalidOperationException("Overview aggregate discovery must show measured bytes without a misleading completion percentage.");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"overview-discovery-progress-800{suffix}.png"));
            await File.AppendAllTextAsync(Path.Combine(output, "transfers-validation.txt"),
                $"PASS: {theme} cloud jobs visibly show percentage plus processed/total bytes or zero-byte file counts at 800 and 1300px; incomplete discovery and overview aggregate discovery show only measured bytes and discovered inventory.{Environment.NewLine}");
        }
        finally
        {
            _cloudTransferJobsPreview = null;
            _viewModel.SetPreview(prior);
            Refresh();
        }
    }

    private async Task ValidateActivityFiltersAsync(string output, ElementTheme theme, string suffix)
    {
        RequestNavigationRoute("activity");
        foreach (var size in new[] { new SizeInt32(1066, 713), new SizeInt32(760, 600) })
        {
            AppWindow.Resize(size);
            PresentActivitySample(theme);
            await Task.Delay(180);
            RootGrid.UpdateLayout();
            SelectActivityFilter(ActivityFilter.All);
            var expected = new[] { ActivityFilter.All, ActivityFilter.Uploading, ActivityFilter.Downloading, ActivityFilter.Verifying,
                ActivityFilter.Copying, ActivityFilter.Queued, ActivityFilter.Paused, ActivityFilter.Retrying, ActivityFilter.Interrupted,
                ActivityFilter.Errors, ActivityFilter.Conflicts, ActivityFilter.Uploaded, ActivityFilter.Restored };
            if (!expected.SequenceEqual(_viewModel.AvailableActivityFilters) || ActivityFilterBox.Items.Count != expected.Length ||
                ActivitySearch is not { Visibility: Visibility.Visible, ActualWidth: > 120 })
                throw new InvalidOperationException("The state dropdown and labelled search field must both be visible.");
            foreach (var filter in expected)
            {
                ActivityFilterBox.SelectedIndex = Array.IndexOf(expected, filter);
                if (_viewModel.SelectedActivityFilter != filter || !_viewModel.ActivityRows.Any() ||
                    (filter != ActivityFilter.All && _viewModel.ActivityRows.Any(row => ActivityFilters.For(row) != filter)))
                    throw new InvalidOperationException($"Expected {filter} at {size.Width}px. Selection={_viewModel.SelectedActivityFilter}, query='{_viewModel.ActivityQuery}', visible={_viewModel.ActivityRows.Count}, picker={ActivityFilterBox.SelectedIndex}.");
            }
            SelectActivityFilter(ActivityFilter.All);
            await Task.Delay(380); RootGrid.UpdateLayout();
            var scroller = FindDescendant<ScrollViewer>(ActivityList) ?? throw new InvalidOperationException("The activity feed needs a scroll viewport.");
            var last = _viewModel.ActivityRows[^1];
            if (scroller.ScrollableHeight <= 0 || last is not ActivityItem) throw new InvalidOperationException("Mixed activity must form one scrollable feed.");
            // Virtualized transfer cards and history rows have different heights.
            // Layout can revise the estimated bottom as it realizes the last rows.
            for (var pass = 0; pass < 6; pass++)
            {
                var bottom = scroller.ScrollableHeight;
                scroller.ChangeView(null, bottom, null, true);
                await Task.Delay(160); RootGrid.UpdateLayout();
                await File.AppendAllTextAsync(Path.Combine(output, "responsive-layout.txt"),
                    $"Activity {size.Width}px, target {bottom}, measured {scroller.VerticalOffset}/{scroller.ScrollableHeight}.{Environment.NewLine}");
                if (Math.Abs(scroller.VerticalOffset - scroller.ScrollableHeight) < 1 && IsActivityRowVisible(last)) break;
            }
            AssertVisibleActivityRow(last);
            scroller.ChangeView(null, 0, null, true);
            await Task.Delay(380); RootGrid.UpdateLayout();
            var firstContainer = (FrameworkElement)ActivityList.ContainerFromItem(_viewModel.ActivityRows[0]);
            var secondContainer = (FrameworkElement)ActivityList.ContainerFromItem(_viewModel.ActivityRows[1]);
            var firstCard = FindDescendant<Border>(firstContainer, b => Equals(b.Tag, "ActivityCard"))!;
            var secondCard = FindDescendant<Border>(secondContainer, b => Equals(b.Tag, "ActivityCard"))!;
            var firstBounds = firstCard.TransformToVisual(ActivityList).TransformBounds(new(0, 0, firstCard.ActualWidth, firstCard.ActualHeight));
            var nextTop = secondCard.TransformToVisual(ActivityList).TransformPoint(new()).Y;
            if (Math.Abs(firstBounds.Bottom - nextTop) > 1 || firstCard.BorderThickness.Bottom != 1)
                throw new InvalidOperationException("Activity rows must touch with only a one-pixel divider.");
            await Capture("all");
            var filterBounds = ActivityFilterBox.TransformToVisual(ActivityPage).TransformBounds(new(0, 0, ActivityFilterBox.ActualWidth, ActivityFilterBox.ActualHeight));
            if (filterBounds.Right > ActivityPage.ActualWidth || filterBounds.Height < 28 || filterBounds.X < 0)
                throw new InvalidOperationException("The activity dropdown must fit within the toolbar.");
            var sample = _viewModel.ActiveTransfers.First(row => row.Transfer.Phase == TransferPhase.Downloading);
            await RevealActivityRowAsync(sample);
            var reference = Track(sample);
            AssertActivityActions(sample, openFolder: true, cloud: true);
            AssertCardHoverTarget(sample);
            await Capture("download");
            foreach (var tab in new[] { ActivityFilter.Uploading, ActivityFilter.Verifying, ActivityFilter.Paused, ActivityFilter.Copying })
            {
                SelectActivityFilter(tab);
                var row = _viewModel.ActivityRows.First();
                await RevealActivityRowAsync(row);
                var bounds = Track(row);
                if (bounds.Width < 180 || Math.Abs(reference.X - bounds.X) > 1 || Math.Abs(reference.Right - bounds.Right) > 1)
                    throw new InvalidOperationException($"{tab} progress at {bounds} must align with the download track at {reference}.");
                AssertCardHoverTarget(row);
            }
            SelectActivityFilter(ActivityFilter.Uploaded);
            await Task.Delay(380); RootGrid.UpdateLayout();
            await Capture("uploaded");
            foreach (var row in _viewModel.Activity.Where(row => row.Event.Kind == ActivityKind.Upload))
            {
                await RevealActivityRowAsync(row);
                AssertActivityActions(row, true, true);
            }
            await ValidateActivityActionAvailabilityTransitionAsync(_viewModel.Activity.First(row => row.Event.Kind == ActivityKind.Upload));
            SelectActivityFilter(ActivityFilter.Errors);
            await Task.Delay(380); RootGrid.UpdateLayout();
            await Capture("errors");

            ActivitySearch.Text = "netstandard.dll";
            await Task.Delay(80);
            if (_viewModel.ActivityRows.Count != 1 || _viewModel.SelectedActivityFilter != ActivityFilter.All ||
                _viewModel.ActivityRows[0] is not ActivityItem { FileName: "netstandard.dll" })
                throw new InvalidOperationException("Search must locate files throughout the feed.");
            ActivitySearch.Text = "no-such-fixture";
            await Task.Delay(80);
            if (ActivityEmpty.Visibility != Visibility.Visible || _viewModel.ActivityRows.Count != 0)
                throw new InvalidOperationException("An empty search must show its empty state.");
            ClearActivitySearch();
            _cloudTransferJobsPreview = null;
            var scanning = ClientPreview.Connected();
            _viewModel.SetPreview(scanning with { Snapshot = new(ClientState.Syncing, "Checking local files: 61,232 files, 12,089 folders checked") });
            RequestNavigationRoute("overview"); Refresh();
            await Task.Delay(120); RootGrid.UpdateLayout();
            if (TransferProgressPanel.Visibility == Visibility.Visible || OverviewStatusDetail.Text != _viewModel.Preview!.Snapshot.Message)
                throw new InvalidOperationException("A local metadata check must show the phase without a transfer meter.");
            await UiSmokeCapture.CheckStatusMotionAsync(OverviewStatusIcon, true, output, "Home checking " + theme);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"home-file-check-{size.Width}{suffix}.png"));
            _viewModel.SetPreview(scanning); Refresh();
            await UiSmokeCapture.CheckStatusMotionAsync(OverviewStatusIcon, false, output, "Home up to date " + theme);
            RequestNavigationRoute("activity");

            Task Capture(string name) => UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"activity-{name}-{size.Width}{suffix}.png"));
        }

        global::Windows.Foundation.Rect Track(object row)
        {
            var container = (FrameworkElement)ActivityList.ContainerFromItem(row);
            var bar = FindDescendant<ProgressBar>(container) ?? throw new InvalidOperationException("Missing activity progress bar.");
            return bar.TransformToVisual(ActivityList).TransformBounds(new(0, 0, bar.ActualWidth, bar.ActualHeight));
        }

        void AssertCardHoverTarget(object row)
        {
            var container = (FrameworkElement)ActivityList.ContainerFromItem(row);
            var card = FindDescendant<Border>(container, b => Equals(b.Tag, "ActivityCard"))!;
            var icon = FluentIconMotion.ActivityCardIcon(card);
            if (icon is null || FluentIcons.KindOf(icon) is null ||
                !ReferenceEquals(icon, FluentIconMotion.ActivityCardIcon(FindDescendant<TextBlock>(card))) ||
                !ReferenceEquals(icon, FluentIconMotion.ActivityCardIcon(FindDescendant<Button>(card))) ||
                !ReferenceEquals(icon, FluentIconMotion.ActivityCardIcon(FindDescendant<ProgressBar>(card))))
                throw new InvalidOperationException("Hovering the card, filename, progress or commands must animate the same activity icon.");
        }
    }
}
