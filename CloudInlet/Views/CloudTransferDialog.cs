using CloudInlet.Connectors;
using CloudInlet.Application;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

internal sealed record CloudTransferDraft(CloudLocationSelection? Source, CloudLocationSelection? Destination,
    int Operation, int Conflicts, IReadOnlyList<TransferExclusionRule> Exclusions,
    string? EditingSide = null, CloudLocationSelection? PendingLocation = null);

/// <summary>Independent source and destination selection, followed by an explicit transfer review.</summary>
internal sealed class CloudTransferDialog : ContentDialog
{
    private readonly ClientController _controller;
    private readonly nint _owner;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StackPanel _body = new() { Spacing = 20 };
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _sourceSummary = new() { Spacing = 12 }, _destinationSummary = new() { Spacing = 12 };
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = true, Visibility = Visibility.Collapsed };
    private readonly ComboBox _operation = new() { Header = "Action", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
    private readonly ComboBox _conflicts = new() { Header = "If the destination file exists", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
    private readonly TransferExclusionEditor _exclusions;
    private readonly CloudLocationPicker _source, _destination;
    private readonly Grid _locations;
    private readonly Border _options;
    private readonly TransferLocation? _fixedSource, _fixedDestination;
    private readonly CloudTransferDraft? _draft;
    private CloudLocationSelection? _selectedSource, _selectedDestination;
    private CloudLocationPicker? _activePicker;
    private readonly bool _folderBackup;
    private bool _review, _working, _closed, _initialized, _signInPresentation, _disposed;
    private int _pending;
    internal TransferLocation? Source => _selectedSource?.Location;
    internal TransferLocation? Destination => _selectedDestination?.Location;
    private readonly CheckBox _includeDestination = new() { Content = "Include files already inside the destination folder once" };
    private string? _nestedDestination;
    internal bool IncludeDestinationContents => Operation == TransferOperation.Copy && _nestedDestination is not null && _includeDestination.IsChecked == true;
    internal TransferOperation Operation => _operation.SelectedIndex == 1 ? TransferOperation.Move : TransferOperation.Copy;
    internal TransferConflictPolicy Conflicts => (TransferConflictPolicy)Math.Max(0, _conflicts.SelectedIndex);
    internal IReadOnlyList<string> Exclusions => _exclusions.Patterns;
    internal string? RequestedConnectionProvider { get; private set; }

    internal CloudTransferDialog(ClientController controller, nint owner, TransferLocation? source = null,
        TransferLocation? destination = null, CloudTransferDraft? draft = null, bool cloudDestinationOnly = false, bool folderBackup = false)
    {
        _controller = controller; _owner = owner; _fixedSource = source; _fixedDestination = destination;
        _draft = draft; _folderBackup = folderBackup;
        _selectedSource = source is null ? draft?.Source : new(source.Provider, source.AccountId, source);
        _selectedDestination = destination is null ? draft?.Destination : new(destination.Provider, destination.AccountId, destination);
        Title = "Transfer files"; PrimaryButtonText = "Review transfer"; CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.None;
        SourceImportDialog.ConfigureLayout(this, 1000);
        _operation.Items.Add("Copy — keep originals"); _operation.Items.Add("Move — remove verified originals");
        _operation.SelectedIndex = draft?.Operation ?? 0;
        _conflicts.Items.Add("Stop and ask for review"); _conflicts.Items.Add("Skip existing files");
        _conflicts.Items.Add("Replace destination files"); _conflicts.Items.Add("Keep both with a different name");
        _conflicts.SelectedIndex = folderBackup ? (int)TransferConflictPolicy.Replace : draft?.Conflicts ?? 0;
        if (folderBackup) { _operation.SelectedIndex = 0; _operation.IsEnabled = _conflicts.IsEnabled = false; }
        _exclusions = draft is null ? new TransferExclusionEditor(controller.Settings.Exclusions
                .Select(pattern => new TransferExclusionRule(pattern.Trim(),
                    !controller.Settings.DisabledLegacyExclusions.Contains(pattern, StringComparer.OrdinalIgnoreCase))))
            : new TransferExclusionEditor(draft.Exclusions);
        _exclusions.StateChanged += (_, _) => SelectionChanged();
        _source = new CloudLocationPicker(controller, owner, "Source", _lifetime.Token, SelectionChanged, ShowError, RequestConnection,
            () => ConnectorCapabilities.Read | (Operation == TransferOperation.Move ? ConnectorCapabilities.DeleteExactVersion : ConnectorCapabilities.None));
        _destination = new CloudLocationPicker(controller, owner, "Destination", _lifetime.Token, SelectionChanged, ShowError, RequestConnection,
            () => ConnectorCapabilities.Write | ConnectorCapabilities.Verify, cloudDestinationOnly);
        _locations = SourceImportDialog.PairedContent(SourceImportDialog.Surface(_sourceSummary), SourceImportDialog.Surface(_destinationSummary));
        var options = new StackPanel { Spacing = 12 };
        options.Children.Add(SourceImportDialog.Heading("Transfer options"));
        options.Children.Add(SourceImportDialog.PairedContent(_operation, _conflicts));
        _options = SourceImportDialog.Surface(options);
        _scroll = SourceImportDialog.ScrollContent(_body, 660, 940);
        Content = _scroll;
        PrimaryButtonClick += Primary_Click;
        SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (_working || _source.IsWorking || _destination.IsWorking) return;
            _activePicker = null; _review = false; RenderChoices();
        };
        Closed += (_, _) => { _closed = true; _lifetime.Cancel(); DisposeWhenIdle(); };
        Loaded += async (_, _) => { if (!_signInPresentation) await InitializeLocationsAsync(); };
        RenderChoices();
    }

    internal CloudTransferDraft CaptureDraft() => new(_selectedSource, _selectedDestination,
        _operation.SelectedIndex, _conflicts.SelectedIndex, _exclusions.Rules,
        _activePicker is null ? null : _activePicker == _source ? "source" : "destination", _activePicker?.Selection);

    private void RenderChoices()
    {
        Title = _folderBackup ? "Back up a folder" : "Transfer files"; PrimaryButtonText = _folderBackup ? "Review backup" : "Review transfer"; SecondaryButtonText = "";
        _body.Children.Clear();
        _body.Children.Add(SourceImportDialog.Text(_folderBackup
            ? "Choose a dedicated cloud folder. New and changed files are copied there automatically. Files you delete locally stay in this backup."
            : "Choose a source and destination. Review your choices before starting.", true));
        _body.Children.Add(_error); _body.Children.Add(_locations); _body.Children.Add(_options); _body.Children.Add(_exclusions);
        RenderLocationSummary(_sourceSummary, Source, false);
        RenderLocationSummary(_destinationSummary, Destination, true);
        var missing = new[] { _selectedSource?.Provider, _selectedDestination?.Provider }.OfType<string>().Distinct()
            .Where(id => id != "local" && _controller.Connectors.Issue(id) is not null).ToArray();
        if (missing.Length > 0)
        {
            var install = SourceImportDialog.ActionButton("Install required connectors");
            install.Click += (_, _) => RequestConnection("install:" + missing[0]);
            var recovery = new StackPanel { Spacing = 10 };
            recovery.Children.Add(ConnectorPresentation.Line("apps", "Connectors needed", "Your selections will be kept while you review the required packages."));
            recovery.Children.Add(install);
            _body.Children.Insert(2, SourceImportDialog.Surface(recovery));
        }
        _scroll.ChangeView(null, 0, null, true);
        SelectionChanged();
    }

    private void RenderLocationSummary(StackPanel summary, TransferLocation? location, bool destination)
    {
        var name = destination ? "destination" : "source";
        summary.Children.Clear();
        summary.Children.Add(SourceImportDialog.Heading(destination ? "Destination" : "Source"));
        if (location is not null)
        {
            summary.Children.Add(SourceImportDialog.Text(location.DisplayName));
            summary.Children.Add(SourceImportDialog.Text(location.Path.Length == 0 ? "Root folder" : location.Path, true));
        }
        else if ((destination ? _selectedDestination : _selectedSource) is { } selected)
            summary.Children.Add(SourceImportDialog.Text((_controller.Connectors.Snapshot.Installed.GetValueOrDefault(selected.Provider)?.Current.Manifest.Name ??
                selected.Provider) + " · Choose a location"));
        else summary.Children.Add(SourceImportDialog.Text(destination ? "Where your files will go." : "Where your files come from.", true));
        if ((destination ? _fixedDestination : _fixedSource) is not null) return;
        var choose = SourceImportDialog.ActionButton((location is null ? "Choose " : "Change ") + name);
        choose.Click += async (_, _) => await OpenPickerAsync(destination);
        summary.Children.Add(choose);
    }

    private async Task OpenPickerAsync(bool destination, CloudLocationSelection? pending = null)
    {
        if (_closed || _working || _source.IsWorking || _destination.IsWorking) return;
        _activePicker = destination ? _destination : _source;
        var name = destination ? "destination" : "source";
        Title = "Choose " + name; PrimaryButtonText = "Use " + name; SecondaryButtonText = "Back";
        _error.IsOpen = false; _error.Visibility = Visibility.Collapsed;
        _body.Children.Clear();
        _body.Children.Add(SourceImportDialog.Text("Search your services and accounts, then choose a folder.", true));
        _body.Children.Add(_error); _body.Children.Add(_activePicker.Surface);
        _scroll.ChangeView(null, 0, null, true);
        _working = true; _pending++; SelectionChanged();
        try
        {
            await _activePicker.InitializeAsync(null, pending ?? (destination ? _selectedDestination : _selectedSource));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowError(error); }
        finally { _working = false; _pending--; DisposeWhenIdle(); SelectionChanged(); }
    }

    private async Task InitializeLocationsAsync()
    {
        if (_closed || _initialized || _working) return;
        _initialized = true;
        if (_draft?.EditingSide is { } side)
            await OpenPickerAsync(side == "destination", _draft.PendingLocation);
        SelectionChanged();
    }

    private void RequestConnection(string provider)
    {
        if (_closed || _working || _source.IsWorking || _destination.IsWorking) return;
        if (_exclusions.IsEditing) { ShowError(new InvalidOperationException("Save or cancel the exclusion you are editing before opening a connection page.")); return; }
        RequestedConnectionProvider = provider;
        Hide();
    }

    private void SelectionChanged()
    {
        if (_closed || _source is null || _destination is null || _exclusions is null) return;
        var idle = !_working && !_source.IsWorking && !_destination.IsWorking;
        IsSecondaryButtonEnabled = idle;
        IsPrimaryButtonEnabled = idle && (_activePicker is not null ? _activePicker.CanChooseService :
            !_exclusions.IsEditing && Source is not null && Destination is not null);
    }
    private void ShowError(Exception error)
    { if (_closed) return; _error.Message = error.Message; _error.Visibility = Visibility.Visible; _error.IsOpen = true; }
    private void DisposeWhenIdle()
    {
        if (!_closed || _pending != 0 || _disposed) return;
        _disposed = true; _source.Dispose(); _destination.Dispose(); _lifetime.Dispose();
    }
    private async void Primary_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_working || _source.IsWorking || _destination.IsWorking)
        { args.Cancel = true; return; }
        if (_activePicker is not null)
        {
            args.Cancel = true;
            if (!_activePicker.CanChooseService) return;
            if (_activePicker == _source) _selectedSource = _activePicker.Selection;
            else _selectedDestination = _activePicker.Selection;
            _activePicker = null;
            RenderChoices();
            return;
        }
        if (_exclusions.IsEditing || Source is null || Destination is null) { args.Cancel = true; return; }
        if (_review) return;
        args.Cancel = true;
        _working = true; _pending++; SelectionChanged();
        try
        {
            _includeDestination.IsChecked = false;
            _nestedDestination = await _controller.ReviewTransferPlanAsync(new(Guid.NewGuid().ToString("N"), Source, Destination,
                Operation, Conflicts, Exclusions, DateTimeOffset.UtcNow) { IsFolderBackup = _folderBackup }, _lifetime.Token);
            if (!_closed) RenderReview();
        }
        catch (Exception error) { ShowError(error); }
        finally { _working = false; _pending--; DisposeWhenIdle(); SelectionChanged(); }
    }
    private void RenderReview()
    {
        if (Source is null || Destination is null) return;
        _review = true; Title = _folderBackup ? "Review folder backup" : "Review transfer"; PrimaryButtonText = _folderBackup ? "Start folder backup" : "Start " + Operation.ToString().ToLowerInvariant(); SecondaryButtonText = "Back";
        _body.Children.Clear();
        _body.Children.Add(SourceImportDialog.PairedContent(
            SourceImportDialog.PathCard("Source", Source.DisplayName, Source.Path.Length == 0 ? "Root folder" : Source.Path),
            SourceImportDialog.PathCard("Destination", Destination.DisplayName, Destination.Path.Length == 0 ? "Root folder" : Destination.Path)));
        _body.Children.Add(SourceImportDialog.Text(Operation == TransferOperation.Move
            ? "Each destination is verified before CloudInlet deletes the exact, unchanged source file. Changed files stay at the source and need review."
            : "CloudInlet verifies each destination copy. Original source files stay in the selected folder.", true));
        if (_nestedDestination is not null)
        {
            if (Operation == TransferOperation.Move)
                _body.Children.Add(SourceImportDialog.Text($"Move skips /{_nestedDestination} and everything already inside it.", true));
            else
            {
                _body.Children.Add(SourceImportDialog.Text($"Copy skips /{_nestedDestination} unless you include its existing contents below.", true));
                _body.Children.Add(_includeDestination);
            }
        }
        _body.Children.Add(SourceImportDialog.Text("Conflicts: " + _conflicts.SelectedItem + Environment.NewLine +
            (Exclusions.Count == 0 ? "No exclusions" : "Exclusions: " + string.Join(", ", Exclusions)), true));
        _body.Children.Add(SourceImportDialog.Text(_folderBackup
            ? "CloudInlet checks this folder while the app is running. Matching destination names are replaced. Stopping the backup keeps both copies."
            : "You can pause, resume, or cancel this transfer in Activity.", true));
        _body.Children.Add(_error);
    }
    internal async Task ShowReviewPresentationAsync()
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke")) throw new InvalidOperationException("Cloud transfer presentation requires isolated UI validation.");
        await InitializeLocationsAsync(); RenderReview();
    }
    internal void ShowSignInPresentation(bool advanced = false)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke")) throw new InvalidOperationException("Sign-in presentation requires isolated UI validation.");
        _signInPresentation = true; Title = "Connect OneDrive"; PrimaryButtonText = ""; SecondaryButtonText = "";
        _body.Children.Clear(); _body.Children.Add(new OneDriveConnectionView(_controller, _owner, advanced));
    }
}
