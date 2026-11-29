using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

internal sealed class CloudPurgeDialog : ContentDialog, IDisposable
{
    private enum Step { Account, Rules, Review, Result }
    private readonly ClientController _controller;
    private readonly CancellationTokenSource _lifetime;
    private readonly CloudLocationPicker _picker;
    private readonly StackPanel _body = new() { Spacing = 12 };
    private readonly ContentControl _interaction = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly InfoBar _message = new() { IsClosable = false, Severity = InfoBarSeverity.Warning };
    private readonly List<CloudPurgeRule> _rules = [];
    private readonly StackPanel _ruleRows = new() { Spacing = 4 };
    private readonly ComboBox _kind = new() { Header = "Rule type", ItemsSource = new[] { "File path", "Folder path", "File pattern", "Folder pattern", "Regular expression" }, SelectedIndex = 0 };
    private readonly TextBox _pattern = new() { Header = "Path relative to the selected cloud folder", MaxLength = 4096 };
    private readonly TextBlock _progress = SourceImportDialog.Text("", true);
    private TransferLocation? _scope;
    private CloudPurgePreview? _preview;
    private Step _step;
    private long _offset;
    private bool _busy, _closed, _disposed;

    internal CloudPurgeDialog(ClientController controller, nint owner, CancellationToken token)
    {
        _controller = controller;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _picker = new(controller, owner, "Cloud location", _lifetime.Token, Buttons, ShowError, _ => { },
            () => ConnectorCapabilities.None, cloudOnly: true, purge: true);
        Title = "Purge cloud files"; CloseButtonText = "Close"; DefaultButton = ContentDialogButton.Close;
        var content = new StackPanel { Spacing = 12, MaxWidth = 600 };
        _interaction.Content = _body;
        content.Children.Add(_interaction); content.Children.Add(_message); content.Children.Add(_progress);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 480 };
        _kind.SelectionChanged += (_, _) => _pattern.Header = _kind.SelectedIndex switch
        {
            0 or 1 => "Path relative to the selected cloud folder",
            4 => "Regular expression for file paths", _ => "Wildcard pattern (*, ?, **)"
        };
        PrimaryButtonClick += PrimaryClick;
        SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (_busy) return;
            if (_step == Step.Review) Rules(); else ChooseLocation();
        };
        Closed += (_, _) => Dispose();
        ChooseLocation();
    }

    private void StartStep(Step step)
    {
        _step = step; _body.Children.Clear(); _message.IsOpen = false; _progress.Text = "";
        if (step != Step.Review) { _preview?.Dispose(); _preview = null; }
    }
    private void ChooseLocation()
    {
        StartStep(Step.Account); _body.Children.Add(_picker.Surface); Buttons();
    }
    private void Buttons()
    {
        if (_picker is null || _closed) return;
        PrimaryButtonText = _step switch { Step.Account => "Choose rules", Step.Rules => "Preview matches",
            Step.Review when _preview?.Count > 0 => $"Delete {_preview.Count:N0} cloud items", _ => "" };
        SecondaryButtonText = _step is Step.Rules or Step.Review ? "Back" : "";
        IsSecondaryButtonEnabled = !_busy;
        IsPrimaryButtonEnabled = !_busy && (_step switch { Step.Account => !_picker.IsWorking && _picker.Location is not null,
            Step.Rules => _rules.Count > 0 && string.IsNullOrWhiteSpace(_pattern.Text), Step.Review => _preview?.Count > 0, _ => false });
    }
    private void ShowError(Exception e)
    {
        if (_closed) return;
        _message.Message = e.Message; _message.IsOpen = true;
    }
    private async void PrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_busy) return;
        _busy = true; _interaction.IsEnabled = false; Buttons(); _message.IsOpen = false;
        try
        {
            if (_step == Step.Account && _picker.Location is { } scope)
            {
                if (_scope != scope)
                {
                    var rules = _controller.LoadPurgeRules(scope);
                    _scope = scope; _rules.Clear(); _rules.AddRange(rules); _pattern.Text = "";
                }
                Rules();
            }
            else if (_step == Step.Rules && _scope is not null)
            {
                _progress.Text = "Finding matching cloud files…";
                _preview = await _controller.PreviewPurgeAsync(_scope, _rules.ToArray(), _lifetime.Token);
                if (!_closed) { _offset = 0; Review(); }
            }
            else if (_step == Step.Review && _preview is { Count: > 0 } preview)
            {
                _progress.Text = "Removing reviewed cloud items…";
                var progress = new Progress<long>(n => { if (!_closed && _step == Step.Review) _progress.Text = $"Processed {n:N0} of {preview.Count:N0}."; });
                var result = await _controller.PurgeReviewedAsync(preview, progress, _lifetime.Token);
                if (!_closed)
                {
                    StartStep(Step.Result);
                    _body.Children.Add(SourceImportDialog.Heading($"Confirmed removals: {result.Removed:N0}"));
                    if (result.Unconfirmed > 0)
                        _body.Children.Add(SourceImportDialog.Text($"Unconfirmed: {result.Unconfirmed:N0}. {result.FirstIssue} Preview again to check their current state.", true));
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) when (!_closed) { if (_step == Step.Review) Rules(); _progress.Text = ""; ShowError(e); }
        catch (Exception) when (_closed) { }
        finally { _busy = false; if (!_closed) _interaction.IsEnabled = true; Buttons(); DisposeWhenIdle(); }
    }

    private void Rules()
    {
        StartStep(Step.Rules);
        _body.Children.Add(SourceImportDialog.Heading("Matching rules"));
        _body.Children.Add(SourceImportDialog.Text(_scope!.DisplayName + " · /" + _scope.Path.Trim('/'), true));
        var suggestions = new MenuFlyout();
        foreach (var item in RuleSuggestions.All)
            AddAction(suggestions, item.Label + "  ·  " + item.Rule.Pattern, () => AddRules([CloudPurgeRule.FromGuided(item.Rule)]));
        var import = new MenuFlyout();
        AddAction(import, "Rules for all backup folders", () => Import(null));
        var settings = _controller.Settings;
        foreach (var root in settings.CustomBackups.Select(f => f.SourcePath).Prepend(settings.RootPath).Distinct(StringComparer.OrdinalIgnoreCase))
            if (settings.SelectedExclusions.Any(r => r.Enabled && string.Equals(r.RootPath, root, StringComparison.OrdinalIgnoreCase)) ||
                settings.GuidedExclusions.Any(r => r.Enabled && string.Equals(r.RootPath, root, StringComparison.OrdinalIgnoreCase)))
                AddAction(import, "Include rules from " + root, () => Import(root));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var presets = SourceImportDialog.ActionButton("Suggestions"); presets.Flyout = suggestions; actions.Children.Add(presets);
        var load = SourceImportDialog.ActionButton("Import from exclusions"); load.Flyout = import; actions.Children.Add(load);
        _body.Children.Add(actions);
        _body.Children.Add(_kind); _body.Children.Add(_pattern);
        _pattern.TextChanged -= PatternChanged; _pattern.TextChanged += PatternChanged;
        var add = SourceImportDialog.ActionButton("Add rule");
        add.Click += (_, _) =>
        {
            try
            {
                var kind = _kind.SelectedIndex;
                var rule = new CloudPurgeRule(kind switch { 0 or 1 => PurgeRuleKind.Exact, 4 => PurgeRuleKind.Regex, _ => PurgeRuleKind.Glob },
                    _pattern.Text.Trim(), kind is 1 or 3 ? ExclusionTarget.Folders : ExclusionTarget.Files);
                rule.Compile();
                if (AddRules([rule])) _pattern.Text = "";
            }
            catch (Exception error) { ShowError(error); }
        };
        _body.Children.Add(add); _body.Children.Add(_ruleRows); RenderRules();
    }
    private void PatternChanged(object sender, TextChangedEventArgs args) => Buttons();
    private void Import(string? root)
    {
        var rules = CloudPurgeRule.FromExclusions(_controller.Settings, root);
        if (AddRules(rules))
            _progress.Text = rules.Count == 0 ? "No enabled exclusions in this selection." : "Imported patterns apply relative to this cloud location.";
    }
    private static void AddAction(MenuFlyout menu, string label, Action action)
    {
        var item = new MenuFlyoutItem { Text = label }; item.Click += (_, _) => action(); menu.Items.Add(item);
    }
    private bool AddRules(IEnumerable<CloudPurgeRule> additions)
    {
        var next = _rules.Concat(additions).Distinct().ToArray();
        try { _controller.SavePurgeRules(_scope!, next); }
        catch (Exception error) { ShowError(error); return false; }
        _rules.Clear(); _rules.AddRange(next); _message.IsOpen = false; RenderRules();
        return true;
    }
    private void RenderRules()
    {
        _ruleRows.Children.Clear();
        foreach (var rule in _rules)
        {
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var label = rule.RelativeDirectory is { } dir ? dir + "/" + rule.Pattern : rule.Pattern;
            line.Children.Add(SourceImportDialog.Text($"{label}  ·  {rule.Target} ({rule.Kind})"));
            var remove = SourceImportDialog.ActionButton("Remove"); AutomationProperties.SetName(remove, "Remove " + label);
            remove.Click += (_, _) =>
            {
                try { _controller.SavePurgeRules(_scope!, _rules.Where(r => r != rule).ToArray()); _rules.Remove(rule); RenderRules(); }
                catch (Exception error) { ShowError(error); }
            };
            Grid.SetColumn(remove, 1); line.Children.Add(remove); _ruleRows.Children.Add(line);
        }
        Buttons();
    }
    private void Review()
    {
        StartStep(Step.Review);
        var scan = _preview!;
        _body.Children.Add(SourceImportDialog.Heading($"{scan.Count:N0} matching cloud items · {scan.Bytes:N0} bytes"));
        _body.Children.Add(SourceImportDialog.Text(scan.Location.DisplayName + " · /" + scan.Location.Path.Trim('/'), true));
        if (scan.Count > 0)
            _body.Children.Add(SourceImportDialog.Text("Deletion affects these cloud versions. Other apps that sync this location may reflect those deletions.", true));
        if (scan.Protected > 0)
            _body.Children.Add(SourceImportDialog.Text($"{scan.Protected:N0} additional matches are protected by active CloudInlet folder backups.", true));
        if (scan.Count == 0) { Buttons(); return; }
        var page = scan.Page(_offset);
        var list = new ListView { MaxHeight = 230, ItemsSource = page.Select(e => e.RelativePath + (e.IsFolder ? "/" : "")).ToArray(),
            SelectionMode = ListViewSelectionMode.None };
        AutomationProperties.SetName(list, "Cloud items to delete"); _body.Children.Add(list);
        if (scan.Count > page.Count)
        {
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var previous = SourceImportDialog.ActionButton("Previous"); previous.IsEnabled = _offset > 0;
            previous.Click += (_, _) => { _offset = Math.Max(0, _offset - 50); Review(); };
            var next = SourceImportDialog.ActionButton("Next"); next.IsEnabled = _offset + page.Count < scan.Count;
            next.Click += (_, _) => { _offset += page.Count; Review(); };
            controls.Children.Add(previous); controls.Children.Add(SourceImportDialog.Text($"{_offset + 1:N0}–{_offset + page.Count:N0}"));
            controls.Children.Add(next); _body.Children.Add(controls);
        }
        Buttons();
    }
    public void Dispose()
    {
        if (!_closed) { _closed = true; _lifetime.Cancel(); _picker.Dispose(); }
        DisposeWhenIdle();
    }
    private void DisposeWhenIdle()
    {
        if (_closed && !_busy && !_disposed) { _disposed = true; _preview?.Dispose(); _lifetime.Dispose(); }
    }
}
