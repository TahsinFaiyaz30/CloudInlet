using CloudInlet.Core;
using CloudInlet.Core.Transfers;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using CloudInlet.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Graphics;

namespace CloudInlet;

public sealed partial class MainWindow
{
    public async Task RunResponsiveUiValidationAsync(string output)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke"))
            throw new InvalidOperationException("Responsive validation requires an isolated smoke process.");
        var theme = Environment.GetCommandLineArgs().Contains("--ui-smoke-theme=Light") ? ElementTheme.Light : ElementTheme.Dark;
        var suffix = theme == ElementTheme.Light ? "-light" : "";
        var log = Path.Combine(output, "responsive-layout.txt");
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        try { await ValidateActivityFiltersAsync(output, theme, suffix); }
        catch (Exception error)
        {
            await File.AppendAllTextAsync(log, $"Activity filters: {error}{Environment.NewLine}");
            throw;
        }
        // Retemplating can clear native selection; it is not a request to
        // navigate Home or discard a nested settings route.
        foreach (var route in new[] { "activity", "settings/about" })
        {
            RequestNavigationRoute(route);
            Navigation.SelectedItem = null;
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (Navigation.SelectedItem is null && wait.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(50);
            await File.AppendAllTextAsync(log, $"Native selection reset: requested={route}, actual={CurrentRoute}, selected={Navigation.SelectedItem is not null}.{Environment.NewLine}");
            AssertNavigationPresentation(route);
        }
        await ValidateActionWrappingAsync();
        foreach (var width in new[] { 1066, 1100, 760, 980, 800, 760 })
        {
            var height = width == 1066 ? 713 : 600;
            AppWindow.Resize(new SizeInt32(width, height));
            Present(ClientPreview.Connected());
            await Page("overview", "home");
            AssertActionLayoutWhenFits(DashboardActions);
            await Page("backup", "backup");
            AssertGridLayout(BackupRows, "Windows folders");
            await Page("settings", "settings");
            AssertGridLayout(SettingsCategories, "Settings categories");
            await Page("settings/appearance", "appearance");
            if (_uiSettings.TextScaleFactor <= 1.01 && ThemeChoiceGrid.ActualWidth >= 600)
                Require(ThemeChoiceGrid.ColumnDefinitions.Count == 3, "Three theme previews must share a row when standard-size previews have enough logical width.");
            AssertGridLayout(ThemeChoiceGrid, "Theme choices");
            await Page("settings/network", "network");
            AssertGridLayout(NetworkBandwidthGrid, "Bandwidth fields");
            await Page("files", "files");
            BackedUpFilesTab.IsChecked = true;
            FilePathBox.Text = @"Documents\Report.docx";
            await Task.Delay(180); RootGrid.UpdateLayout();
            AssertActionLayoutWhenFits(FileActions);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"responsive-files-expanded-{width}{suffix}.png"));
            FilePathBox.Text = "";
            Present(ClientPreview.TransferQueue());
            SelectActivityFilter(ActivityFilter.Uploading);
            await Page("activity", "transfers");
            if (NaturalTextWidth(PageTitle) + CloudTransferAction.DesiredSize.Width + PageTitleRow.ColumnSpacing <= PageTitleRow.ActualWidth)
                Require(Grid.GetRow(CloudTransferAction) == 0, "Activity title and transfer action must share a row when they fit.");
            AssertVisibleActivityRow(_viewModel.ActiveTransfers[0]);
            var activeTransfer = _viewModel.ActiveTransfers[0];
            var transferStatus = FindDescendant<TextBlock>((DependencyObject)ActivityList.ContainerFromItem(activeTransfer),
                item => item.Name == "ActivityFileStatus") ?? throw new InvalidOperationException("The live transfer must render a compact status line.");
            Require(transferStatus.Text == activeTransfer.StatusLine && transferStatus.Text.Contains(activeTransfer.SpeedText, StringComparison.Ordinal) &&
                transferStatus.Text.Contains(activeTransfer.ProgressLabel, StringComparison.Ordinal),
                "The live transfer status must include its measured rate, percentage and sizes.");
            Require(ActivityPending.Text == _viewModel.ActivityStatusSummary && ActivityPending.Text.Contains("/s", StringComparison.Ordinal),
                "The Activity summary must include measured aggregate rates.");
            AssertSingleLineWhenFits(transferStatus, "Transfer status, speed and completion");
            AssertSingleLineWhenFits(ActivityPending, "Activity summary and aggregate speed");
            Present(ClientPreview.ActivityActions());
            SelectActivityFilter(ActivityFilter.Uploaded);
            await Page("activity", "row-actions");
            foreach (var index in new[] { 0, 2 })
            {
                var row = _viewModel.Activity[index];
                await RevealActivityRowAsync(row);
                AssertActivityActions(row, openFolder: true, cloud: index == 0);
            }
            if (width == 1100) await ValidateActivityActionAvailabilityTransitionAsync(_viewModel.Activity[0]);
            Present(ClientPreview.SoftwareBuildHistory());
            await Page("activity", "build-files");
            foreach (var row in _viewModel.Activity)
            {
                await RevealActivityRowAsync(row);
                AssertActivityActions(row, openFolder: true, cloud: true);
            }

            var dialog = new CloudTransferDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this),
                new("onedrive", "fixture", "drive", "source", "Documents", "OneDrive · Personal"),
                new("b2", "fixture", "bucket", "", "Cloud archive/Documents", "Backblaze B2 · Personal archive"))
            { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
            var showing = dialog.ShowAsync();
            try
            {
                await dialog.ShowReviewPresentationAsync();
                await Task.Delay(180); dialog.UpdateLayout();
                Require(dialog.ActualWidth <= RootGrid.ActualWidth + 1, "Transfer review fits the window.");
                await UiSmokeCapture.SaveAsync(dialog, Path.Combine(output, $"responsive-transfer-review-{width}{suffix}.png"));
            }
            finally { dialog.Hide(); await showing; }
            await File.AppendAllTextAsync(log, $"PASS {theme} {width}x{height} physical; logical={RootGrid.ActualWidth:0.##}x{RootGrid.ActualHeight:0.##}, text-scale={_uiSettings.TextScaleFactor:0.##}: actions, tile geometry, theme choices, numeric pairs, activity actions and transfer review.{Environment.NewLine}");

            async Task Page(string route, string name)
            {
                RequestNavigationRoute(route);
                await Task.Delay(220);
                UpdateResponsiveLayout(); RootGrid.UpdateLayout();
                foreach (var scroll in new[] { OverviewPage, BackupPage, SettingsPage, FilesPage }) scroll.ChangeView(null, 0, null, true);
                await Task.Delay(100);
                if (Navigation.DisplayMode != NavigationViewDisplayMode.Minimal && Navigation.SelectedItem is NavigationViewItem item)
                {
                    var center = item.TransformToVisual(Navigation).TransformPoint(new Point(0, item.ActualHeight / 2));
                    Require(SidebarPill.Visibility == Visibility.Visible &&
                        Math.Abs(SidebarPill.Margin.Top + SidebarPill.Height / 2 - center.Y) <= 1,
                        $"Sidebar indicator must follow {route}.");
                }
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"responsive-{name}-{width}{suffix}.png"));
            }
            void Require(bool condition, string message)
            {
                if (condition) return;
                File.AppendAllText(log, $"FAIL {theme} {width}: {message}{Environment.NewLine}");
                throw new InvalidOperationException(message);
            }
            void AssertGridLayout(Grid grid, string name)
            {
                var children = grid.Children.OfType<FrameworkElement>().Where(child => child.Visibility == Visibility.Visible).ToArray();
                var bounds = children.Select(child => child.TransformToVisual(grid).TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight))).ToArray();
                for (var index = 0; index < bounds.Length; index++)
                {
                    var bound = bounds[index];
                    Require(bound.Width > 0 && bound.Height > 0 && bound.X >= -1 && bound.Right <= grid.ActualWidth + 1,
                        name + " must remain within its grid.");
                    for (var other = 0; other < index; other++)
                        Require(bound.Right <= bounds[other].X + 1 || bounds[other].Right <= bound.X + 1 ||
                            bound.Bottom <= bounds[other].Y + 1 || bounds[other].Bottom <= bound.Y + 1, name + " must not overlap.");
                    if (FindDescendant<Grid>(children[index], item => item.Name == "PART_RootGrid") is { } painted)
                    {
                        var paintedBounds = painted.TransformToVisual(children[index]).TransformBounds(new Rect(0, 0, painted.ActualWidth, painted.ActualHeight));
                        Require(paintedBounds.X >= -1 && paintedBounds.Right <= children[index].ActualWidth + 1 &&
                            paintedBounds.Y >= -1 && paintedBounds.Bottom <= children[index].ActualHeight + 1,
                            name + " painted surface must remain within its card.");
                    }
                }
            }
        }
        await RunCloudJobProgressUiValidationAsync(output, theme, suffix);
        await RunUpdateUiValidationAsync(output, suffix);

        void Present(ClientPreview preview)
        {
            _viewModel.SetPreview(preview with { Settings = preview.Settings with { Theme = theme.ToString() } });
            LoadSettings(reloadAccount: true, reloadPreferences: true);
            ApplyTheme(theme.ToString());
            Refresh();
        }
    }

    private static void AssertActionLayoutWhenFits(ActionWrapPanel panel)
    {
        var visible = panel.Children.Where(child => child.Visibility == Visibility.Visible).ToArray();
        var needed = visible.Sum(child => child.DesiredSize.Width) + Math.Max(0, visible.Length - 1) * panel.Spacing;
        AssertActionLayout(panel, requireOneRow: needed <= panel.ActualWidth + 0.5);
    }

    private static double NaturalTextWidth(TextBlock text)
    {
        var measure = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize,
            FontWeight = text.FontWeight, FontStyle = text.FontStyle, CharacterSpacing = text.CharacterSpacing,
            IsTextScaleFactorEnabled = text.IsTextScaleFactorEnabled, TextWrapping = TextWrapping.NoWrap };
        measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return measure.DesiredSize.Width;
    }

    private static void AssertSingleLineWhenFits(TextBlock text, string name)
    {
        var natural = new TextBlock
        {
            Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight,
            FontStyle = text.FontStyle, FontStretch = text.FontStretch, CharacterSpacing = text.CharacterSpacing,
            IsTextScaleFactorEnabled = text.IsTextScaleFactorEnabled, LineHeight = text.LineHeight,
            LineStackingStrategy = text.LineStackingStrategy, TextWrapping = TextWrapping.NoWrap
        };
        natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (text.Visibility != Visibility.Visible || text.ActualHeight <= 0)
            throw new InvalidOperationException(name + " must remain visible.");
        if (natural.DesiredSize.Width <= text.ActualWidth + 0.5 &&
            (text.IsTextTrimmed || text.ActualHeight > natural.DesiredSize.Height + 1))
            throw new InvalidOperationException(name + " must share one line when its complete text fits.");
    }

    private async Task RevealActivityRowAsync(object row)
    {
        if (_viewModel.SelectedActivityFilter != ActivityFilters.For(row)) SelectActivityFilter(ActivityFilters.For(row));
        if (!_viewModel.ActivityRows.Contains(row)) throw new InvalidOperationException("The requested activity is missing from its filter.");
        await Task.Delay(80);
        ActivityList.UpdateLayout();
        ActivityList.ScrollIntoView(row);
        await Task.Delay(80);
        RootGrid.UpdateLayout();
        // A large jump initially uses estimated row heights. Wait for WinUI to
        // realize the requested item and scroll again using its measured bounds.
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!IsActivityRowVisible(row) && timeout.Elapsed < TimeSpan.FromSeconds(3))
        {
            ActivityList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
            await Task.Delay(100);
            RootGrid.UpdateLayout();
        }
        if (!IsActivityRowVisible(row) && _activityActionValidationPath is { } log)
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(Path.GetDirectoryName(log)!, "activity-scroll-failure.png"));
        AssertVisibleActivityRow(row);
    }

    private async Task ValidateActivityActionAvailabilityTransitionAsync(ActivityItem row)
    {
        await RevealActivityRowAsync(row);
        var original = row.Actions.Target ?? throw new InvalidOperationException("Expected a located file.");
        try
        {
            row.Actions.SetTarget(null);
            await Task.Delay(60);
            RootGrid.UpdateLayout();
            AssertActivityActions(row, false, false);
            row.Actions.SetTarget(original with { CanViewCloud = false }, presentation: true);
            await Task.Delay(60);
            RootGrid.UpdateLayout();
            AssertActivityActions(row, true, false);
            row.Actions.SetTarget(original);
            await Task.Delay(60);
            RootGrid.UpdateLayout();
            AssertActivityActions(row, false, true);
        }
        finally { row.Actions.SetTarget(null); row.Actions.SetTarget(original, presentation: true); }
        await Task.Delay(60);
        RootGrid.UpdateLayout();
        AssertActivityActions(row, true, true);
    }

    private static void AssertActionLayout(ActionWrapPanel panel, bool requireOneRow)
    {
        var children = panel.Children.OfType<FrameworkElement>().Where(child => child.Visibility == Visibility.Visible).ToArray();
        var bounds = children.Select(child => child.TransformToVisual(panel).TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight))).ToArray();
        foreach (var bound in bounds)
            if (bound.Width <= 0 || bound.Height <= 0 || bound.X < -1 || bound.Y < -1 ||
                bound.Right > panel.ActualWidth + 1 || bound.Bottom > panel.ActualHeight + 1)
                throw new InvalidOperationException("Action buttons must stay within their measured rows.");
        if (requireOneRow && bounds.Length > 1 && bounds.Max(bound => bound.Y + bound.Height / 2) - bounds.Min(bound => bound.Y + bound.Height / 2) > 3)
            throw new InvalidOperationException("Actions that fit must remain in one row.");
        for (var index = 0; index < bounds.Length; index++)
            for (var other = 0; other < index; other++)
                if (bounds[index].X < bounds[other].Right - 1 && bounds[other].X < bounds[index].Right - 1 &&
                    bounds[index].Y < bounds[other].Bottom - 1 && bounds[other].Y < bounds[index].Bottom - 1)
                    throw new InvalidOperationException("Wrapped action buttons must not overlap.");
    }

    private async Task ValidateActionWrappingAsync()
    {
        // Exercise true wrapping and larger labels without changing the user's
        // Windows text scale or interacting with any account state.
        foreach (var fontSize in new[] { 14d, 28d })
        {
            var panel = new ActionWrapPanel { Spacing = 8 };
            foreach (var label in new[] { "Open folder", "Sync now", "Resume syncing" })
                panel.Children.Add(new Button { Content = label, FontSize = fontSize });
            panel.Children.Add(new Button { Content = "Hidden action", Visibility = Visibility.Collapsed });
            var host = new Border { Child = panel, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            Grid.SetRowSpan(host, 2);
            RootGrid.Children.Add(host);
            try
            {
                foreach (var width in new[] { 200d, 400d, 700d })
                {
                    host.Width = width;
                    await Task.Delay(60);
                    RootGrid.UpdateLayout();
                    AssertActionLayoutWhenFits(panel);
                }
            }
            finally { RootGrid.Children.Remove(host); }
        }
    }
}
