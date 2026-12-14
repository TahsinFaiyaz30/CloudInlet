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

    private readonly Dictionary<string, StackPanel> _folderCommands = new(StringComparer.OrdinalIgnoreCase);

    private StackPanel CreateFolderCommands(string name, Func<string> path, Action? stopWindows, StackPanel? actions = null)
    {
        actions ??= new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleButtonStyle"];
        var open = new Button { Content = new FontIcon { Glyph = "\uE838", FontSize = 16 }, Style = style, MinHeight = 34, MinWidth = 36 };
        AutomationProperties.SetName(open, $"Open {name} in File Explorer");
        ToolTipService.SetToolTip(open, "Open folder");
        open.Click += (_, _) =>
        {
            if (_viewModel.Preview is not null || !System.IO.Path.IsPathFullyQualified(path())) return;
            try
            {
                var folder = path();
                if (!System.IO.Directory.Exists(folder)) throw new System.IO.DirectoryNotFoundException("This folder is unavailable.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception error) { ShowError(error); }
        };
        actions.Children.Add(open);
        var stop = new MenuFlyoutItem { Text = "Stop backup…", Tag = name, Icon = new FontIcon { Glyph = "\uE711" } };
        if (stopWindows is null) stop.Click += RemoveCustomBackup_Click;
        else stop.Click += (_, _) => stopWindows();
        var menu = new MenuFlyout();
        FluentIconMotion.Attach(menu);
        menu.Items.Add(stop);
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu,
            Style = style, MinHeight = 34, MinWidth = 36 };
        AutomationProperties.SetName(more, $"More options for {name}");
        ToolTipService.SetToolTip(more, "More options");
        actions.Children.Add(more);
        return actions;
    }

    private static void SetFolderStopEnabled(StackPanel commands, bool enabled)
    {
        var more = (Button)commands.Children[^1];
        more.IsEnabled = enabled;
        ((MenuFlyout)more.Flyout).Items[0].IsEnabled = enabled;
    }

    private void BackupOptions_Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        // Defer discovery until the expander has committed its open state.
        DispatcherQueue.TryEnqueue(() => { if (!_closed) RefreshCloudImportSources(); });
    }

    private void RevealBackupSection(string route) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _currentPage != "backup") return;
        if (route == "backup/tools") BackupOptions.IsExpanded = true;
        if (route == "backup/jobs" && BackupJobsView.Visibility != Visibility.Visible)
        {
            if (AddBackupAction.IsEnabled) AddFolderFlyout.ShowAt(AddBackupAction);
            return;
        }
        FrameworkElement? section = route switch
        {
            "backup/tools" => BackupOptions,
            "backup/jobs" => BackupJobsView,
            "backup/windows" => BackupSummary,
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
        var manage = MoreWindowsFolders.IsChecked == true;
        var empty = settings.Backups.Count == 0 && settings.CustomBackups.Count == 0;
        FolderListTitle.Text = manage || empty ? "Windows folders" : "Folders on this PC";
        MoreFoldersText.Text = manage ? "Done" : empty ? "Show all folders" : "Manage Windows folders";
        MoreFoldersChevron.Glyph = manage ? "\uE73E" : empty ? "\uE70D" : "\uE713";
        AutomationProperties.SetName(MoreWindowsFolders, manage ? "Done managing Windows folders" : "Manage Windows folders");
        ManageWindowsHint.Visibility = manage || empty ? Visibility.Visible : Visibility.Collapsed;
        PersonalFoldersHeading.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        MoreBackupRows.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (name, toggle) in _backupSwitches)
        {
            // Keep saved mappings and work in progress visible, even after a location changed.
            var assigned = settings.Backups.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var showSwitch = manage || !assigned;
            var visible = manage || assigned || (empty && CommonBackups.Contains(name)) ||
                _backupJobs.ContainsKey(name) || _backupResultWarnings.ContainsKey(name);
            _backupCards[name].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            toggle.Visibility = showSwitch ? Visibility.Visible : Visibility.Collapsed;
            var commands = _folderCommands[name];
            commands.Visibility = showSwitch ? Visibility.Collapsed : Visibility.Visible;
            SetFolderStopEnabled(commands, toggle.IsOn && toggle.IsEnabled);
        }
    }

    private void UpdateBackupSummary()
    {
        var settings = BackupSettings;
        BackupSummary.Visibility = BackupFoldersView.Visibility = settings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        BackupConnectInfo.Visibility = settings.IsConfigured ? Visibility.Collapsed : Visibility.Visible;
        AddWindowsChoice.IsEnabled = AddPersonalChoice.IsEnabled = settings.IsConfigured;
        AddBackupAction.IsEnabled = !_busy;
        if (!settings.IsConfigured) { PersonalBackupForm.Visibility = Visibility.Collapsed; return; }
        PresentFolderInventory();
        var count = _backupSwitches.Values.Count(toggle => toggle.IsOn) + settings.CustomBackups.Count;
        var moved = settings.Backups.Count(folder => _backupSwitches.TryGetValue(folder.Name, out var toggle) && !toggle.IsOn);
        var kind = moved > 0 ? "warning" : "folder";
        if (!Equals(BackupSummaryIcon.Tag, kind))
        {
            BackupSummaryIcon.Tag = kind;
            BackupSummaryIcon.IconSource = FluentIcons.Source(kind, 32);
        }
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
        if (MoreBackupRows is null || _backupCards.Count == 0) return;
        PresentFolderInventory();
        if (MoreWindowsFolders.IsChecked == true) FluentIconMotion.PlayEntrance(RootGrid, WindowsFolderList);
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

        var multiple = BackupAccountPicker.Visibility == Visibility.Visible;
        var wrapPicker = width < (multiple ? 720 : 420) * scale;
        OpenBackupLabel.Visibility = !multiple || width >= 800 * scale ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(BackupAccountActions, wrapPicker ? 1 : 0);
        Grid.SetColumn(BackupAccountActions, wrapPicker ? 0 : 2);
        Grid.SetColumnSpan(BackupAccountActions, wrapPicker ? 3 : 1);
        BackupAccountActions.Margin = new Thickness(0, wrapPicker ? 10 : 0, 0, 0);
        BackupAccountActions.HorizontalAlignment = wrapPicker ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        foreach (var (name, card) in _backupCards)
        {
            card.ContentAlignment = width < 450 * scale ? CardContentAlignment.Vertical : CardContentAlignment.Right;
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
