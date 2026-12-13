using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using CloudInlet.Views;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;
using CardContentAlignment = CommunityToolkit.WinUI.Controls.ContentAlignment;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, TextBlock> _backupLocations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IconSourceElement> _backupStateIcons = new(StringComparer.OrdinalIgnoreCase);

    private void BackupSection_Checked(object sender, RoutedEventArgs args)
    {
        if (BackupToolsView is null || sender is not RadioButton tab) return;
        var previous = Grid.GetColumn(BackupSelectionPill) switch { 1 => BackupJobsTab, 2 => BackupToolsTab, _ => BackupFoldersTab };
        if (_currentPage == "backup" && tab.IsLoaded && previous.ActualWidth > 0 && tab.ActualWidth > 0)
        {
            var center = previous.TransformToVisual(tab).TransformPoint(new(previous.ActualWidth / 2, 0));
            _backupMotion.MoveFrom(center.X - tab.ActualWidth / 2, _uiSettings.AnimationsEnabled);
        }
        Grid.SetColumn(BackupSelection, Grid.GetColumn(tab));
        Grid.SetColumn(BackupSelectionPill, Grid.GetColumn(tab));
        var selected = tab == BackupJobsTab ? BackupJobsView : tab == BackupToolsTab ? BackupToolsView : BackupFoldersView;
        foreach (var section in new[] { BackupFoldersView, BackupJobsView, BackupToolsView })
            section.Visibility = section == selected ? Visibility.Visible : Visibility.Collapsed;
        UpdateBackupSummary();
        if (_currentPage != "backup") return;
        if (tab == BackupToolsTab) RefreshCloudImportSources();
        BackupPage.ChangeView(null, 0, null, true);
        FluentIconMotion.PlayEntrance(RootGrid, selected);
    }

    private void UpdateBackupSummary()
    {
        var settings = BackupSettings;
        bool accountView = BackupJobsTab.IsChecked != true;
        BackupSummary.Visibility = settings.IsConfigured && accountView ? Visibility.Visible : Visibility.Collapsed;
        BackupConnectInfo.IsOpen = accountView && !settings.IsConfigured;
        BackupConnectInfo.Visibility = BackupConnectInfo.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        AddPersonalChoice.IsEnabled = settings.IsConfigured;
        AddBackupAction.IsEnabled = !_busy;
        foreach (var card in BackupJobChoices.Children.OfType<SettingsCard>()) card.IsEnabled = !_busy;
        if (!settings.IsConfigured) PersonalBackupForm.Visibility = Visibility.Collapsed;
        MoreWindowsFolders.Visibility = MoreBackupRows.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (MoreWindowsFolders.IsChecked != true) MoreFoldersText.Text = $"Show all {_backupSwitches.Count}";
        if (!settings.IsConfigured || !accountView) return;
        var count = _backupSwitches.Values.Count(toggle => toggle.IsOn) + settings.CustomBackups.Count;
        var tools = BackupToolsTab.IsChecked == true;
        var moved = settings.Backups.Count(folder => _backupSwitches.TryGetValue(folder.Name, out var toggle) && !toggle.IsOn);
        var kind = tools ? "cloud" : moved > 0 ? "warning" : count == 0 ? "cloud" : "shield";
        if (!Equals(BackupSummaryIcon.Tag, kind))
        {
            BackupSummaryIcon.Tag = kind;
            BackupSummaryIcon.IconSource = FluentIcons.Source(kind, 40);
        }
        BackupSummaryTitle.Text = (tools, moved, count) switch
        {
            (true, _, _) => "Import destination",
            (_, 1, _) => "Review 1 Windows folder location",
            (_, > 1, _) => $"Review {moved} Windows folder locations",
            (_, _, 0) => "Choose folders to back up",
            (_, _, 1) => "Backup enabled for 1 folder",
            _ => $"Backup enabled for {count} folders"
        };
        var prefix = settings.Prefix.Trim('/');
        var target = settings.BucketName + (prefix.Length == 0 ? "" : "/" + prefix);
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
        BackupFoldersTab.IsChecked = true;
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
        if (MoreBackupRows is null) return;
        var expanded = MoreWindowsFolders.IsChecked == true;
        MoreBackupRows.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        MoreFoldersText.Text = expanded ? "Show fewer" : $"Show all {BackupRows.Children.Count + MoreBackupRows.Children.Count}";
        MoreFoldersChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        AutomationProperties.SetName(MoreWindowsFolders, expanded ? "Show fewer Windows folders" : "Show all Windows folders");
        if (expanded) FluentIconMotion.PlayEntrance(RootGrid, MoreBackupRows);
        UpdateResponsiveLayout();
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

        var wrapPicker = width < 580 * scale && BackupAccountPicker.Visibility == Visibility.Visible;
        Grid.SetRow(BackupAccountActions, wrapPicker ? 1 : 0);
        Grid.SetColumn(BackupAccountActions, wrapPicker ? 0 : 2);
        Grid.SetColumnSpan(BackupAccountActions, wrapPicker ? 3 : 1);
        BackupAccountActions.Margin = new Thickness(0, wrapPicker ? 10 : 0, 0, 0);
        BackupAccountActions.HorizontalAlignment = wrapPicker ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        foreach (var (name, card) in _backupCards)
        {
            card.ContentAlignment = width < 430 * scale ? CardContentAlignment.Vertical : CardContentAlignment.Right;
            _backupPaths[name].MaxWidth = Math.Max(112, Math.Min(310 * scale, width * 0.35));
        }
        foreach (var card in CustomBackupRows.Children.OfType<SettingsCard>())
        {
            card.ContentAlignment = width < 430 * scale
                ? CardContentAlignment.Vertical : CardContentAlignment.Right;
        }
        foreach (var card in ScheduledBackups.Children.OfType<SettingsCard>())
        {
            card.ContentAlignment = width < 570 * scale ? CardContentAlignment.Vertical : CardContentAlignment.Right;
            if (card.Content is StackPanel actions) actions.Orientation = width < 380 * scale ? Orientation.Vertical : Orientation.Horizontal;
        }
    }
}
