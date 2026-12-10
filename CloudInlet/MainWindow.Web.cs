using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private WebWorkspaceWindow? _workspaceWindow;
    private Task ShowWebSettingsAsync()
    {
        if (_workspaceWindow is not null) { _workspaceWindow.Activate(); return _webSettingsClosed!.Task; }
        var window = _workspaceWindow = new WebWorkspaceWindow(_controller, RootGrid.RequestedTheme, ConnectorToken);
        var closed = _webSettingsClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += async (_, _) =>
        {
            _workspaceWindow = null; _webSettingsClosed = null;
            closed.TrySetResult();
            if (!_closed && window.ShareSelection is { } selection) await ShowExplorerShareAsync(selection);
        };
        window.Activate();
        return closed.Task;
    }
    private TaskCompletionSource? _webSettingsClosed;

    internal async Task ShowExplorerShareAsync(string[] paths)
    {
        if (_closed) return;
        ShowWindow();
        try
        {
            await InitialNavigationReady;
            if (_controller.Web.Load() is not { SetupComplete: true })
            {
                await ShowWebSettingsAsync();
                if (_closed || _controller.Web.Load() is not { SetupComplete: true }) return;
            }
            using var share = new ExplorerShareDialog(_controller, paths, ConnectorToken)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
            await ShowModalAsync(share);
        }
        catch (OperationCanceledException) when (ConnectorToken.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) ShowWarning("Share with CloudInlet", error.GetBaseException().Message); }
    }

    internal async Task OpenBackupWebAsync(ClientController profile, ActivityActionTarget? item = null)
    {
        if (_closed || _viewModel.Preview is not null) return;
        try
        {
            if (_controller.Web.Load() is not { SetupComplete: true })
            {
                ShowWindow();
                await ShowWebSettingsAsync();
                if (_closed || _controller.Web.Load() is not { SetupComplete: true }) return;
            }
            var uri = await profile.OpenBackupWebAsync(item, ConnectorToken);
            if (!_closed && !await global::Windows.System.Launcher.LaunchUriAsync(uri))
                throw new IOException("Windows could not open CloudInlet Web.");
        }
        catch (OperationCanceledException) when (ConnectorToken.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) { ShowWindow(); ShowWarning("CloudInlet Web", error.GetBaseException().Message); } }
    }

    private async void OpenBackupWeb_Click(object sender, RoutedEventArgs args) =>
        await OpenBackupWebAsync(BackupController);

    internal async Task OpenActivityWebAsync(ActivityActionTarget item)
    {
        var profile = _controller.ConnectorRootFor(item.Location) is null ? AccountForLocation(item.Location) : _controller;
        if (profile is not null) await OpenBackupWebAsync(profile, item);
        else { ShowWindow(); ShowWarning("CloudInlet Web", "This backup account is no longer connected."); }
    }

    private async void ActivityOpenWeb_Click(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: IActivityActionRow row } && row.Actions.Target is { } target)
            await OpenActivityWebAsync(target);
    }

    private ActivityActionTarget FileToolsTarget()
    {
        var settings = BackupController.Settings;
        var name = SelectedBackupName;
        var folder = name is null ? null : settings.CustomBackups.Single(f => f.Name == name);
        var path = string.IsNullOrWhiteSpace(FilePathBox.Text) ? "" : Core.Sync.PathRules.ValidateRelative(SelectedFilePath());
        return new(new(folder?.SourcePath ?? settings.RootPath, name, path, settings.BucketId, folder?.Prefix ?? settings.Prefix),
            path.Length == 0, true);
    }

    private async void RevealSelectedFile_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try
        {
            var profile = BackupController;
            var target = FileToolsTarget();
            var local = await Windows.ActivityRowNavigation.ResolveFolderAsync(target, profile.Settings);
            if (!_closed && AccountForLocation(target.Location) == profile) Windows.SystemIntegration.Reveal(local);
        }
        catch (Exception error) { ShowError(error); }
    }
    private async void SelectedFileWeb_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try { await OpenActivityWebAsync(FileToolsTarget()); }
        catch (Exception error) { ShowError(error); }
    }

    private async void WebWorkspace_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            await ShowWebSettingsAsync();
        }
        catch (OperationCanceledException) when (ConnectorToken.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) ShowWarning("CloudInlet Web", error.GetBaseException().Message); }
    }
}
