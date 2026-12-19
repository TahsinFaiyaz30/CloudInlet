using System.Collections.ObjectModel;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

public sealed partial class BatchProgressView : UserControl
{
    private const int PageSize = 30;
    private static readonly BatchItemState?[] States =
        [BatchItemState.Active, null, BatchItemState.Queued, BatchItemState.Completed, BatchItemState.Failed, BatchItemState.Stopped];
    private readonly ObservableCollection<FileRow> _rows = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CloudBatchDetails? _details;
    private CloudOperationControl? _control;
    private int _offset, _request;
    private long _revision = -1;
    private string _phase = "";
    private bool _reading;

    public BatchProgressView()
    {
        InitializeComponent();
        Results.ItemsSource = _rows;
        _timer.Tick += (_, _) => RefreshPage();
        Loaded += (_, _) => { _timer.Start(); RefreshPage(); };
        Unloaded += (_, _) => { _timer.Stop(); _request++; };
    }

    internal static async Task ShowAsync(FrameworkElement source, TransferItem item, string? validationCapture = null)
    {
        if (source.XamlRoot is not { } root || item.Transfer.Details is not { } details) return;
        var view = new BatchProgressView
        {
            _details = details, _control = item.Transfer.Control,
            Height = Math.Clamp(root.Size.Height - 200, 200, 460),
            Width = Math.Clamp(root.Size.Width - 108, 240, 456)
        };
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = source.ActualTheme, Content = view,
            Title = item.Transfer.OperationLabel ?? "Transfer files", CloseButtonText = "Done"
        };
        try
        {
            var shown = dialog.ShowAsync();
            if (validationCapture is not null)
            {
                try
                {
                    await Task.Delay(450);
                    if (view.Results.Items.Count != 3 || view._rows.Any(row => !row.Status.Contains("Copying")))
                        throw new InvalidOperationException("The active files and their provider progress must be visible.");
                    await UiSmokeCapture.SaveAsync(dialog, validationCapture);
                    view.Filter.SelectedIndex = 2;
                    await Task.Delay(400);
                    if (view.Results.Items.Count != PageSize || !view.Next.IsEnabled)
                        throw new InvalidOperationException("The pending files must use bounded pages.");
                    view.Query.Text = "2210.dat";
                    await Task.Delay(400);
                    if (view.Results.Items.Count != 1 || !view._rows.Single().Path.EndsWith("2210.dat"))
                        throw new InvalidOperationException("Search did not reach the end of the queue.");
                }
                finally { dialog.Hide(); }
            }
            await shown;
        }
        catch (System.Runtime.InteropServices.COMException) when (!source.IsLoaded || source.XamlRoot != root) { }
    }

    private void QueryChanged(object sender, TextChangedEventArgs args)
    {
        if (_details is null) return;
        if (Query.Text.Length > 0 && Filter.SelectedIndex == 0) Filter.SelectedIndex = 1;
        ChangePage(0);
    }
    private void FilterChanged(object sender, SelectionChangedEventArgs args) => ChangePage(0);
    private void NextClick(object sender, RoutedEventArgs args) => ChangePage(_offset + PageSize);
    private void PreviousClick(object sender, RoutedEventArgs args) => ChangePage(Math.Max(0, _offset - PageSize));

    private void ChangePage(int offset)
    {
        _offset = offset;
        _request++;
        _revision = -1;
        if (_details is not null && IsLoaded) RefreshPage();
    }

    private async void RefreshPage()
    {
        if (_reading || _details is not { } details || Filter.SelectedIndex < 0) return;
        var phase = _control switch
        {
            { IsClosed: true } => "Finished",
            { IsStopping: true } => "Stopping",
            { IsPausing: true } => "Pausing",
            { IsPaused: true } => "Paused",
            _ => ""
        };
        var revision = details.Revision;
        if (_revision == revision && phase == _phase) return;
        var state = States[Filter.SelectedIndex];
        var text = Query.Text;
        var offset = _offset;
        var request = _request;
        _reading = true;
        BatchPage page;
        try { page = await Task.Run(() => details.Read(text, state, offset, PageSize)); }
        finally { _reading = false; }
        if (request != _request || !IsLoaded) return;
        _offset = page.Offset;
        _phase = phase;
        _revision = revision;
        var finished = page.Completed + page.Failed + page.Stopped == details.Count;
        if (finished && _control is not { IsClosed: false } && state == BatchItemState.Active)
        {
            Filter.SelectedIndex = page.Failed > 0 ? 4 : 1;
            return;
        }
        Summary.Text = $"{page.Completed:N0} of {details.Count:N0} completed" +
            (page.Failed > 0 ? $" · {page.Failed:N0} failed" : "") +
            (page.Stopped > 0 ? $" · {page.Stopped:N0} stopped" : "") +
            (phase.Length > 0 && !finished ? $" · {phase}" : page.Active > 0 ? $" · {page.Active} active" : "");
        Overall.Maximum = details.Count;
        Overall.Value = page.Completed;
        Empty.Text = page.Matches > 0 ? "" : text.Length > 0 ? "No matches in this view" :
            state == BatchItemState.Active ? "No files in progress" : "No files in this view";
        while (_rows.Count > page.Rows.Length) _rows.RemoveAt(_rows.Count - 1);
        for (var i = 0; i < page.Rows.Length; i++)
        {
            var row = new FileRow(page.Rows[i], phase);
            if (_rows.Count == i) _rows.Add(row);
            else if (_rows[i] != row) _rows[i] = row;
        }
        RangeLabel.Text = page.Matches == 0 ? "" : $"{_offset + 1:N0}–{_offset + page.Rows.Length:N0} of {page.Matches:N0}";
        Previous.IsEnabled = _offset > 0;
        Next.IsEnabled = _offset + page.Rows.Length < page.Matches;
        Previous.Visibility = Next.Visibility = page.Matches > PageSize ? Visibility.Visible : Visibility.Collapsed;
    }

    public sealed record FileRow(BatchItem Item, string Phase)
    {
        public string Path => Item.Path.TrimEnd('/');
        public string Name => System.IO.Path.GetFileName(Path);
        public string ParentPath => System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/') ?? "";
        public Visibility PathVisibility => Path.Contains('/') ? Visibility.Visible : Visibility.Collapsed;
        public string Glyph => Item.State switch
        {
            BatchItemState.Completed => "\uE73E", BatchItemState.Failed => "\uE7BA",
            BatchItemState.Stopped => "\uE711", _ => Item.Folder ? "\uE8B7" : "\uE8A5"
        };
        public string Status => Item.State != BatchItemState.Active ? Item.Stage :
            (Phase.Length > 0 ? Phase : Item.Stage) + (Item.Progress is { TotalBytes: > 0 } p ?
                $" · {ClientViewModel.FormatSize(p.BytesCopied)} of {ClientViewModel.FormatSize(p.TotalBytes.Value)}" : "");
    }
}
