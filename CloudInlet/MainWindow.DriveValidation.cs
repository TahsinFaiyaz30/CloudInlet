using CloudInlet.Core;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task RunDriveUiValidationAsync(string output)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke"))
            throw new InvalidOperationException("Drive layout verification requires an isolated smoke process.");
        var theme = Environment.GetCommandLineArgs().Contains("--ui-smoke-theme=Light") ? "Light" : "Dark";
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        var preview = ClientPreview.Connected();
        _viewModel.SetPreview(preview with { Settings = preview.Settings with { Theme = theme } });
        LoadSettings(reloadAccount: true, reloadPreferences: true);
        ApplyTheme(theme);
        Refresh();
        RequestNavigationRoute("activity");
        await Task.Delay(420);
        RequestNavigationRoute("files");
        await CheckPillMotionAsync(SidebarPill, horizontal: false);
        if (PageTitle.Text != "Storage" || Navigation.SelectedItem is not NavigationViewItem { Content: "Storage" } ||
            !FileSections.Children.OfType<RadioButton>().SequenceEqual([BackedUpFilesTab, VirtualDrivesTab]))
            throw new InvalidOperationException("Storage should contain only Backed-up files and Virtual drives.");
        if (FindDestinations("Files").FirstOrDefault()?.Route != "files" ||
            FindDestinations("Storage").FirstOrDefault()?.Route != "files" ||
            FindDestinations("Virtual drives").FirstOrDefault()?.Route != "files/drives")
            throw new InvalidOperationException("Search must find both Storage views, including the former Files name.");
        foreach (var width in new[] { 1066, 760 })
        {
            AppWindow.Resize(new SizeInt32(width, 680));
            BackedUpFilesTab.IsChecked = true;
            FilePathBox.Text = "";
            await Task.Delay(300);
            CheckTabIndicator(BackedUpFilesTab);
            if (FileActions.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed ||
                BackedUpFilesSection.Visibility != Microsoft.UI.Xaml.Visibility.Visible ||
                DrivesSection.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed)
                throw new InvalidOperationException("Only backed-up files should be visible before choosing a file.");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"files-{width}-{theme}.png"));
            FilePathBox.Text = @"Documents\Report.docx";
            await Task.Delay(450);
            if (FileActions.Visibility != Microsoft.UI.Xaml.Visibility.Visible ||
                MountDriveButton.Visibility == Microsoft.UI.Xaml.Visibility.Visible)
                throw new InvalidOperationException("File tools and drive actions must be shown in their own contexts.");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"file-actions-{width}-{theme}.png"));
            VirtualDrivesTab.IsChecked = true;
            RenderMountedDrives([]);
            await CheckPillMotionAsync(FileSelectionPill, horizontal: true);
            CheckTabIndicator(VirtualDrivesTab);
            if (DrivesEmpty.Visibility != Microsoft.UI.Xaml.Visibility.Visible ||
                BackedUpFilesSection.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed ||
                MountDriveButton.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
                throw new InvalidOperationException("The empty drive view must show the mount action and hide file tools.");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"empty-drives-{width}-{theme}.png"));
            RenderMountedDrives([
                new('M', new("example", "work", "bucket", "", "Projects/Archive/", "Cloud storage · Team documents"), "Work", Writable: true),
                new('X', new("example", "home", "library", "", "", "Cloud storage · Photographs"), "Personal")
            ]);
            FilesPage.ChangeView(null, 0, null, true);
            await Task.Delay(650);
            RootGrid.UpdateLayout();
            var switchBounds = FileSections.TransformToVisual(RootGrid).TransformBounds(new(0, 0, FileSections.ActualWidth, FileSections.ActualHeight));
            var mountBounds = MountDriveButton.TransformToVisual(RootGrid).TransformBounds(new(0, 0, MountDriveButton.ActualWidth, MountDriveButton.ActualHeight));
            if (PageTitleRow.ActualWidth >= 560 && _uiSettings.TextScaleFactor <= 1.01 &&
                (Math.Abs(switchBounds.Y + switchBounds.Height / 2 - mountBounds.Y - mountBounds.Height / 2) > 2 ||
                    switchBounds.Right > mountBounds.Left))
                throw new InvalidOperationException("Storage, the view switch and the mount action should fit in one header.");
            var buttons = MountedDrivesPanel.Children.OfType<CommunityToolkit.WinUI.Controls.SettingsCard>()
                .SelectMany(card => ((StackPanel)card.Content).Children.OfType<Button>()).ToArray();
            if (buttons.Length != 4) throw new InvalidOperationException("Each drive needs Open and Eject.");
            foreach (var button in buttons.Append(MountDriveButton))
            {
                var point = button.TransformToVisual(RootGrid).TransformPoint(new());
                if (!button.IsLoaded || button.ActualWidth < 32 || point.X < 0 || point.Y < 0 ||
                    point.X + button.ActualWidth > RootGrid.ActualWidth + 1 || point.Y + button.ActualHeight > RootGrid.ActualHeight + 1)
                    throw new InvalidOperationException($"A drive action is out of view at {width}px.");
            }
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"drives-{width}-{theme}.png"));
            RenderMountedDrives([
                new('M', new("example", "work", "bucket", "", "Projects/Archive/", "Cloud storage · Team documents"), "Work",
                    Issue: "Letter in use. Remove this drive and choose another letter."),
                new('X', new("example", "home", "library", "", "", "Cloud storage · Photographs"), "Personal", Connecting: true)
            ]);
            await Task.Delay(350);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"drive-retry-{width}-{theme}.png"));
            BackedUpFilesTab.IsChecked = true;
            await CheckPillMotionAsync(FileSelectionPill, horizontal: true);
            CheckTabIndicator(BackedUpFilesTab);
            if (FilePathBox.Text != @"Documents\Report.docx")
                throw new InvalidOperationException("Switching to other views must keep the selected file.");
        }

        var empty = ClientPreview.ForState(ClientState.NotConnected);
        _viewModel.SetPreview(empty with { Settings = empty.Settings with { Theme = theme } });
        LoadSettings(reloadAccount: true, reloadPreferences: true);
        Refresh();
        RequestNavigationRoute("settings/account");
        await Task.Delay(450);
        BucketNameBox.Text = "team-photos";
        foreach (var width in new[] { 1066, 760 })
        {
            AppWindow.Resize(new SizeInt32(width, 720));
            UseBackupFolder.IsChecked = false;
            await Task.Delay(450);
            RootGrid.UpdateLayout();
            if (!BucketNameBox.IsLoaded || BucketNameBox.Visibility != Microsoft.UI.Xaml.Visibility.Visible ||
                BucketNameBox.ActualWidth < 120 || BucketNameBox.Text != "team-photos" ||
                BackupLocationSection.Visibility != Microsoft.UI.Xaml.Visibility.Collapsed ||
                AccountSectionsGrid.ColumnDefinitions.Count != 1)
                throw new InvalidOperationException("Turning off sync must keep the bucket and hide only local storage settings.");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"drive-account-{width}-{theme}.png"));
            UseBackupFolder.IsChecked = true;
            if (BucketNameBox.Text != "team-photos" || BackupLocationSection.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
                throw new InvalidOperationException("Turning sync back on must restore local storage settings and retain the bucket.");
        }

        async Task CheckPillMotionAsync(Border pill, bool horizontal)
        {
            var transform = (CompositeTransform)pill.RenderTransform;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var peak = 1d;
            while (clock.ElapsedMilliseconds < 440)
            {
                peak = Math.Max(peak, horizontal ? transform.ScaleX : transform.ScaleY);
                if ((horizontal ? transform.ScaleY : transform.ScaleX) != 1)
                    throw new InvalidOperationException("Selection motion must preserve the indicator's thickness.");
                await Task.Delay(16);
            }
            await File.AppendAllTextAsync(Path.Combine(output, "selection-motion.txt"),
                $"{theme} {pill.Name} peak={peak:F2}, animations={_uiSettings.AnimationsEnabled}{Environment.NewLine}");
            if ((peak > 1.1) != _uiSettings.AnimationsEnabled || transform.ScaleX != 1 || transform.ScaleY != 1 ||
                transform.TranslateX != 0 || transform.TranslateY != 0)
                throw new InvalidOperationException($"{pill.Name} must stretch only with motion enabled and settle at its natural size.");
        }

        void CheckTabIndicator(RadioButton selected)
        {
            var pill = FileSelectionPill.TransformToVisual(selected).TransformPoint(new(FileSelectionPill.ActualWidth / 2, FileSelectionPill.ActualHeight));
            if (selected.IsChecked != true || FileSelectionPill.ActualWidth <= 0 ||
                Math.Abs(pill.X - selected.ActualWidth / 2) > 1 || Math.Abs(pill.Y - selected.ActualHeight) > 1)
                throw new InvalidOperationException("The Storage indicator must sit under the center of the selected tab.");
        }
    }
}
