using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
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
    private bool _accepted;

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
        ExtendsContentIntoTitleBar = true;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }
        var rounded = 2;
        DwmSetWindowAttribute(WinRT.Interop.WindowNative.GetWindowHandle(this), 33, ref rounded, sizeof(int));
        FluentIconMotion.Attach(Surface);
        Closed += (_, _) => _answer.TrySetResult(_accepted);
        Surface.Loaded += (_, _) =>
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var scale = Surface.XamlRoot.RasterizationScale;
            var width = Math.Min((int)((details is null ? 440 : 540) * scale), area.Width - 40);
            var extra = Math.Max(0, new global::Windows.UI.ViewManagement.UISettings().TextScaleFactor - 1);
            var stacked = width / scale < 320 * (1 + extra);
            if (stacked)
            {
                Grid.SetColumn(Cancel, 0);
                Grid.SetRow(Cancel, 1);
                Grid.SetColumnSpan(Cancel, 2);
                Grid.SetColumnSpan(Accept, 2);
            }
            else ((Microsoft.UI.Xaml.Controls.Grid)Cancel.Parent).RowSpacing = 0;
            // Fit the actual text and button layout at the current text scale.
            // Only long lists need a scrollable viewport.
            Items.MaxHeight = 256 * (1 + extra);
            Surface.Measure(new global::Windows.Foundation.Size(width / scale, double.PositiveInfinity));
            var height = (int)Math.Ceiling(Surface.DesiredSize.Height * scale);
            AppWindow.ResizeClient(new(width, Math.Min(height, area.Height - 48)));
            AppWindow.Move(new(area.X + (area.Width - AppWindow.Size.Width) / 2, area.Y + (area.Height - AppWindow.Size.Height) / 2));
            Cancel.Focus(FocusState.Programmatic);
            FluentIconMotion.PlayEntrance(Surface);
        };
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private void Accept_Click(object sender, RoutedEventArgs args) { _accepted = true; Close(); }
    private void Cancel_Click(object sender, RoutedEventArgs args) => Close();
    private void Cancel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Close();
    }

    private static async Task<bool> AskAsync(string purpose, string theme, string title, string explanation,
        string accept, string cancel, IReadOnlyList<string>? details = null, CancellationToken ct = default)
    {
        if (Open.TryGetValue(purpose, out var current)) { current.Activate(); return false; }
        ct.ThrowIfCancellationRequested();
        var prompt = new ApprovalWindow(theme, title, explanation, accept, cancel, details);
        Open.Add(purpose, prompt);
        try
        {
            using var registration = ct.Register(() => prompt.DispatcherQueue.TryEnqueue(() =>
            {
                if (!prompt._answer.Task.IsCompleted) prompt.Close();
            }));
            prompt.Activate();
            var confirmed = await prompt._answer.Task;
            ct.ThrowIfCancellationRequested();
            return confirmed;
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
        foreach (var kind in new[] { "quit", "review", "pair" })
        {
            var task = kind switch
            {
                "quit" => QuitAsync(theme),
                "pair" => PairAsync(theme, ["Browser · Chrome 136", "Device · Phone · Android",
                    "IP address · 192.0.2.1", "Website · cloudinlet.example", "Requested · 6:43 PM"], default),
                _ => AskAsync("review", theme, "Review sync changes",
                    "Check all the paths below. Applying these changes can replace or remove files. Other files can continue syncing while you decide.",
                    "Apply 2 changes", "Decide later", ["Documents", "Project/Report.pdf", "Project/Notes.txt"])
            };
            await Task.Delay(450);
            var window = Open[kind];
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
                window.AppWindow.Presenter is not OverlappedPresenter { HasTitleBar: false } ||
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

    internal static Task<bool> PairAsync(string theme, IReadOnlyList<string> details, CancellationToken ct) =>
        AskAsync("pair", theme, "Pair this browser?", "Did you just enter your code or scan the QR in the browser below? Pairing gives it access to your workspace.",
            "Confirm pairing", "Cancel", details, ct);

    internal static async Task ReviewAsync(ClientController controller, Guid? action = null)
    {
        var reviewed = controller.PendingDeletionReviews().Where(r => action is null || r.Review.ActionId == action).ToArray();
        var count = reviewed.Sum(r => r.Review.Versions.Count);
        if (count == 0) return;
        var details = new List<string>();
        foreach (var (_, review) in reviewed)
        {
            details.Add(review.Description.Split(Environment.NewLine)[0]);
            details.AddRange(review.Versions.Select(SyncEngine.ReviewPath).Order(StringComparer.OrdinalIgnoreCase));
        }
        if (!await AskAsync("review", controller.Settings.Theme, "Review sync changes",
            "Check all the paths below. Applying these changes can replace or remove files. Other files can continue syncing while you decide.",
            count == 1 ? "Apply 1 change" : $"Apply {count:N0} changes", "Decide later", details)) return;
        var pending = controller.PendingDeletionReviews().Where(r => action is null || r.Review.ActionId == action).ToArray();
        if (pending.Length != reviewed.Length || reviewed.Any(item => !pending.Any(current =>
            ReferenceEquals(current.Engine, item.Engine) && current.Review.ActionId == item.Review.ActionId &&
            current.Review.Versions.SetEquals(item.Review.Versions))))
            throw new InvalidOperationException("The pending changes have been updated. Review them again before approving.");
        foreach (var item in reviewed) item.Engine.ApproveDeletions(item.Review);
    }
}
