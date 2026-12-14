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
            BackupPage.ChangeView(null, 0, null, true);
            await Capture("folders");
            if (BackupSummary.Visibility != Visibility.Visible || !BackupSummaryTitle.Text.Contains("3 folders") ||
                BackupRows.Children.OfType<BackupFolderTile>().Count(t => t.Visibility == Visibility.Visible) != 6 || _personalTiles.Count != 1 ||
                !_backupSwitches["Desktop"].IsOn || string.IsNullOrEmpty(_backupCards["Desktop"].Location))
                throw new InvalidOperationException("Enabled folders, their paths and the account summary must stay visible.");
            if (_backupCards["Documents"].Visibility != Visibility.Visible || _backupCards["Desktop"].ShowsCommands ||
                _backupCards["Saved Games"].Visibility != Visibility.Visible || _backupSwitches["Desktop"].Visibility != Visibility.Visible ||
                !_personalTiles.Single().ShowsCommands || _personalTiles.Single().Visibility != Visibility.Visible)
                throw new InvalidOperationException("Keep nearby switches for Windows folders and a menu for personal folders.");
            void CheckTiles()
            {
                var cards = BackupRows.Children.OfType<BackupFolderTile>().Where(t => t.Visibility == Visibility.Visible).ToArray();
                if (BackupRows.ColumnDefinitions.Count < 2 || Grid.GetColumn(BackupAside) != 1 || BackupSummary.ActualWidth < 190 ||
                    cards.Any(tile => tile.ActualWidth < 150 || tile.ActualWidth >= BackupRows.ActualWidth || tile.Title.ActualHeight < 12))
                    throw new InvalidOperationException("The folder library and destination must both fit, with at least two columns of folders.");
                var cells = cards.Select(tile => (Grid.GetColumn(tile), Grid.GetRow(tile))).ToArray();
                if (cells.Distinct().Count() != cards.Length || cells.Select((cell, i) => cell.Item2 * BackupRows.ColumnDefinitions.Count + cell.Item1 == i).Contains(false))
                    throw new InvalidOperationException("Folder tiles must fill the grid without overlaps or empty spaces.");
            }
            CheckTiles();
            var title = PageTitle.TransformToVisual(RootGrid).TransformBounds(new(0, 0, PageTitle.ActualWidth, PageTitle.ActualHeight));
            var add = AddBackupAction.TransformToVisual(RootGrid).TransformBounds(new(0, 0, AddBackupAction.ActualWidth, AddBackupAction.ActualHeight));
            if (title.Right > add.Left && title.Top < add.Bottom && title.Bottom > add.Top || add.Right > RootGrid.ActualWidth + 1)
                throw new InvalidOperationException($"The title and Add folder must fit at {width}px.");
            if (width == 1360) continue;
            foreach (var tile in new[] { _backupCards["Desktop"], _backupCards["Documents"], _personalTiles.Single() })
            {
                tile.ShowDetails!();
                try
                {
                    await Task.Delay(400);
                    if (_activeDialog is not { IsLoaded: true } dialog || dialog.Title as string != tile.Title.Text ||
                        FindDescendant<TextBlock>(dialog, text => text.Text == tile.Location) is null ||
                        FindDescendant<TextBlock>(dialog, text => text.Text.StartsWith(preview.Settings.BucketName + "/")) is null)
                        throw new InvalidOperationException("Folder details must show the selected PC and cloud paths.");
                    if (tile == _backupCards["Desktop"])
                        await UiSmokeCapture.SaveAsync(dialog, Path.Combine(output, $"backup-details-{width}-{theme}.png"));
                }
                finally { _activeDialog?.Hide(); }
                await Task.Delay(250);
            }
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
                    !_backupCards["Desktop"].HasWarning ||
                    BackupAccountPicker.SelectedIndex != 0 || string.IsNullOrEmpty(_backupCards["Desktop"].Location) || BackupSummaryTarget.ActualWidth < 60)
                    throw new InvalidOperationException("A moved Windows folder needs a visible warning and a protected switch.");
                BackupAccountPicker.Visibility = Visibility.Collapsed;
                BackupAccountPicker.ItemsSource = null;
                ShowSample(preview);
            }

            ChooseWindowsFolders_Click(AddBackupAction, new RoutedEventArgs());
            await Capture("expanded");
            CheckTiles();
            if (_backupCards.Count != CloudInlet.Windows.KnownFolderBackup.FolderIds.Count || _backupCards.Values.Any(card => card.Visibility != Visibility.Visible) ||
                _backupSwitches.Values.Any(toggle => toggle.Visibility != Visibility.Visible) || _backupCards["Desktop"].ShowsCommands)
                throw new InvalidOperationException("Management must show every Windows folder switch without duplicate commands.");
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
            if (BackupJobsView.Visibility != Visibility.Collapsed || BackupSummary.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Do not show an empty jobs list or hide the current destination.");
            _cloudTransferJobsPreview = [idle, idle with
            {
                Plan = job with { Id = "sample-attention", Source = job.Source with { Path = @"C:\Users\Example\Pictures\Trips" } },
                State = TransferJobState.Attention, Error = "Reconnect your account to resume this backup."
            }];
            Refresh();
            RevealBackupSection("backup/jobs");
            await Capture("jobs");
            if (ScheduledBackups.Children.Count != 2 || BackupJobsView.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Every job must appear once.");
            _cloudTransferJobsPreview = null;
            Refresh();
            RevealBackupSection("backup/tools");
            await Capture("tools");
            if (!BackupOptions.IsOpen || CloudImportRows.Children.Count != 2 || BackupSummary.Visibility != Visibility.Visible ||
                BackupJobsView.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Expanding tools must populate the local import choices and preserve the destination.");
            BackupOptions.Hide();
            if (CustomBackupSourceBox.Text.Length == 0 || PersonalBackupForm.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Opening tools lost a folder draft.");
            CancelPersonalBackup_Click(AddBackupAction, new RoutedEventArgs());
        }
        ShowSample(preview with { Settings = preview.Settings with { Backups = [], CustomBackups = [] } });
        await Task.Delay(440);
        if (ManageWindowsHint.Visibility != Visibility.Visible || _backupCards["Documents"].Visibility != Visibility.Visible ||
            _backupSwitches["Documents"].Visibility != Visibility.Visible || _personalTiles.Count != 0)
            throw new InvalidOperationException("The first folder should be selectable directly from the page.");
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"backup-empty-{theme}.png"));
        ShowSample(ClientPreview.ForState(ClientState.NotConnected));
        await Task.Delay(450);
        if (BackupConnectInfo.Visibility != Visibility.Visible || BackupFoldersView.Visibility == Visibility.Visible || AddWindowsChoice.IsEnabled || AddPersonalChoice.IsEnabled || BackupSummary.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Disconnected users must see account setup before adding a personal folder.");
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"backup-first-run-{theme}.png"));
    }
}
