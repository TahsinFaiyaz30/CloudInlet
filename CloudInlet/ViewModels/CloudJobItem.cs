using System.ComponentModel;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;

namespace CloudInlet.ViewModels;

public sealed class CloudJobItem(TransferJobSnapshot job, bool interactive) : INotifyPropertyChanged
{
    public TransferJobSnapshot Job { get; private set; } = job;
    public bool IsInteractive { get; private set; } = interactive;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Route => $"{Job.Plan.Source.DisplayName} → {Job.Plan.Destination.DisplayName}";
    public string Location => $"{Folder(Job.Plan.Source.Path)} → {Folder(Job.Plan.Destination.Path)}";
    public string Status => string.Join(" · ", new[]
    {
        Job.Plan.IsFolderBackup ? "Folder backup" : Job.Plan.Operation.ToString(),
        Job.State switch
        {
            TransferJobState.Discovering => "Discovering files",
            TransferJobState.Attention => "Needs attention",
            _ => Job.State.ToString()
        },
        Job.DiscoveryComplete ? $"{Job.CompletedFiles:N0} of {Job.FileCount:N0} files verified" :
            $"{Job.CompletedFiles:N0} verified · {Job.FileCount:N0} discovered",
        Job.SkippedFiles > 0 ? $"{Job.SkippedFiles:N0} skipped" : "",
        Job.QueuedFiles > 0 ? $"{Job.QueuedFiles:N0} queued" : "",
        IsRunning && Job.BytesPerSecond > 0 ? ClientViewModel.FormatSpeed(Job.BytesPerSecond) : ""
    }.Where(part => part.Length > 0));
    public ProgressDisplay Progress => ProgressPresentation.ForCloudJob(Job);
    public Visibility ProgressVisibility => IsRunning || Job.State == TransferJobState.Completed ||
        (Job.DiscoveryComplete && (Job.TotalBytes > 0 || Job.FileCount > 0)) ? Visibility.Visible : Visibility.Collapsed;
    public string BytesSummary => $"{ClientViewModel.FormatSize(Job.TransferredBytes)} transferred · {ClientViewModel.FormatSize(Job.RemainingBytes)} remaining";
    public bool IsRunning => Job.State is TransferJobState.Running or TransferJobState.Discovering;
    public bool CanResume => Job.State is TransferJobState.Paused or TransferJobState.Attention;
    public Visibility PauseVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResumeVisibility => CanResume ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActionsVisibility => IsRunning || CanResume ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorVisibility => string.IsNullOrWhiteSpace(Job.Error) ? Visibility.Collapsed : Visibility.Visible;

    public void Update(TransferJobSnapshot snapshot, bool allowActions)
    {
        if (Job == snapshot && IsInteractive == allowActions) return;
        Job = snapshot;
        IsInteractive = allowActions;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private static string Folder(string path) => path.Length == 0 ? "Root" : path;
}
