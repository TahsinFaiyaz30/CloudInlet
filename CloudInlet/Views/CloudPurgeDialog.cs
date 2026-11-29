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
    private readonly StackPanel _editor = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBox _pattern = new() { MaxLength = 4096 };
    private readonly TextBox _sample = new() { Header = "Try a file path", PlaceholderText = "Projects/example/file.txt" };
    private readonly TextBlock _sampleResult = SourceImportDialog.Text("", true);
    private readonly CheckBox _history = new() { Content = "Permanently remove matching previous versions and hide markers" };
    private readonly Button _save = SourceImportDialog.ActionButton("Add rule");
    private CloudPurgeRule? _editing;
    private PurgeRuleKind _ruleKind;
    private ExclusionTarget _target;
    private bool _supportsHistory;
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
        SourceImportDialog.ConfigureLayout(this, 900);
        var content = new StackPanel { Spacing = 16 };
        _interaction.Content = _body;
        content.Children.Add(_interaction); content.Children.Add(_message); content.Children.Add(_progress);
        Content = SourceImportDialog.ScrollContent(content, 660, 820);
        _editor.Children.Add(_pattern); _editor.Children.Add(_sample); _editor.Children.Add(_sampleResult);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var cancel = SourceImportDialog.ActionButton("Cancel edit");
        cancel.Click += (_, _) => CloseEditor();
        _save.Click += (_, _) => SaveEdit();
        controls.Children.Add(_save); controls.Children.Add(cancel); _editor.Children.Add(controls);
        _sample.TextChanged += (_, _) => UpdateExample();
        _pattern.TextChanged += (_, _) => UpdateExample();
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
            Step.Rules => _rules.Count > 0 && _editor.Visibility != Visibility.Visible, Step.Review => _preview?.Count > 0, _ => false });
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
                    _supportsHistory = await _controller.SupportsVersionPurgeAsync(scope, _lifetime.Token);
                    if (_closed) return;
                    _scope = scope; _rules.Clear(); _rules.AddRange(rules); CloseEditor(); _history.IsChecked = false;
                }
                Rules();
            }
            else if (_step == Step.Rules && _scope is not null)
            {
                _progress.Text = "Finding matching cloud files…";
                _preview = await _controller.PreviewPurgeAsync(_scope, _rules.ToArray(), _lifetime.Token, _history.IsChecked == true);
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
        var menu = new MenuFlyout();
        AddAction(menu, "File path", () => BeginEdit(PurgeRuleKind.Exact, ExclusionTarget.Files));
        AddAction(menu, "Folder path", () => BeginEdit(PurgeRuleKind.Exact, ExclusionTarget.Folders));
        AddAction(menu, "File type", () => BeginEdit(PurgeRuleKind.Glob, ExclusionTarget.Files, initial: "**/*.tmp"));
        AddAction(menu, "Name or file pattern", () => BeginEdit(PurgeRuleKind.Glob, ExclusionTarget.Files));
        AddAction(menu, "Folder pattern", () => BeginEdit(PurgeRuleKind.Glob, ExclusionTarget.Folders));
        AddAction(menu, "Regular expression", () => BeginEdit(PurgeRuleKind.Regex, ExclusionTarget.Files));
        menu.Items.Add(new MenuFlyoutSeparator());
        var presets = new MenuFlyoutSubItem { Text = "Suggestions" };
        foreach (var item in RuleSuggestions.All)
        {
            var suggestion = new MenuFlyoutItem { Text = item.Label + "  ·  " + item.Rule.Pattern };
            suggestion.Click += (_, _) => AddRules([CloudPurgeRule.FromGuided(item.Rule)]);
            presets.Items.Add(suggestion);
        }
        menu.Items.Add(presets);
        var import = new MenuFlyout();
        AddAction(import, "Rules for all backup folders", () => Import(null));
        var settings = _controller.Settings;
        foreach (var root in settings.CustomBackups.Select(f => f.SourcePath).Prepend(settings.RootPath).Distinct(StringComparer.OrdinalIgnoreCase))
            if (settings.SelectedExclusions.Any(r => r.Enabled && string.Equals(r.RootPath, root, StringComparison.OrdinalIgnoreCase)) ||
                settings.GuidedExclusions.Any(r => r.Enabled && string.Equals(r.RootPath, root, StringComparison.OrdinalIgnoreCase)))
                AddAction(import, "Include rules from " + root, () => Import(root));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var add = SourceImportDialog.ActionButton("Add rule");
        add.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        add.Flyout = menu; actions.Children.Add(add);
        var load = SourceImportDialog.ActionButton("Import from exclusions"); load.Flyout = import; actions.Children.Add(load);
        _body.Children.Add(actions);
        _body.Children.Add(_editor); _body.Children.Add(_ruleRows);
        if (_supportsHistory) _body.Children.Add(_history);
        RenderRules();
    }

    private void BeginEdit(PurgeRuleKind kind, ExclusionTarget target, CloudPurgeRule? existing = null, string initial = "")
    {
        _editing = existing; _ruleKind = kind; _target = target;
        _pattern.Header = kind switch
        {
            PurgeRuleKind.Exact => target == ExclusionTarget.Folders ? "Folder path" : "File path",
            PurgeRuleKind.Regex => "Regular expression", _ => "Wildcard pattern"
        };
        _save.Content = existing is null ? "Add rule" : "Save changes";
        _editor.Visibility = Visibility.Visible;
        _pattern.Text = existing?.Pattern ?? initial; _sample.Text = "";
        _pattern.Focus(FocusState.Programmatic); Buttons();
    }
    private CloudPurgeRule DraftRule() => new(_ruleKind, _pattern.Text.Trim(), _target, _editing?.RelativeDirectory);
    private void UpdateExample()
    {
        try { _sampleResult.Text = string.IsNullOrWhiteSpace(_sample.Text) ? "" :
            DraftRule().Compile()(_sample.Text.Trim(), false) ? "This file matches." : "This file does not match."; }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException) { _sampleResult.Text = error.Message; }
    }
    private void CloseEditor() { _editor.Visibility = Visibility.Collapsed; _editing = null; _pattern.Text = ""; Buttons(); }
    private void SaveEdit()
    {
        try
        {
            var rule = DraftRule(); rule.Compile();
            var next = _rules.Where(r => r != _editing).Append(rule).Distinct().ToArray();
            _controller.SavePurgeRules(_scope!, next); _rules.Clear(); _rules.AddRange(next);
            CloseEditor(); _message.IsOpen = false; RenderRules();
        }
        catch (Exception error) { ShowError(error); }
    }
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
        if (_rules.Count == 0) _ruleRows.Children.Add(SourceImportDialog.Text("Add a rule or import your backup exclusions to preview matching cloud files.", true));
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
            var edit = SourceImportDialog.ActionButton("Edit");
            AutomationProperties.SetName(edit, "Edit " + label);
            edit.Click += (_, _) => BeginEdit(rule.Kind, rule.Target, rule);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            actions.Children.Add(edit); actions.Children.Add(remove);
            Grid.SetColumn(actions, 1); line.Children.Add(actions); _ruleRows.Children.Add(SourceImportDialog.Surface(line));
        }
        Buttons();
    }
    private void Review()
    {
        StartStep(Step.Review);
        var scan = _preview!;
        _body.Children.Add(SourceImportDialog.Heading($"{scan.Count:N0} matching cloud items · {scan.Bytes:N0} bytes"));
        _body.Children.Add(SourceImportDialog.Text(scan.Location.DisplayName + " · /" + scan.Location.Path.Trim('/'), true));
        if (scan.IncludesVersions) _body.Children.Add(SourceImportDialog.Text("Confirmed versions will be permanently deleted, including matching recovery history.", true));
        if (scan.Count > 0)
            _body.Children.Add(SourceImportDialog.Text("Deletion affects these cloud versions. Other apps that sync this location may reflect those deletions.", true));
        if (scan.Protected > 0)
            _body.Children.Add(SourceImportDialog.Text($"{scan.Protected:N0} additional matches are protected by active CloudInlet folder backups.", true));
        if (scan.Count == 0) { Buttons(); return; }
        var page = scan.Page(_offset);
        var list = new ListView { MaxHeight = 230, ItemsSource = page.Select(e => e.RelativePath + (e.IsFolder ? "/" : "") +
                (scan.IncludesVersions ? $"  ·  {e.VersionLabel}  ·  {e.Version}" : "")).ToArray(),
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
