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
            ShowInfo("Folder backup started.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }

    private async void AddConnectorSync_Click(object sender, RoutedEventArgs args)
    {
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
            ShowInfo("Windows sync started.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }

    private void RenderScheduledBackups(IReadOnlyList<TransferJobSnapshot> jobs)
    {
        var backups = jobs.Where(j => j.Plan.IsFolderBackup).ToArray();
        var revision = string.Join("|", backups.Select(j => j.Plan.Id + ":" + j.State)) + ":" + _controller.AccountsVersion + ":" + string.Join("|", _controller.ConnectorRoots.Select(p => p.Id + p.Stopping));
        if (revision == _scheduledBackupRevision) return;
        _scheduledBackupRevision = revision;
        ScheduledBackups.Children.Clear();
        foreach (var root in _controller.ConnectorRoots)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(SourceImportDialog.Heading(root.Location.DisplayName));
            panel.Children.Add(SourceImportDialog.Text(root.Path + " ↔ " + root.Location.Path));
            var stop = SourceImportDialog.ActionButton(root.Stopping ? "Retry stop" : "Stop Windows sync");
            stop.Click += async (_, _) =>
            {
                try
                {
                    var review = new ContentDialog { Title = "Stop Windows sync?", Content = "CloudInlet will download remaining online-only files before disconnecting " + root.Path + ".", PrimaryButtonText = "Stop sync", CloseButtonText = "Cancel" };
                    if (await ShowModalAsync(review) == ContentDialogResult.Primary) await _controller.StopConnectorRootAsync(root.Id, ConnectorToken);
                }
                catch (Exception e) { if (!_closed) ShowError(e); }
            };
            panel.Children.Add(stop); ScheduledBackups.Children.Add(panel);
        }
        foreach (var job in backups)
        {
            var id = job.Plan.Id;
            var target = job.Plan.Destination;
            var row = new StackPanel { Spacing = 6 };
            row.Children.Add(SourceImportDialog.Heading(job.Plan.Source.DisplayName));
            var account = Manager.Snapshot.Installed.GetValueOrDefault(target.Provider)?.Current.Manifest;
            var name = account is null ? target.DisplayName : _controller.ServiceAccounts(account).FirstOrDefault(a => a.Id == target.AccountId).Name ?? target.DisplayName;
            row.Children.Add(SourceImportDialog.Text($"{job.Plan.Source.Path} → {name} · {target.DisplayName} /{target.Path.Trim('/')}"));
            row.Children.Add(SourceImportDialog.Text(job.State == TransferJobState.Completed ? "Watching for changes" : job.Error ?? job.State.ToString(), true));
            if (job.State is TransferJobState.Paused or TransferJobState.Attention)
            {
                var resume = SourceImportDialog.ActionButton("Resume backup");
                resume.Click += async (_, _) => await ControlCloudJobAsync(() => _controller.ResumeCloudTransferAsync(id, ConnectorToken));
                row.Children.Add(resume);
            }
            var stop = SourceImportDialog.ActionButton("Stop backup");
            stop.Click += async (_, _) => await ControlCloudJobAsync(async () =>
            {
                if (await ConfirmConnectorAsync("Stop this folder backup?", SourceImportDialog.Text("Files already copied stay in your cloud account and on this PC."), "Stop backup"))
                    await _controller.CancelCloudTransferAsync(id);
            });
            row.Children.Add(stop); ScheduledBackups.Children.Add(SourceImportDialog.Surface(row));
        }
    }

    private long _renderedAccountsVersion = -1;
    private void RefreshAccountChoices()
    {
        if (_viewModel.Preview is not null || _closed) return;
        FileAccountPicker.IsEnabled = BackupAccountPicker.IsEnabled = !_busy && !_importInProgress && _backupJobs.Count == 0;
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
            profiles = profiles.Select(p => p.Profile.BackupAccountId),
            preferred = _controller.DefaultAccount("b2")
        });
        if (_accountsRevision == stamp) return;
        _accountsRevision = stamp;
        _bindingAccounts = true;
        try
        {
            if (_selectedBackup is not null && !profiles.Any(p => p.Profile == _selectedBackup)) _selectedBackup = null;
            if (profiles.Length > 0 && !profiles.Any(p => p.Profile == BackupController)) _selectedBackup = profiles[0].Profile;
            foreach (var picker in new[] { BackupAccountPicker, FileAccountPicker })
            {
                picker.DisplayMemberPath = nameof(BackupChoice.Label);
                picker.ItemsSource = profiles;
                picker.SelectedItem = profiles.FirstOrDefault(p => p.Profile == BackupController);
                picker.Visibility = profiles.Length > 1 || profiles.Length > 0 && picker == BackupAccountPicker ? Visibility.Visible : Visibility.Collapsed;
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
