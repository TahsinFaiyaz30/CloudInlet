using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Views;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private sealed record BackupChoice(ClientController Profile, string Label);
    private ClientController? _editingBackup, _selectedBackup;
    private AppSettings? _newBackup, _loadedEditor;
    private bool _bindingAccounts;
    private string? _editingTransferAccount;
    private string? _accountsRevision;
    private ClientController BackupController => _selectedBackup ?? _controller.FindBackupProfile(_controller.DefaultAccount("b2")) ?? _controller;
    private AppSettings EditorSettings => _viewModel.Preview?.Settings ?? _newBackup ?? (_editingBackup ?? BackupController).Settings;
    private AppSettings BackupSettings => _viewModel.Preview?.Settings ?? BackupController.Settings;

    private string? _scheduledBackupRevision;
    private async void AddScheduledBackup_Click(object sender, RoutedEventArgs args)
    {
        AddFolderFlyout.Hide();
        if (_busy || _viewModel.Preview is not null) return;
        try
        {
            var path = await DesktopPickers.PickFolderAsync(PickerOwner, "Choose the folder to back up", ConnectorToken);
            if (path is null) return;
            var source = LocalTransferEndpoint.ForFolder(path);
            var choice = await PickCloudTransferAsync(source, cloudDestinationOnly: true, folderBackup: true);
            if (choice?.Destination is not { } destination) return;
            await _controller.StartCloudTransferAsync(source, destination, TransferOperation.Copy, TransferConflictPolicy.Replace,
                choice.Exclusions, ConnectorToken, folderBackup: true);
            if (!_closed && _currentPage == "backup") RevealBackupSection("backup/jobs");
            ShowInfo("Folder backup started.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }

    private async void AddConnectorSync_Click(object sender, RoutedEventArgs args)
    {
        AddFolderFlyout.Hide();
        if (_busy || _viewModel.Preview is not null) return;
        try
        {
            var path = await DesktopPickers.PickFolderAsync(PickerOwner, "Choose the Windows folder to sync", ConnectorToken);
            if (path is null) return;
            var dialog = new ContentDialog { Title = "Sync a Windows folder", PrimaryButtonText = "Start sync", CloseButtonText = "Cancel", IsPrimaryButtonEnabled = false };
            CloudLocationPicker? selection = null;
            using var picker = new CloudLocationPicker(_controller, PickerOwner, "Cloud location", ConnectorToken,
                () => dialog.IsPrimaryButtonEnabled = selection is { IsWorking: false, Location: not null },
                ShowError, null, () => ConnectorCapabilities.WindowsSync | ConnectorCapabilities.Browse, cloudOnly: true);
            selection = picker;
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(SourceImportDialog.Text("Sync changes in both directions between " + path + " and the selected cloud folder."));
            panel.Children.Add(picker.Surface);
            dialog.Content = panel;
            if (await ShowModalAsync(dialog) != ContentDialogResult.Primary || picker.IsWorking || picker.Location is not { } selected) return;
            await _controller.AddConnectorRootAsync(path, selected, ConnectorToken);
            if (!_closed && _currentPage == "backup") RevealBackupSection("backup/jobs");
            ShowInfo("Windows sync started.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }

    private void RenderScheduledBackups(IReadOnlyList<TransferJobSnapshot> jobs)
    {
        var backups = jobs.Where(j => j.Plan.IsFolderBackup).ToArray();
        var roots = _controller.ConnectorRoots.Select(p => (Root: p, Status: _controller.ConnectorRootStatus(p.Path))).ToArray();
        var revision = string.Join("|", backups.Select(j => $"{j.Plan.Id}:{j.State}:{j.Error}")) + ":" + _controller.AccountsVersion +
            ":" + string.Join("|", roots.Select(p => $"{p.Root.Id}:{p.Root.Stopping}:{p.Status?.State}:{(p.Status?.State == ClientState.Attention ? p.Status.Message : "")}"));
        if (revision == _scheduledBackupRevision) return;
        _scheduledBackupRevision = revision;
        ScheduledBackups.Children.Clear();
        var empty = backups.Length + roots.Length == 0;
        BackupJobsView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        BackupJobHeading.Text = "Backup jobs · All accounts";
        foreach (var (root, snapshot) in roots)
        {
            var status = root.Stopping ? "Stop requested" : snapshot?.State switch
            {
                ClientState.UpToDate => "Up to date",
                ClientState.Attention => snapshot.Message,
                ClientState.Syncing => "Syncing",
                ClientState.Paused => "Paused",
                ClientState.Offline => "Offline",
                ClientState.NotConnected => "Disconnected",
                _ => "Connecting"
            };
            var actions = AddBackupJobRow(root.Path, root.Location, true, status,
                snapshot?.State == ClientState.Attention || root.Stopping);
            var stop = BackupJobMenu(actions, root.Path, root.Stopping ? "Retry stop…" : "Stop Windows sync…");
            stop.Click += async (_, _) =>
            {
                try
                {
                    var review = new ContentDialog { Title = "Stop Windows sync?", Content = "CloudInlet will download remaining online-only files before disconnecting " + root.Path + ".", PrimaryButtonText = "Stop sync", CloseButtonText = "Cancel" };
                    if (_viewModel.Preview is null && await ShowModalAsync(review) == ContentDialogResult.Primary) await _controller.StopConnectorRootAsync(root.Id, ConnectorToken);
                }
                catch (Exception e) { if (!_closed) ShowError(e); }
            };
        }
        foreach (var job in backups)
        {
            var id = job.Plan.Id;
            var target = job.Plan.Destination;
            var status = job.State switch
            {
                TransferJobState.Completed => "Watching for changes",
                TransferJobState.Running => "Backing up",
                TransferJobState.Discovering => "Checking for changes",
                TransferJobState.Attention => job.Error ?? "Needs attention",
                _ => job.Error ?? job.State.ToString()
            };
            var actions = AddBackupJobRow(job.Plan.Source.Path, target, false, status, job.State == TransferJobState.Attention);
            if (job.State is TransferJobState.Paused or TransferJobState.Attention)
            {
                var resume = SourceImportDialog.ActionButton("Resume backup");
                resume.IsEnabled = _viewModel.Preview is null;
                resume.Click += async (_, _) => await ControlCloudJobAsync(() => _controller.ResumeCloudTransferAsync(id, ConnectorToken));
                actions.Children.Add(resume);
            }
            var stop = BackupJobMenu(actions, job.Plan.Source.Path, "Stop backup…");
            stop.Click += async (_, _) => await ControlCloudJobAsync(async () =>
            {
                if (await ConfirmConnectorAsync("Stop this folder backup?", SourceImportDialog.Text("Files already copied stay in your cloud account and on this PC."), "Stop backup"))
                    await _controller.CancelCloudTransferAsync(id);
            });
        }
        UpdateFolderCardLayouts();
    }

    private MenuFlyoutItem BackupJobMenu(StackPanel actions, string path, string command)
    {
        var stop = new MenuFlyoutItem { IsEnabled = _viewModel.Preview is null, Text = command, Icon = new FontIcon { Glyph = "\uE711" } };
        var menu = new MenuFlyout();
        menu.Items.Add(stop);
        FluentIconMotion.Attach(menu);
        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu, MinHeight = 34, MinWidth = 36,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleButtonStyle"]
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "More options for " + path);
        ToolTipService.SetToolTip(button, "More options");
        actions.Children.Add(button);
        return stop;
    }

    private StackPanel AddBackupJobRow(string path, TransferLocation target, bool twoWay, string status, bool warning)
    {
        var provider = Manager.Snapshot.Installed.GetValueOrDefault(target.Provider)?.Current.Manifest;
        var account = provider is null ? null : _controller.ServiceAccounts(provider).FirstOrDefault(a => a.Id == target.AccountId).Name;
        var cloud = string.IsNullOrEmpty(account) || account == target.DisplayName ? target.DisplayName : $"{account} · {target.DisplayName}";
        if (target.Path.Trim('/').Length > 0) cloud += "/" + target.Path.Trim('/');
        var title = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var details = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        var state = SourceImportDialog.Text($"{(twoWay ? "Two-way sync" : "One-way backup")} · {status}", true);
        if (warning)
        {
            state.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletAttentionTextStyle"];
            state.FontSize = 14;
        }
        details.Children.Add(state);
        var route = CreateFolderLocation($"{path}  {(twoWay ? "↔" : "→")}  {cloud}");
        route.TextWrapping = TextWrapping.Wrap;
        details.Children.Add(route);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var card = new CommunityToolkit.WinUI.Controls.SettingsCard
        {
            Style = (Style)RootGrid.Resources["BackupListRow"],
            Header = CreateFolderTitle(title.Length == 0 ? path : title),
            HeaderIcon = FluentIcons.Create(twoWay ? "sync" : "upload", 32),
            Description = details, Content = actions, Padding = new Thickness(16, 12, 16, 12)
        };
        card.Resources["SettingsCardWrapThreshold"] = 0d;
        ScheduledBackups.Children.Add(card);
        return actions;
    }

    private long _renderedAccountsVersion = -1;
    private void RefreshAccountChoices()
    {
        if (_viewModel.Preview is not null || _closed) return;
        var version = _controller.AccountsVersion;
        if (version == _renderedAccountsVersion) return;
        var manifest = Manager.Snapshot.Installed.GetValueOrDefault("b2")?.Current.Manifest;
        var accounts = manifest is not null ? _controller.ServiceAccounts(manifest) : [];
        var profiles = _controller.BackupProfiles.Where(p => p.Settings.IsConfigured)
            .Select(p => new BackupChoice(p, _controller.AccountLabel("b2", p.BackupAccountId, p.Settings.BucketName))).ToArray();
        _renderedAccountsVersion = version;
        var stamp = System.Text.Json.JsonSerializer.Serialize(new
        {
            accounts = accounts.Select(a => new { a.Id, a.Name }),
            profiles = profiles.Select(p => new { p.Profile.BackupAccountId, p.Label }),
            preferred = _controller.DefaultAccount("b2")
        });
        if (_accountsRevision == stamp) return;
        _accountsRevision = stamp;
        _backupPresentationRevision = "";
        _bindingAccounts = true;
        try
        {
            if (_selectedBackup is not null && !profiles.Any(p => p.Profile == _selectedBackup)) _selectedBackup = null;
            if (profiles.Length > 0 && !profiles.Any(p => p.Profile == BackupController)) _selectedBackup = profiles[0].Profile;
            FileAccountPicker.DisplayMemberPath = nameof(BackupChoice.Label);
            foreach (var picker in new[] { BackupAccountPicker, FileAccountPicker })
            {
                picker.ItemsSource = profiles;
                picker.SelectedItem = profiles.FirstOrDefault(p => p.Profile == BackupController);
                picker.Visibility = profiles.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            B2AccountsPanel.Visibility = accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            B2AccountsList.Children.Clear();
            foreach (var account in accounts)
            {
                var profile = _controller.FindBackupProfile(account.Id);
                B2AccountsList.Children.Add(AccountManagementRow.Create(_controller, "b2", account.Id, account.Name,
                    RefreshAccountChoices, e => ShowError(e), () => EditB2Profile(profile, profile is null ? account.Id : null), allowForget: profile is null));
            }
        }
        finally { _bindingAccounts = false; }
    }

    private void EditB2Profile(ClientController? profile, string? transferAccount = null)
    {
        if (_busy || _importInProgress || _backupJobs.Count > 0) return;
        _editingBackup = profile;
        _editingTransferAccount = transferAccount;
        _newBackup = null;
        if (profile is null)
        {
            var defaultPath = BuildInfo.DefaultRootPath;
            var path = defaultPath;
            for (int i = 2; Directory.Exists(path) || _controller.BackupProfiles.Any(p => p.Settings.IsConfigured &&
                p.Settings.RootPath.Equals(path, StringComparison.OrdinalIgnoreCase)); i++) path = defaultPath + " (" + i + ")";
            _newBackup = new AppSettings
            {
                RootPath = path,
                BucketName = transferAccount is null ? "" : _controller.SavedB2BucketName(transferAccount)
            };
        }
        ApplicationKeyBox.Password = "";
        LoadSettings(reloadAccount: true);
        Refresh();
        UseBackupFolder.IsChecked = transferAccount is null;
        (UseBackupFolder.IsChecked == true ? BucketNameBox : KeyIdBox).Focus(FocusState.Programmatic);
    }

    private void UseBackupFolder_Changed(object sender, RoutedEventArgs args)
    {
        if (BackupLocationSection is null || BucketNameBox is null) return;
        var sync = UseBackupFolder.IsChecked == true;
        BucketNameBox.Header = sync ? "Bucket name" : "Bucket name (optional)";
        BucketNameBox.PlaceholderText = sync ? "Your private B2 bucket" : "Choose a bucket later";
        AccountDescription.Text = !sync
            ? "Choose a default bucket for virtual drives or leave it blank. You can still use other buckets this key can access."
            : EditorSettings.IsConfigured ? "Replace your application key or review connection options." : "Enter your private bucket and application key.";
        BackupLocationSection.Visibility = sync ? Visibility.Visible : Visibility.Collapsed;
        ArrangeSettingsDetailGrid(AccountSectionsGrid);
    }

    private void AddB2Account_Click(object sender, RoutedEventArgs args) => EditB2Profile(null);
    private void BackupAccount_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_bindingAccounts || sender is not ComboBox { SelectedItem: BackupChoice choice }) return;
        _selectedBackup = choice.Profile;
        _bindingAccounts = true;
        try { FileAccountPicker.SelectedItem = BackupAccountPicker.SelectedItem = choice; }
        finally { _bindingAccounts = false; }
        _backupPresentationRevision = _customBackupRevision = _fileScopesRevision = "";
        RefreshBackups(refreshMetadata: true); Refresh();
    }
}
