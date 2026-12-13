using CloudInlet.Core;
using CloudInlet.Core.Transfers;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task RunBackupUiValidationAsync(string output)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke"))
            throw new InvalidOperationException("Backup layout verification requires an isolated smoke process.");
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        var theme = Environment.GetCommandLineArgs().Contains("--ui-smoke-theme=Light") ? "Light" : "Dark";
        var preview = ClientPreview.Connected();
        void ShowSample(ClientPreview sample)
        {
            _viewModel.SetPreview(sample with { Settings = sample.Settings with { Theme = theme } });
            LoadSettings(reloadAccount: true, reloadPreferences: true);
            ApplyTheme(theme);
            Refresh();
        }
        ShowSample(preview);
        RequestNavigationRoute("backup");
        var job = new TransferJobPlan("sample", new("local", "", "", "", @"C:\Users\Example\Documents\Receipts", "Receipts"),
            new("sample", "work", "bucket", "", "Archive/", "Work files"), TransferOperation.Copy,
            TransferConflictPolicy.Replace, [], DateTimeOffset.UtcNow) { IsFolderBackup = true };
        var idle = new TransferJobSnapshot(job, TransferJobState.Completed, true, 8, 8, 0, 1024, 1024, 0, 0, 0, []);
        foreach (var width in new[] { 1080, 760, 1360 })
        {
            AppWindow.Resize(new SizeInt32(width, width == 760 ? 600 : width == 1080 ? 720 : 840));
            async Task Capture(string name)
            {
                await Task.Delay(440);
                RootGrid.UpdateLayout();
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"backup-{name}-{width}-{theme}.png"));
            }
            BackupFoldersTab.IsChecked = true;
            await Capture("folders");
            if (BackupSummary.Visibility != Visibility.Visible || !BackupSummaryTitle.Text.Contains("3 folders") ||
                BackupRows.Children.Count != 5 || MoreBackupRows.Children.Count == 0 || CustomBackupRows.Children.Count != 1 ||
                !_backupSwitches["Desktop"].IsOn || _backupLocations["Desktop"].ActualWidth < 60)
                throw new InvalidOperationException("Enabled folders, their paths and the account summary must stay visible.");
            var tabs = BackupSections.TransformToVisual(RootGrid).TransformBounds(new(0, 0, BackupSections.ActualWidth, BackupSections.ActualHeight));
            var add = AddBackupAction.TransformToVisual(RootGrid).TransformBounds(new(0, 0, AddBackupAction.ActualWidth, AddBackupAction.ActualHeight));
            if (tabs.Right > add.Left && tabs.Top < add.Bottom && tabs.Bottom > add.Top)
                throw new InvalidOperationException($"The view selector overlaps Add folder at {width}px.");
            if (width == 1360) continue;
            if (width == 760)
            {
                _bindingAccounts = true;
                try
                {
                    BackupAccountPicker.ItemsSource = new BackupChoice[]
                    {
                        new(_controller, "Personal backup account with a long display name"), new(_controller, "Office")
                    };
                    BackupAccountPicker.SelectedIndex = 0;
                    BackupAccountPicker.Visibility = Visibility.Visible;
                }
                finally { _bindingAccounts = false; }
                ShowSample(preview with { WindowsFolderPaths = new Dictionary<string, string>
                {
                    ["Desktop"] = @"C:\Users\Example\Another provider\Team folders\A much longer folder name\Desktop"
                } });
                await Capture("warning");
                if (_backupSwitches["Desktop"].IsEnabled || _backupSwitches["Desktop"].IsOn ||
                    _backupStateIcons["Desktop"].Visibility != Visibility.Visible ||
                    BackupAccountPicker.SelectedIndex != 0 || _backupLocations["Desktop"].ActualWidth < 60 || BackupSummaryTarget.ActualWidth < 60)
                    throw new InvalidOperationException("A moved Windows folder needs a visible warning and a protected switch.");
                BackupAccountPicker.Visibility = Visibility.Collapsed;
                BackupAccountPicker.ItemsSource = null;
                ShowSample(preview);
            }

            MoreWindowsFolders.IsChecked = true;
            await Capture("expanded");
            if (MoreBackupRows.Visibility != Visibility.Visible) throw new InvalidOperationException("Show all must reveal more folders.");
            MoreWindowsFolders.IsChecked = false;
            AddFolderFlyout.ShowAt(AddBackupAction);
            await Task.Delay(320);
            if (!AddPersonalChoice.IsEnabled || AddPersonalChoice.ActualWidth < 200)
                throw new InvalidOperationException("The Add folder menu is unavailable.");
            // RenderTargetBitmap cannot capture the popup's acrylic backdrop.
            // Use the theme's solid fallback only for the isolated menu capture.
            var options = (StackPanel)AddFolderFlyout.Content;
            var shade = (byte)(options.ActualTheme == ElementTheme.Light ? 243 : 32);
            options.Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, shade, shade, shade));
            try { await UiSmokeCapture.SaveAsync(options, Path.Combine(output, $"backup-options-{width}-{theme}.png")); }
            finally { options.ClearValue(Panel.BackgroundProperty); }
            ShowPersonalBackup_Click(AddBackupAction, new RoutedEventArgs());
            CustomBackupSourceBox.Text = @"C:\Users\Example\My projects";
            await Capture("add");
            BackupJobsTab.IsChecked = true;
            await Capture("empty");
            if (NoBackupJobs.Visibility != Visibility.Visible || BackupSummary.Visibility != Visibility.Collapsed ||
                Grid.GetColumn(BackupSelectionPill) != 1)
                throw new InvalidOperationException("An empty jobs view should offer both ways to create a job.");
            _cloudTransferJobsPreview = [idle, idle with
            {
                Plan = job with { Id = "sample-attention", Source = job.Source with { Path = @"C:\Users\Example\Pictures\Trips" } },
                State = TransferJobState.Attention, Error = "Reconnect your account to resume this backup."
            }];
            Refresh();
            await Capture("jobs");
            if (ScheduledBackups.Children.Count != 2 || NoBackupJobs.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Every job must appear once.");
            _cloudTransferJobsPreview = null;
            Refresh();
            BackupToolsTab.IsChecked = true;
            await Capture("tools");
            if (BackupToolsView.Visibility != Visibility.Visible || Grid.GetColumn(BackupSelectionPill) != 2 || CloudImportRows.Children.Count != 2 ||
                BackupSummary.Visibility != Visibility.Visible || BackupJobsView.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Tools must identify the destination and hide the job list.");
            BackupFoldersTab.IsChecked = true;
            if (CustomBackupSourceBox.Text.Length == 0 || PersonalBackupForm.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Switching tabs lost a folder draft.");
            CancelPersonalBackup_Click(AddBackupAction, new RoutedEventArgs());
        }
        ShowSample(ClientPreview.ForState(ClientState.NotConnected));
        await Task.Delay(450);
        if (!BackupConnectInfo.IsOpen || AddPersonalChoice.IsEnabled || BackupSummary.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Disconnected users must see account setup before adding a personal folder.");
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"backup-first-run-{theme}.png"));
    }
}
