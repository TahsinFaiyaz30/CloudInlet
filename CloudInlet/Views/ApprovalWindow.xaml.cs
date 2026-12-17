using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Windows;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CloudInlet.Views;

/// <summary>App-wide decisions have their own HWND and can run with the shell hidden.</summary>
public sealed partial class ApprovalWindow : Window
{
    private static readonly Dictionary<string, ApprovalWindow> Open = new();
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MicaWindowFrame _frame;
    private bool _accepted;
    private Action? _keep;

    private ApprovalWindow(string theme, string title, string explanation, string accept, string cancel,
        IReadOnlyList<string>? details)
    {
        InitializeComponent();
        Surface.RequestedTheme = theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", BuildInfo.IconFileName);
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        Heading.Text = title;
        Description.Text = explanation;
        Accept.Content = accept;
        Cancel.Content = cancel;
        if (details is { Count: > 0 })
        {
            Items.ItemsSource = details;
            Items.Visibility = Visibility.Visible;
        }
        _frame = new(this, Surface);
        FluentIconMotion.Attach(Surface);
        Closed += (_, _) => _answer.TrySetResult(_accepted);
        Surface.Loaded += (_, _) =>
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var scale = Surface.XamlRoot.RasterizationScale;
            var width = Math.Min((int)((details is null ? 440 : 540) * scale), area.Width - 40);
            var extra = Math.Max(0, new global::Windows.UI.ViewManagement.UISettings().TextScaleFactor - 1);
            var three = _keep is not null;
            var stacked = width / scale < (three ? 504 : 320) * (1 + extra);
            if (three)
            {
                Keep.Visibility = Visibility.Visible;
                if (stacked)
                {
                    Buttons.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetRow(Keep, 1);
                    Grid.SetColumnSpan(Keep, 2);
                }
                else
                {
                    Buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    Grid.SetColumn(Keep, 1);
                    Grid.SetColumn(Cancel, 2);
                }
            }
            if (stacked)
            {
                Grid.SetColumn(Cancel, 0);
                Grid.SetRow(Cancel, three ? 2 : 1);
                Grid.SetColumnSpan(Cancel, 2);
                Grid.SetColumnSpan(Accept, 2);
            }
            else ((Microsoft.UI.Xaml.Controls.Grid)Cancel.Parent).RowSpacing = 0;
            // Fit the actual text and button layout at the current text scale.
            // Only long lists need a scrollable viewport.
            Items.MaxHeight = 256 * (1 + extra);
            Surface.Measure(new global::Windows.Foundation.Size(width / scale, double.PositiveInfinity));
            var height = (int)Math.Ceiling(Surface.DesiredSize.Height * scale);
            // ResizeClient adds the standard frame even when XAML covers it.
            // Allow only for frame pixels Windows actually reserved.
            var frameWidth = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
            var frameHeight = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
            AppWindow.Resize(new(width + frameWidth, Math.Min(height + frameHeight, area.Height - 48)));
            AppWindow.Move(new(area.X + (area.Width - AppWindow.Size.Width) / 2, area.Y + (area.Height - AppWindow.Size.Height) / 2));
            Cancel.Focus(FocusState.Programmatic);
            FluentIconMotion.PlayEntrance(Surface);
        };
    }

    private void Keep_Click(object sender, RoutedEventArgs args)
    {
        _keep?.Invoke();
        _accepted = true;
        Close();
    }

    private void Accept_Click(object sender, RoutedEventArgs args) { _accepted = true; Close(); }
    private void Cancel_Click(object sender, RoutedEventArgs args) => Close();
    private void Cancel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Close();
    }

    private static async Task<bool> AskAsync(string purpose, string theme, string title, string explanation,
        string accept, string cancel, IReadOnlyList<string>? details = null, Action? keep = null)
    {
        if (Open.TryGetValue(purpose, out var current)) { current.Activate(); return false; }
        var prompt = new ApprovalWindow(theme, title, explanation, accept, cancel, details) { _keep = keep };
        Open.Add(purpose, prompt);
        try
        {
            prompt.Activate();
            return await prompt._answer.Task;
        }
        finally { Open.Remove(purpose); }
    }

    internal static void DismissAll()
    {
        foreach (var prompt in Open.Values.ToArray())
            if (!prompt._answer.Task.IsCompleted) prompt.Close();
    }

    internal static async Task ValidateAsync(Window shell, string output, string theme)
    {
        foreach (var kind in new[] { "quit", "review", "local" })
        {
            var task = kind switch
            {
                "quit" => QuitAsync(theme),
                "local" => AskAsync("local", theme, "Keep these items on this PC?", LocalDecisionMessage,
                    "Remove from PC", "Decide later", [@"C:\Users\Alex\CloudInlet\Shares\IT", @"C:\Users\Alex\CloudInlet\Report.pdf"], () => { }),
                _ => AskAsync("review", theme, "Review sync changes",
                    "Check all the paths below. Applying these changes can replace or remove files. Other files can continue syncing while you decide.",
                    "Apply 2 changes", "Decide later", ["Documents", "Project/Report.pdf", "Project/Notes.txt"])
            };
            await Task.Delay(450);
            var window = Open[kind];
            window._frame.Validate(output, "approval", kind);
            if (kind == "quit")
            {
                var top = window.Footer.TransformToVisual(window.Surface).TransformPoint(new global::Windows.Foundation.Point()).Y;
                var bottom = window.Description.TransformToVisual(window.Surface).TransformPoint(
                    new global::Windows.Foundation.Point(0, window.Description.ActualHeight)).Y;
                if (top - bottom is < 12 or > 20)
                    throw new InvalidOperationException("Quit should fit its content with a single padding inset below the message.");
            }
            else if (window.Items.ActualHeight < 40)
                throw new InvalidOperationException("The decision details must have a visible viewport.");
            if (shell.AppWindow.IsVisible || !window.AppWindow.IsVisible || window.Cancel.ActualWidth <= 0 ||
                window.Accept.ActualWidth <= 0 || window.Cancel.FocusState == FocusState.Unfocused)
                throw new InvalidOperationException("Detached decision was not safely focused with the shell hidden.");
            await UiSmokeCapture.SaveAsync(window.Surface, Path.Combine(output, $"{kind}-{theme}.png"));
            window.Close();
            if (await task || shell.AppWindow.IsVisible)
                throw new InvalidOperationException("Closing an app decision must leave it unapproved and the shell hidden.");
        }
    }

    internal static Task<bool> QuitAsync(string theme) => AskAsync("quit", theme, "Quit CloudInlet?",
        "Backups and transfers will stop until you open CloudInlet again.", "Quit CloudInlet", "Keep running");

    private const string LocalDecisionMessage = "These items were removed from cloud storage. Keep stops backup for these paths, including new files inside kept folders. You can resume in Folder backup. Remove moves unchanged copies to Recovery and keeps local edits.";

    internal static async Task ReviewAsync(ClientController controller, Guid? action = null)
    {
        var reviewed = controller.PendingDeletionReviews().Where(r => action is null || r.Review.ActionId == action).ToArray();
        var count = reviewed.Sum(r => r.Review.Versions.Count);
        if (count == 0) return;
        var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var other = new List<string>();
        foreach (var (engine, review) in reviewed)
        {
            var root = engine.RootPath;
            foreach (var entry in review.Versions.Order(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(root, SyncEngine.ReviewPath(entry).Replace('/', '\\'));
                if (review.LocalDeletions.Contains(entry))
                {
                    var folder = entry[(entry.LastIndexOf('\0') + 1)..];
                    local.Add(folder.Length > 0 ? Path.Combine(root, folder.Replace('/', '\\')) : path);
                }
                else other.Add(path);
            }
        }

        var keep = false;
        if (local.Count > 0 && !await AskAsync("review", controller.Settings.Theme,
            local.Count == 1 ? "Keep this item on this PC?" : $"Keep these {local.Count:N0} items on this PC?",
            LocalDecisionMessage, "Remove from PC", "Decide later", local.ToArray(), () => keep = true)) return;

        // An inbound decision must never silently authorize an outbound deletion.
        if (other.Count > 0 && !await AskAsync("review", controller.Settings.Theme, "Review other sync changes",
            "Check these changes separately. They can replace files on this PC or remove items from cloud storage." + (controller.Settings.PermanentlyDeleteCloudHistory ? " Cloud deletions permanently erase version history." : ""),
            other.Count == 1 ? "Apply 1 change" : $"Apply {other.Count:N0} changes", "Decide later", other)) return;
        var pending = controller.PendingDeletionReviews().Where(r => action is null || r.Review.ActionId == action).ToArray();
        if (pending.Length != reviewed.Length || reviewed.Any(item => !pending.Any(current =>
            ReferenceEquals(current.Engine, item.Engine) && current.Review.ActionId == item.Review.ActionId &&
            current.Review.Versions.SetEquals(item.Review.Versions))))
            throw new InvalidOperationException("The pending changes have been updated. Review them again before approving.");
        foreach (var item in reviewed) item.Engine.ApproveDeletions(item.Review, keep && item.Review.LocalDeletions.Count > 0);
    }
}
