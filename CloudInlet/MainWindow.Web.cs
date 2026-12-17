using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private WebWorkspaceView? _workspaceView;
    private string _webReturnRoute = "overview";
    private string[]? _pendingWebShare;

    private void EnterWebPage()
    {
        if (_workspaceView is not null) return;
        _workspaceView = new WebWorkspaceView(_controller, PickerOwner, ConnectorToken, ShowExplorerShareAsync, () =>
        {
            if (_pendingWebShare is not { } selection) return;
            _pendingWebShare = null;
            DispatcherQueue.TryEnqueue(async () => { if (!_closed && CurrentRoute == "web") await ShowExplorerShareAsync(selection); });
        });
        WebHost.Content = _workspaceView;
        _workspaceView.NavigationChanged += () =>
        {
            if (_closed || _currentPage != "web" || _workspaceView is null) return;
            UpdatePageHeader();
            WebPage.ChangeView(null, 0, null, true);
            FluentIconMotion.PlayEntrance(RootGrid, _workspaceView.Surface);
        };
    }

    private readonly HashSet<ExplorerShareWindow> _shares = [];

    internal Task ShowExplorerShareAsync(string[] paths)
    {
        if (_closed || ConnectorToken.IsCancellationRequested) return Task.CompletedTask;
        var share = _shares.FirstOrDefault(window => window.Matches(paths));
        if (share is null)
        {
            share = new ExplorerShareWindow(_controller, paths, ConnectorToken, StartWebSetup, ShowCloudServices);
            _shares.Add(share);
            share.Closed += (_, _) => _shares.Remove(share);
        }
        share.Activate();
        return Task.CompletedTask;

        // Only the explicit setup button should bring the shell forward.
        void StartWebSetup(string[] selection)
        {
            _pendingWebShare = selection;
            RequestNavigationRoute("web");
            ShowWindow();
        }
    }

    internal void CloseShareWindows()
    {
        foreach (var share in _shares.ToArray()) share.Close();
    }

    internal async Task ValidateShareAsync(string output, string theme)
    {
        if (AppWindow.IsVisible || !Environment.GetCommandLineArgs().Contains("--ui-smoke"))
            throw new InvalidOperationException("Share must start without showing the shell.");
        await _controller.UpdatePreferencesAsync(new() { Theme = theme });
        var file = Path.Combine(output, "Project notes.txt");
        await File.WriteAllTextAsync(file, "Isolated share fixture");
        if (!ExplorerShareSelection.TryDecode(ExplorerShareSelection.Encode([file]), out var selection))
            throw new InvalidOperationException("Could not route the share fixture.");
        foreach (var paths in new[] { selection, Array.Empty<string>() })
        {
            await ShowExplorerShareAsync(paths);
            await ShowExplorerShareAsync(paths);
            var window = _shares.Single();
            await window.ValidateAsync(output, theme, paths.Length == 0);
            if (AppWindow.IsVisible) throw new InvalidOperationException("Sharing exposed the main window.");
            window.Close();
            if (AppWindow.IsVisible || _shares.Count != 0 || _pendingWebShare is not null)
                throw new InvalidOperationException("Dismissed sharing left an open window or pending action.");
        }
    }

    internal async Task OpenBackupWebAsync(ClientController profile, ActivityActionTarget? item = null)
    {
        if (_closed || _viewModel.Preview is not null) return;
        try
        {
            if (!profile.Web.IsConfigured)
            {
                ShowWindow();
                RequestNavigationRoute("web");
                return;
            }
            var uri = profile.BackupWebUri(item);
            if (uri is null)
            {
                ShowWindow();
                RequestNavigationRoute("web");
                return;
            }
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

}
