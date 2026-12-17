using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using CloudInlet.Views;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;
using CardContentAlignment = CommunityToolkit.WinUI.Controls.ContentAlignment;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private readonly List<BackupFolderTile> _personalTiles = [];

    private void OpenBackupPath(string path)
    {
        if (_viewModel.Preview is not null) return;
        try
        {
            if (!System.IO.Path.IsPathFullyQualified(path) || !System.IO.Directory.Exists(path))
                throw new System.IO.DirectoryNotFoundException("This folder is unavailable.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) { ShowError(error); }
    }

    private async void ShowBackupDetails(BackupFolderTile tile, string? customPrefix)
    {
        try
        {
            var settings = BackupSettings;
            var path = tile.Location;
            var mapped = settings.Backups.FirstOrDefault(b => b.Name.Equals(tile.Title.Text, StringComparison.OrdinalIgnoreCase));
            var relative = mapped is null ? tile.Title.Text :
                System.IO.Path.GetRelativePath(settings.RootPath, mapped.DestinationPath).Replace('\\', '/');
            var prefix = customPrefix ?? (settings.Prefix.TrimEnd('/') + "/" + relative);
            var target = settings.BucketName + "/" + prefix.Trim('/');
            var details = new StackPanel { Spacing = 8 };
            void Location(string heading, string value)
            {
                details.Children.Add(CreateFolderTitle(heading));
                details.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                    Margin = new Thickness(0, 0, 0, 6) });
            }
            Location("On this PC", path);
            Location(customPrefix is null && mapped is null ? "Proposed cloud folder" : "Cloud folder", target);
            var explanation = tile.HasWarning ? AutomationProperties.GetHelpText(tile.Toggle).Replace(path + Environment.NewLine, "") :
                tile.Spinner.IsActive ? tile.Status.Text :
                customPrefix is null && !tile.Toggle.IsOn ? "You can review the new Windows save location before you start backup." :
                "Changes and deletions sync both ways. You can review retained versions in Storage.";
            details.Children.Add(SourceImportDialog.Text(explanation, true));
            var dialog = new ContentDialog
            {
                Title = tile.Title.Text, Content = SourceImportDialog.ScrollContent(details, preferredWidth: 360),
                PrimaryButtonText = "Open folder", CloseButtonText = "Close",
                IsPrimaryButtonEnabled = _viewModel.Preview is null && System.IO.Path.IsPathFullyQualified(path)
            };
            if (await ShowModalAsync(dialog) == ContentDialogResult.Primary) OpenBackupPath(path);
        }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }

    private void BackupOptions_Opened(object sender, object args) => RefreshCloudImportSources();

    private void RevealBackupSection(string route) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _currentPage != "backup") return;
        if (route == "backup/tools")
        {
            MoreBackupTools.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            BackupOptions.ShowAt(MoreBackupTools);
            return;
        }
        if (route == "backup/jobs" && BackupJobsView.Visibility != Visibility.Visible)
        {
            if (AddBackupAction.IsEnabled) AddFolderFlyout.ShowAt(AddBackupAction);
            return;
        }
        FrameworkElement? section = route switch
        {
            "backup/jobs" => BackupJobsView,
            "backup/windows" => FolderInventory,
            _ => null
        };
        if (section is null) BackupPage.ChangeView(null, 0, null, true);
        else section.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = _uiSettings.AnimationsEnabled, VerticalAlignmentRatio = 0 });
    });

    private void ChooseWindowsFolders_Click(object sender, RoutedEventArgs args)
    {
        AddFolderFlyout.Hide();
        if (!BackupSettings.IsConfigured || _busy) return;
        MoreWindowsFolders.IsChecked = true;
        RevealBackupSection("backup/windows");
    }

    private void PresentFolderInventory()
    {
        var settings = BackupSettings;
        var expanded = MoreWindowsFolders.IsChecked == true;
        var empty = settings.Backups.Count == 0 && settings.CustomBackups.Count == 0;
        // Keep configured and changing folders visible, including uncommon Windows locations.
        var shown = new HashSet<string>(CommonBackups, StringComparer.OrdinalIgnoreCase);
        foreach (var name in _backupCards.Keys)
            if (_backupJobs.ContainsKey(name) || _backupResultWarnings.ContainsKey(name) ||
                settings.Backups.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) shown.Add(name);
        foreach (var name in new[] { "Music", "Videos" })
            if (shown.Count < 6 && _backupCards.ContainsKey(name)) shown.Add(name);
        MoreFoldersText.Text = expanded ? "Show fewer" : $"Show all {_backupCards.Count}";
        MoreFoldersChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        MoreWindowsFolders.Visibility = shown.Count < _backupCards.Count || expanded ? Visibility.Visible : Visibility.Collapsed;
        var help = expanded ? "Show fewer Windows folders" : "Show all Windows folders";
        ToolTipService.SetToolTip(MoreWindowsFolders, help);
        AutomationProperties.SetName(MoreWindowsFolders, help);
        ManageWindowsHint.Visibility = expanded || empty ? Visibility.Visible : Visibility.Collapsed;
        PersonalFolders.Visibility = settings.CustomBackups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var (name, tile) in _backupCards)
            tile.Visibility = expanded || shown.Contains(name) ? Visibility.Visible : Visibility.Collapsed;
    }

    private (CloudInlet.Core.Sync.SyncEngine Engine, string Relative)[] _shownLocalOnly = [];
    private void UpdateLocalOnly()
    {
        var items = _controller.LocalOnlyItems().ToArray();
        if (_shownLocalOnly.SequenceEqual(items)) return;
        _shownLocalOnly = items;
        LocalOnlyItems.Children.Clear();
        LocalOnlyItems.Visibility = items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Length == 0) return;
        LocalOnlyItems.Children.Add(new TextBlock { Text = "On this PC only", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        LocalOnlyItems.Children.Add(SourceImportDialog.Text("Backup stays off for these items until you resume it.", true));
        foreach (var (engine, relative) in items)
        {
            var full = System.IO.Path.Combine(engine.RootPath, relative.TrimEnd('/').Replace('/', '\\'));
            var content = new StackPanel { Spacing = 2 };
            content.Children.Add(SourceImportDialog.Text(full));
            content.Children.Add(SourceImportDialog.Text("Resume backup", true));
            var button = new Button { Content = ConnectorBranding.WithIcon(content,
                FluentIcons.Create(relative.EndsWith('/') ? "folder" : "document", 22)),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(button, "Resume backup for " + full);
            ToolTipService.SetToolTip(button, "Resume backup");
            button.Click += async (_, _) =>
            {
                try
                {
                    if (await ShowModalAsync(new ContentDialog { Title = "Resume backup?", CloseButtonText = "Cancel",
                        Content = SourceImportDialog.Text(full + Environment.NewLine + "Local files may be uploaded again. Changes will sync both ways."),
                        PrimaryButtonText = "Resume backup" }) != ContentDialogResult.Primary) return;
                    await engine.ResumeLocalBackupAsync(relative);
                    UpdateLocalOnly();
                }
                catch (Exception error) { if (!_closed) ShowError(error); }
            };
            LocalOnlyItems.Children.Add(button);
        }
    }

    private void UpdateBackupSummary()
    {
        UpdateLocalOnly();
        var settings = BackupSettings;
        BackupSummary.Visibility = BackupFoldersView.Visibility = settings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        BackupConnectInfo.Visibility = settings.IsConfigured ? Visibility.Collapsed : Visibility.Visible;
        AddWindowsChoice.IsEnabled = AddPersonalChoice.IsEnabled = settings.IsConfigured;
        AddBackupAction.IsEnabled = !_busy;
        if (!settings.IsConfigured) { PersonalBackupForm.Visibility = Visibility.Collapsed; return; }
        PresentFolderInventory();
        var count = _backupSwitches.Values.Count(toggle => toggle.IsOn) + settings.CustomBackups.Count;
        var moved = settings.Backups.Count(folder => _backupSwitches.TryGetValue(folder.Name, out var toggle) && !toggle.IsOn);
        BackupSummaryTitle.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[
            moved > 0 ? "CloudInletAttentionTextStyle" : "CloudInletBodySecondaryTextStyle"];
        BackupSummaryTitle.Text = (moved, count) switch
        {
            (1, _) => "Review 1 Windows folder location",
            (> 1, _) => $"Review {moved} Windows folder locations",
            (_, 0) => "Choose which folders to sync with this location.",
            (_, 1) => "1 folder · Two-way sync",
            _ => $"{count} folders · Two-way sync"
        };
        var prefix = settings.Prefix.Trim('/');
        var target = settings.BucketName + (prefix.Length == 0 ? "" : " / " + prefix);
        if (BackupAccountPicker.Visibility != Visibility.Visible && BackupAccountPicker.SelectedItem is BackupChoice choice &&
            !choice.Label.Equals(settings.BucketName, StringComparison.OrdinalIgnoreCase))
            target = $"{choice.Label} · {target}";
        BackupSummaryTarget.Text = target;
        ToolTipService.SetToolTip(BackupSummaryTarget, target);
        if (BackupAccountPicker.SelectedItem is BackupChoice selected)
            ToolTipService.SetToolTip(BackupAccountPicker, "Switch backup account · " + selected.Label);
        ToolTipService.SetToolTip(BrowseBackupRoot, "Open " + settings.RootPath);
    }

    private void ShowPersonalBackup_Click(object sender, RoutedEventArgs args)
    {
        AddFolderFlyout.Hide();
        if (!BackupSettings.IsConfigured || _busy) return;
        PersonalBackupForm.Visibility = Visibility.Visible;
        BackupPage.ChangeView(null, 0, null, true);
        FluentIconMotion.PlayEntrance(RootGrid, PersonalBackupForm);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && PersonalBackupForm.Visibility == Visibility.Visible && _currentPage == "backup")
                CustomBackupSourceBox.Focus(FocusState.Programmatic);
        });
    }

    private void CancelPersonalBackup_Click(object sender, RoutedEventArgs args)
    {
        PersonalBackupForm.Visibility = Visibility.Collapsed;
        CustomBackupSourceBox.Text = CustomBackupNameBox.Text = "";
        AddBackupAction.Focus(FocusState.Programmatic);
    }

    private void MoreWindowsFolders_Toggled(object sender, RoutedEventArgs args)
    {
        if (BackupRows is null || _backupCards.Count == 0) return;
        PresentFolderInventory();
        UpdateFolderCardLayouts();
        FluentIconMotion.PlayEntrance(RootGrid, BackupRows);
    }

    private static TextBlock CreateFolderTitle(string name) => new()
    {
        Text = name,
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["BodyStrongTextBlockStyle"],
        FontSize = 14,
        TextWrapping = TextWrapping.Wrap
    };

    private static TextBlock CreateFolderLocation(string path)
    {
        var text = new TextBlock
        {
            Text = path,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletSecondaryTextStyle"],
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(text, path);
        return text;
    }

    private static StackPanel CreateFolderDescription(string state, string path)
    {
        var details = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        details.Children.Add(new TextBlock
        {
            Text = state,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletBodySecondaryTextStyle"],
            TextWrapping = TextWrapping.Wrap
        });
        details.Children.Add(CreateFolderLocation(path));
        return details;
    }

    private void UpdateFolderCardLayouts()
    {
        var width = BackupContent.Width - BackupContent.Padding.Left - BackupContent.Padding.Right;
        if (!double.IsFinite(width) || width <= 0) return;
        var scale = Math.Max(1, _uiSettings.TextScaleFactor);

        var stackAside = width < 575 * scale;
        var aside = stackAside ? 0 : Math.Min(width * .36, 272 * scale);
        BackupWorkspace.ColumnSpacing = stackAside ? 0 : 24;
        BackupWorkspace.RowSpacing = stackAside ? 16 : 0;
        BackupAsideColumn.Width = new GridLength(aside);
        Grid.SetColumn(BackupAside, stackAside ? 0 : 1);
        Grid.SetRow(BackupAside, stackAside ? 1 : 0);

        var available = width - aside - BackupWorkspace.ColumnSpacing;
        var columns = Math.Clamp((int)((available + 12) / (164 * scale + 12)), 1, 4);
        // Hidden Windows folders must leave no holes between the active tiles.
        var cardIndex = 0;
        foreach (var tile in BackupRows.Children.OfType<BackupFolderTile>())
        {
            if (tile.Visibility != Visibility.Visible) continue;
            Grid.SetColumn(tile, cardIndex % columns);
            Grid.SetRow(tile, cardIndex / columns);
            cardIndex++;
        }
        while (BackupRows.ColumnDefinitions.Count < columns) BackupRows.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        while (BackupRows.ColumnDefinitions.Count > columns) BackupRows.ColumnDefinitions.RemoveAt(BackupRows.ColumnDefinitions.Count - 1);
        var rows = (cardIndex + columns - 1) / columns;
        while (BackupRows.RowDefinitions.Count < rows) BackupRows.RowDefinitions.Add(new() { Height = GridLength.Auto });
        while (BackupRows.RowDefinitions.Count > rows) BackupRows.RowDefinitions.RemoveAt(BackupRows.RowDefinitions.Count - 1);
        ArrangeTiles(PersonalTiles, columns);
        ArrangeTiles(ScheduledBackups, available >= 540 * scale ? 2 : 1);
        foreach (var card in ScheduledBackups.Children.OfType<SettingsCard>())
            card.ContentAlignment = CardContentAlignment.Vertical;
    }
}
