using CloudInlet.Core.Transfers;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private IReadOnlyList<TransferJobSnapshot>? _cloudTransferJobsPreview;
    private readonly SemaphoreSlim _transferChoiceQueue = new(1, 1);
    private TaskCompletionSource<bool>? _returnToTransfer;
    private bool CanPauseDisplayedTransfers => _viewModel.Preview is null ? _controller.CanPauseTransfers :
        DisplaySettings.IsConfigured || _viewModel.HasTransferSummary ||
        _cloudTransferJobsPreview?.Any(job => job.State is not (TransferJobState.Completed or TransferJobState.Cancelled)) == true;

    private async void CloudTransfer_Click(object sender, RoutedEventArgs args) => await OpenCloudTransferAsync();
    private async void CloudPurge_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _busy || _viewModel.Preview is not null) return;
        try
        {
            using var dialog = new CloudPurgeDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), _backupUiLifetime.Token)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
            await ShowModalAsync(dialog);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }
    private async Task<string?> OpenCloudTransferAsync(TransferLocation? source = null, TransferLocation? destination = null)
    {
        if (_closed || _busy || _viewModel.Preview is not null) return null;
        try
        {
            var dialog = await PickCloudTransferAsync(source, destination);
            if (dialog?.Source is null || dialog.Destination is null) return null;
            var id = await _controller.StartCloudTransferAsync(dialog.Source, dialog.Destination, dialog.Operation,
                dialog.Conflicts, dialog.Exclusions, _backupUiLifetime.Token, dialog.IncludeDestinationContents);
            ShowInfo("Cloud transfer started. View Activity to pause, resume, or cancel it.");
            ShowActivity();
            return id;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) { if (!_closed) ShowError(error); return null; }
    }

    private async Task<CloudTransferDialog?> PickCloudTransferAsync(TransferLocation? source = null, TransferLocation? destination = null, bool cloudDestinationOnly = false, bool folderBackup = false)
    {
        await _transferChoiceQueue.WaitAsync(_backupUiLifetime.Token);
        try
        {
            CloudTransferDraft? draft = null;
            var origin = CurrentRoute;
            while (!_closed)
            {
                var dialog = new CloudTransferDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), source, destination, draft, cloudDestinationOnly, folderBackup)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
                var result = await ShowModalAsync(dialog);
                if (dialog.RequestedConnectionProvider is not { } provider)
                    return result == ContentDialogResult.Primary && dialog.Source is not null && dialog.Destination is not null ? dialog : null;

                // Keep the original caller alive: backup import/restore workflows
                // must resume their own reviewed operation after connecting.
                draft = dialog.CaptureDraft();
                if (provider.StartsWith("install:", StringComparison.Ordinal))
                {
                    var ids = new[] { provider[8..], draft.Source?.Provider, draft.Destination?.Provider, draft.PendingLocation?.Provider }.OfType<string>().ToArray();
                    if (!await InstallRequiredAsync(ids)) return null;
                    continue;
                }
                _returnToTransfer = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TransferConnectionBanner.Visibility = Visibility.Visible;
                TransferConnectionBanner.IsOpen = true;
                RequestNavigationRoute(ServiceRoute(provider));
                if (provider == "b2" && _controller.BackupProfiles.Any(p => p.Settings.IsConfigured)) EditB2Profile(null);
                var resume = await _returnToTransfer.Task.WaitAsync(_backupUiLifetime.Token);
                _returnToTransfer = null;
                TransferConnectionBanner.IsOpen = false;
                TransferConnectionBanner.Visibility = Visibility.Collapsed;
                if (!resume) return null;
                RequestNavigationRoute(origin);
            }
            return null;
        }
        finally
        {
            _returnToTransfer = null;
            TransferConnectionBanner.IsOpen = false;
            TransferConnectionBanner.Visibility = Visibility.Collapsed;
            _transferChoiceQueue.Release();
        }
    }

    private void ReturnToTransfer_Click(object sender, RoutedEventArgs args) => _returnToTransfer?.TrySetResult(true);
    private void CancelTransferSetup_Click(object sender, RoutedEventArgs args) => _returnToTransfer?.TrySetResult(false);

    private async void CloudJobPause_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: CloudJobItem { IsInteractive: true, IsRunning: true } item })
            await ControlCloudJobAsync(() => _controller.PauseCloudTransferAsync(item.Job.Plan.Id));
    }

    private async void CloudJobResume_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: CloudJobItem { IsInteractive: true, CanResume: true } item })
            await ControlCloudJobAsync(() => _controller.ResumeCloudTransferAsync(item.Job.Plan.Id, _backupUiLifetime.Token));
    }

    private async void CloudJobCancel_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: CloudJobItem { IsInteractive: true } item })
            await ControlCloudJobAsync(() => _controller.CancelCloudTransferAsync(item.Job.Plan.Id));
    }

    private async Task ControlCloudJobAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
    }
}
