using System.Runtime.InteropServices;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.ViewModels;
using CloudInlet.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;

namespace CloudInlet.Views;

public sealed partial class TrayWindow : Window
{
    private readonly ClientController _controller;
    private readonly ClientViewModel _viewModel;
    private readonly StatusIconMotion _statusMotion;
    private readonly Action _openSettings;
    private readonly Action _quit;
    private bool _menuOpen;
    private bool _active;
    private bool _opening;
    private bool _busy;
    private bool _closed;
    private int _refreshPending;
    private int _lastHeight;
    private bool _anchorToTop;
    private RectInt32? _trayIconBounds;
    private bool _footerStacked;
    private bool _suppressAutoResize;
    private bool _keepOpenForInspection;
    private int _appliedBorderColor;
    private int _borderApplyResult;
    private readonly NativeFrameProc _nativeFrameProc;
    private readonly nint _frameWindow;
    private readonly bool _frameHookInstalled;
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);
    private AppSettings DisplaySettings => _viewModel.Preview?.Settings ?? _controller.Settings;
    private SyncSnapshot DisplaySnapshot => _viewModel.Preview?.Snapshot ?? _controller.Snapshot;

    public TrayWindow(ClientController controller, Action openSettings, Action quit)
    {
        _controller = controller;
        _openSettings = openSettings;
        _quit = quit;
        InitializeComponent();
        _statusMotion = new(TrayStatusGlyph, TrayPreviousStatusGlyph);
        FluentIconMotion.Attach(TrayRoot);
        FluentIconMotion.Attach(QuickSettingsMenu);
        TrayRoot.ActualThemeChanged += TrayRoot_ActualThemeChanged;
        TrayRoot.KeyDown += (_, args) =>
        {
            if (args.Key != global::Windows.System.VirtualKey.Escape || _menuOpen) return;
            AppWindow.Hide();
            args.Handled = true;
        };
        _viewModel = new ClientViewModel(controller);
        AppWindow.Changed += (_, change) => { if (!_closed && change.DidVisibilityChange) UpdateStatusMotion(); };
        TrayRoot.DataContext = _viewModel;
        TrayRoot.SizeChanged += (_, _) => UpdateFooterLayout();
        TrayPrimaryLabel.SizeChanged += (_, _) => UpdateFooterLayout();
        TrayActivityLabel.SizeChanged += (_, _) => UpdateFooterLayout();
        TrayFooter.SizeChanged += (_, _) =>
        {
            if (!_closed && AppWindow.IsVisible && !_menuOpen && !_suppressAutoResize) ResizeToContent();
        };
        AppWindow.Title = BuildInfo.ProductName + " activity";
        TrayProductName.Text = BuildInfo.ProductName;
        AppWindow.IsShownInSwitchers = false;
        // The tray owns all of its chrome. Make WinUI host the XAML surface
        // across the full window before removing the presenter title bar.
        ExtendsContentIntoTitleBar = true;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(false, false);
        }
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "CloudInlet.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        _frameWindow = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _nativeFrameProc = NativeFrameWindowProc;
        _frameHookInstalled = SetWindowSubclass(_frameWindow, _nativeFrameProc, 0xCB03, 0);
        // Recalculate the native client rectangle after installing its handler.
        // A borderless presenter can otherwise retain a classic non-client
        // strip, which DWMWA_BORDER_COLOR cannot suppress.
        if (_frameHookInstalled)
            SetWindowPos(_frameWindow, 0, 0, 0, 0, 0, 0x0037);
        Activated += (_, args) =>
        {
            ApplyNativeFrame();
            // WinUI can deliver a queued activation notification from initial
            // XAML loading after the native foreground handoff has completed.
            // Current HWND ownership takes precedence over that stale event.
            _active = GetForegroundWindow() == _frameWindow;
            if (args.WindowActivationState == WindowActivationState.Deactivated && !_active && !_opening && !_menuOpen && !_keepOpenForInspection) AppWindow.Hide();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _statusMotion.Dispose();
            _controller.Changed -= Controller_Changed;
            TrayRoot.ActualThemeChanged -= TrayRoot_ActualThemeChanged;
            if (_frameHookInstalled) RemoveWindowSubclass(_frameWindow, _nativeFrameProc, 0xCB03);
        };
        _controller.Changed += Controller_Changed;
        Refresh();
    }

    public void ShowAtTray(bool keepOpenForInspection = false, bool forceActivationForValidation = false, RectInt32? trayIconBounds = null)
    {
        if (_closed) return;
        _keepOpenForInspection = keepOpenForInspection;
        Refresh();
        GetCursorPos(out var cursor);
        if (trayIconBounds is { Width: > 0, Height: > 0 }) _trayIconBounds = trayIconBounds;
        // Keep the icon anchor when returning from a dialog, even if the
        // pointer has since moved into the window. Keyboard opens use it too.
        if (_trayIconBounds is { } bounds)
        {
            cursor.X = bounds.X + bounds.Width / 2;
            cursor.Y = bounds.Y + bounds.Height / 2;
        }
        var area = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest);
        var work = area.WorkArea;
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var monitor = MonitorFromPoint(cursor, 2);
        if (GetDpiForMonitor(monitor, 0, out var monitorDpi, out _) == 0) dpi = monitorDpi;
        var scale = dpi > 0 ? dpi / 96d : 1;
        var margin = (int)Math.Round(12 * scale);
        var width = Math.Min((int)Math.Round(448 * scale), Math.Max(1, work.Width - margin * 2));
        var frameWidth = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        var frameHeight = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        // AppWindow.Size includes the remaining native frame even without a
        // title bar. Measure wrapping against client pixels and retain enough
        // outer height for the full content rather than silently clipping it.
        TrayRoot.Measure(new global::Windows.Foundation.Size(Math.Max(1, width - frameWidth) / scale, double.PositiveInfinity));
        var height = Math.Min((int)Math.Ceiling(Math.Max(1, TrayRoot.DesiredSize.Height) * scale) + frameHeight,
            Math.Max(1, work.Height - margin * 2));
        _lastHeight = height;
        var x = work.X + work.Width - width - margin;
        var y = work.Y + work.Height - height - margin;
        // The notification area may live along any edge and on any monitor.
        // WorkArea excludes the taskbar, so the flyout never covers its icon.
        if (cursor.X < work.X) x = work.X + margin;
        if (cursor.Y < work.Y) y = work.Y + margin;
        var sideTaskbar = cursor.X < work.X || cursor.X >= work.X + work.Width;
        if (sideTaskbar)
            y = cursor.Y - height / 2;
        else if (_trayIconBounds is not null || cursor.Y < work.Y || cursor.Y >= work.Y + work.Height)
            x = cursor.X - width / 2;
        x = Math.Clamp(x, work.X + margin, Math.Max(work.X + margin, work.X + work.Width - width - margin));
        y = Math.Clamp(y, work.Y + margin, Math.Max(work.Y + margin, work.Y + work.Height - height - margin));
        _anchorToTop = cursor.Y < work.Y || (sideTaskbar && cursor.Y < work.Y + work.Height && y <= work.Y + margin);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        var requestActivation = forceActivationForValidation || !Environment.GetCommandLineArgs().Contains("--ui-smoke");
        _opening = true;
        try
        {
            AppWindow.Show(false);
            if (requestActivation)
            {
                // Visibility/topmost placement and WinUI Activate are not a
                // foreground-input handoff from Explorer. Request it once,
                // synchronously while handling the user's tray click.
                Activate();
                SetForegroundWindow(_frameWindow);
                FocusInitialAction();
                // On the first show the XAML content may not be loaded yet.
                // This focuses only an already-foreground window, never
                // retries foreground acquisition or steals later input.
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, FocusInitialAction);
            }
        }
        finally { _opening = false; }
        FluentIconMotion.PlayEntrance(TrayRoot);
    }

    internal FocusState FocusStateForValidation => QuickSettingsButton.FocusState;

    private void FocusInitialAction()
    {
        if (!_closed && AppWindow.IsVisible && GetForegroundWindow() == _frameWindow)
            QuickSettingsButton.Focus(FocusState.Programmatic);
    }

    private void Controller_Changed(object? sender, EventArgs args)
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            if (!_closed && AppWindow.IsVisible) Refresh();
        })) Interlocked.Exchange(ref _refreshPending, 0);
    }

    private void Refresh()
    {
        if (_closed) return;
        _viewModel.Refresh();
        var settings = DisplaySettings;
        var snapshot = DisplaySnapshot;
        TrayActivityHeading.Visibility = TrayActivitySection.Visibility = _viewModel.HasActivity ? Visibility.Visible : Visibility.Collapsed;
        TrayViewActivity.Visibility = _viewModel.HasActivity || _viewModel.HasTransferSummary ? Visibility.Visible : Visibility.Collapsed;
        TrayBucket.Visibility = settings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        TrayStatusDetail.Visibility = (_viewModel.HasStatusDetail && (snapshot.State != ClientState.Syncing || !_viewModel.HasTransferSummary)) || snapshot.State == ClientState.NotConnected
            ? Visibility.Visible : Visibility.Collapsed;
        TrayLastSync.Visibility = _viewModel.HasLastSync ? Visibility.Visible : Visibility.Collapsed;
        TrayTransferPanel.Visibility = _viewModel.IsProgressVisible && !_viewModel.HasTransfers ? Visibility.Visible : Visibility.Collapsed;
        TrayLiveTransfers.Visibility = _viewModel.HasTransfers ? Visibility.Visible : Visibility.Collapsed;
        TrayTransferSpeed.Visibility = _viewModel.HasTransferSpeed && _viewModel.HasTransfers ? Visibility.Visible : Visibility.Collapsed;
        TrayQueueAction.Visibility = _viewModel.HasQueue ? Visibility.Visible : Visibility.Collapsed;
        TrayAdditionalTransfers.Visibility = _viewModel.HasAdditionalTransfers ? Visibility.Visible : Visibility.Collapsed;
        TrayProgress.IsIndeterminate = _viewModel.IsProgressIndeterminate;
        TrayProgressDetail.Visibility = string.IsNullOrEmpty(_viewModel.ProgressLabel) ? Visibility.Collapsed : Visibility.Visible;
        UpdateScrollRegion();
        TrayPrimaryLabel.Text = _viewModel.HasReview ? "Review changes"
            : snapshot.State == ClientState.Attention ? "Open CloudInlet"
            : settings.IsConfigured ? "Open folder" : "Connect account";
        TrayPrimaryGlyph.IconSource = new FontIconSource
        {
            Glyph = snapshot.State == ClientState.Attention ? "\uE7BA" : settings.IsConfigured ? "\uE8B7" : "\uE753",
            FontSize = 16, IsTextScaleFactorEnabled = false
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TrayOpenFolder, TrayPrimaryLabel.Text);
        QuickSyncNow.IsEnabled = settings.IsConfigured && !_busy;
        QuickOpenFolder.IsEnabled = settings.IsConfigured;
        TrayOpenWeb.Visibility = _controller.Web.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        PauseMenu.Visibility = _viewModel.IsTransferPauseActive ? Visibility.Collapsed : Visibility.Visible;
        ResumeMenu.Visibility = _viewModel.IsTransferPauseActive ? Visibility.Visible : Visibility.Collapsed;
        var canPauseTransfers = _viewModel.Preview is null ? _controller.CanPauseTransfers :
            settings.IsConfigured || _viewModel.HasTransferSummary;
        PauseMenu.IsEnabled = ResumeMenu.IsEnabled = canPauseTransfers && !_busy;
        MeteredQuickSetting.IsChecked = settings.PauseOnMetered;
        BatteryQuickSetting.IsChecked = settings.PauseOnBatterySaver;
        MeteredQuickSetting.IsEnabled = BatteryQuickSetting.IsEnabled = !_busy;
        TrayRoot.RequestedTheme = settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ApplyNativeFrame();
        var statusStyle = snapshot.State switch
        {
            ClientState.UpToDate => "TraySuccessIconStyle",
            ClientState.Attention => "TrayCautionIconStyle",
            ClientState.Offline or ClientState.Paused => "TrayNeutralIconStyle",
            _ => "TrayAccentIconStyle"
        };
        TrayStatusGlyph.Style = (Style)TrayRoot.Resources[statusStyle];
        UpdateStatusMotion();
        UpdateFooterLayout();
        if (AppWindow.IsVisible && !_menuOpen) ResizeToContent();
    }

    private void TrayRoot_ActualThemeChanged(FrameworkElement sender, object args) => ApplyNativeFrame();

    private nint NativeFrameWindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        // Leave the proposed rectangle intact: the entire outer window is
        // the client area. Windows retains the compositor backdrop, rounded
        // corners and shadow; only the standard non-client frame is removed.
        // https://learn.microsoft.com/windows/win32/winmsg/wm-nccalcsize
        if (!_closed && message == 0x0083) return 0;
        if (message == 0x0006 && (wParam & 0xffff) == 0) // WM_ACTIVATE / WA_INACTIVE
            DispatcherQueue.TryEnqueue(DismissIfInactive);
        // Desktop accessibility changes arrive through WM_SETTINGCHANGE.
        // The UWP HighContrastChanged event can fail to register in an
        // unpackaged desktop app, preventing notification-icon startup.
        if (message is 0x001A or 0x031A)
            DispatcherQueue.TryEnqueue(() => ApplyNativeFrame());
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void DismissIfInactive()
    {
        if (!_closed && AppWindow.IsVisible && !_opening && !_menuOpen && !_keepOpenForInspection &&
            GetForegroundWindow() != _frameWindow)
            AppWindow.Hide();
    }

    private static bool UseContrastFrame()
    {
        var contrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        return !SystemParametersInfo(0x0042, contrast.Size, ref contrast, 0) || (contrast.Flags & 1) != 0;
    }

    private void ApplyNativeFrame()
    {
        if (_closed || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dark = TrayRoot.ActualTheme == ElementTheme.Dark ? 1 : 0;
        var rounded = 2;
        // XAML's theme does not opt the native frame into dark mode. Keep its
        // theme in step, and suppress the flyout stroke through DWM so Windows
        // still owns the rounded corners and shadow. Contrast themes retain
        // the system frame for a visible boundary.
        var border = UseContrastFrame() ? DwmColorDefault : DwmColorNone;
        DwmSetWindowAttribute(window, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
        DwmSetWindowAttribute(window, DwmCornerPreference, ref rounded, sizeof(int));
        _borderApplyResult = DwmSetWindowAttribute(window, DwmBorderColor, ref border, sizeof(int));
        _appliedBorderColor = border;
    }

    private void UpdateStatusMotion() => _statusMotion.Update(DisplaySnapshot.State, _viewModel.StatusGlyph, AppWindow.IsVisible);

    private void UpdateScrollRegion()
    {
        TrayPinnedDetail.Visibility = TrayStatusDetail.Visibility == Visibility.Visible || TrayTransferPanel.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        TrayScrollRegion.Visibility = _viewModel.HasTransfers || _viewModel.HasQueue || _viewModel.HasActivity || TrayError.IsOpen
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StatusRow_Entered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (!new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(TrayStatusArtwork);
        visual.CenterPoint = new System.Numerics.Vector3(16, 16, 0);
        var pulse = visual.Compositor.CreateVector3KeyFrameAnimation();
        pulse.InsertKeyFrame(.4f, new System.Numerics.Vector3(1.1f, 1.1f, 1));
        pulse.InsertKeyFrame(1, System.Numerics.Vector3.One);
        pulse.Duration = TimeSpan.FromMilliseconds(260);
        visual.StartAnimation("Scale", pulse);
    }

    private void StatusRow_Exited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(TrayStatusArtwork);
        visual.StopAnimation("Scale");
        visual.Scale = System.Numerics.Vector3.One;
    }

    private void UpdateFooterLayout()
    {
        if (_closed || TrayRoot.ActualWidth <= 0) return;
        var availableWidth = TrayRoot.ActualWidth - TrayFooter.Padding.Left - TrayFooter.Padding.Right;
        double NaturalWidth(Button button)
        {
            if (button.Content is not FrameworkElement content) return button.MinWidth;
            content.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Max(button.MinWidth, content.DesiredSize.Width + button.Padding.Left + button.Padding.Right +
                button.BorderThickness.Left + button.BorderThickness.Right);
        }
        // Native text scaling and changing captions participate in the actual
        // measure, so large text gets full-width actions without a fixed scale
        // threshold or a change to the user's Windows accessibility setting.
        var buttons = new[] { TrayOpenFolder, TrayOpenWeb, TrayViewActivity }.Where(b => b.Visibility == Visibility.Visible).ToArray();
        const double gap = 6;
        var columns = new[] { TrayPrimaryColumn, TrayWebColumn, TrayActivityColumn };
        // WinUI reserves both gaps even when the last column is zero-width.
        // Allow for subpixel rounding at the edges of each button.
        _footerStacked = buttons.Length > 1 &&
            (Math.Ceiling(buttons.Max(NaturalWidth)) + 2) * buttons.Length + gap * (columns.Length - 1) > availableWidth;
        var visibleColumns = _footerStacked ? 1 : buttons.Length;
        for (int index = 0; index < columns.Length; index++)
            columns[index].Width = index < visibleColumns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        for (int index = 0; index < buttons.Length; index++)
        {
            Grid.SetRow(buttons[index], _footerStacked ? index : 0);
            Grid.SetColumn(buttons[index], _footerStacked ? 0 : index);
            Grid.SetColumnSpan(buttons[index], _footerStacked || buttons.Length == 1 ? 3 : index == buttons.Length - 1 ? 3 - index : 1);
        }
        TrayFooter.ColumnSpacing = visibleColumns > 1 ? gap : 0;
        TrayFooter.RowSpacing = _footerStacked ? gap : 0;
    }

    private void ResizeToContent()
    {
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var scale = dpi > 0 ? dpi / 96d : 1;
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        var clientSize = AppWindow.ClientSize;
        var frameHeight = Math.Max(0, size.Height - clientSize.Height);
        var work = DisplayArea.GetFromPoint(position, DisplayAreaFallback.Nearest).WorkArea;
        TrayRoot.Measure(new global::Windows.Foundation.Size(Math.Max(1, clientSize.Width) / scale, double.PositiveInfinity));
        var height = Math.Min((int)Math.Ceiling(Math.Max(1, TrayRoot.DesiredSize.Height) * scale) + frameHeight,
            Math.Max(1, work.Height - (int)(24 * scale)));
        if (height == _lastHeight) return;
        _lastHeight = height;
        var y = Math.Clamp(_anchorToTop ? position.Y : position.Y + size.Height - height,
            work.Y + (int)(12 * scale), Math.Max(work.Y, work.Y + work.Height - height));
        AppWindow.MoveAndResize(new RectInt32(position.X, y, size.Width, height));
    }

    private void QuickSettings_Opening(object sender, object args) => _menuOpen = true;
    private void QuickSettings_Closed(object sender, object args)
    {
        _menuOpen = false;
        if (GetForegroundWindow() != _frameWindow) AppWindow.Hide();
    }

    private void PauseFor_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try
        {
            var hours = int.Parse((string)((MenuFlyoutItem)sender).Tag);
            _controller.Pause(hours == 0 ? null : TimeSpan.FromHours(hours));
            Refresh();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void Resume_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try { _controller.Resume(); Refresh(); }
        catch (Exception error) { ShowError(error); }
    }

    private async void SyncNow_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _viewModel.Preview is not null) return;
        _busy = true;
        Refresh();
        try { await _controller.SyncNowAsync(); }
        catch (Exception error) { ShowError(error); }
        finally { _busy = false; Refresh(); }
    }

    private async void MeteredQuickSetting_Click(object sender, RoutedEventArgs args) =>
        await SaveQuickSettingAsync(new() { PauseOnMetered = MeteredQuickSetting.IsChecked });

    private async void BatteryQuickSetting_Click(object sender, RoutedEventArgs args) =>
        await SaveQuickSettingAsync(new() { PauseOnBatterySaver = BatteryQuickSetting.IsChecked });

    private async Task SaveQuickSettingAsync(PreferenceUpdate update)
    {
        if (_busy || _viewModel.Preview is not null) { Refresh(); return; }
        _busy = true;
        Refresh();
        try { await _controller.UpdatePreferencesAsync(update); }
        catch (Exception error) { ShowError(error); }
        finally { _busy = false; Refresh(); }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        if (!_controller.Settings.IsConfigured) { AllSettings_Click(sender, args); return; }
        try { _controller.LaunchFolder(); AppWindow.Hide(); }
        catch (Exception error) { ShowError(error); }
    }

    private async void ActivityRow_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: IActivityActionRow row })
            await row.Actions.RefreshLocalAvailabilityAsync(_viewModel.Preview is not null);
    }

    private async void ActivityOpenFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || sender is not FrameworkElement { DataContext: IActivityActionRow row } || row.Actions.Target is not { } target) return;
        try
        {
            var profile = _controller.BackupProfiles.FirstOrDefault(p => ActivityLocationResolver.MatchesCurrentRoot(target.Location, p.Settings))
                ?? throw new IOException("This backup account is no longer connected.");
            var folder = await ActivityRowNavigation.ResolveFolderAsync(target, profile.Settings);
            if (_closed || !_controller.BackupProfiles.Contains(profile) ||
                !ActivityLocationResolver.MatchesCurrentRoot(target.Location, profile.Settings)) return;
            SystemIntegration.Reveal(folder);
            AppWindow.Hide();
        }
        catch (Exception error) { ShowError(error); }
    }

    private async void OpenInWeb_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || App.MainWindow is not { } main) return;
        AppWindow.Hide();
        await main.OpenBackupWebAsync(_controller);
    }

    private async void ActivityOpenWeb_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || App.MainWindow is not { } main ||
            sender is not FrameworkElement { DataContext: IActivityActionRow row } || row.Actions.Target is not { } item) return;
        AppWindow.Hide();
        await main.OpenActivityWebAsync(item);
    }

    private async void ActivityViewCloud_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || sender is not FrameworkElement { DataContext: IActivityActionRow row } || row.Actions.Target is not { CanViewCloud: true } target) return;
        AppWindow.Hide();
        try { if (App.MainWindow is { } main) await main.ShowActivityCloudAsync(target); }
        catch (Exception error)
        {
            ShowAtTray();
            ShowError(error);
        }
    }

    private async void ActivityIssue_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || sender is not FrameworkElement { DataContext: IActivityActionRow row } ||
            row.Actions.IssueId is not { } id) return;
        if (row.Actions.IsReview) await ReviewFromTrayAsync(id);
        else
        {
            _controller.RetryActivity(id);
            Refresh();
        }
    }

    private async Task ReviewFromTrayAsync(Guid? id = null)
    {
        AppWindow.Hide();
        try { await ApprovalWindow.ReviewAsync(_controller, id); }
        catch (Exception error) { if (!_closed) { ShowAtTray(); ShowError(error); } }
    }

    private async void TrayPrimary_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        if (_viewModel.HasReview) { await ReviewFromTrayAsync(); return; }
        if (DisplaySnapshot.State == ClientState.Attention)
        {
            AppWindow.Hide();
            App.MainWindow?.ShowOverview();
            return;
        }
        if (!DisplaySettings.IsConfigured)
        {
            AppWindow.Hide();
            App.MainWindow?.ShowCloudServices();
            return;
        }
        OpenFolder_Click(sender, args);
    }

    private void AllSettings_Click(object sender, RoutedEventArgs args)
    {
        AppWindow.Hide();
        _openSettings();
    }

    private void ViewActivity_Click(object sender, RoutedEventArgs args)
    {
        AppWindow.Hide();
        App.MainWindow?.ShowActivity();
    }

    private void ViewQueue_Click(object sender, RoutedEventArgs args)
    {
        AppWindow.Hide();
        App.MainWindow?.ShowQueuedActivity();
    }

    private void Quit_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        _quit();
    }

    private void TrayError_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        UpdateScrollRegion();
        if (!_closed && AppWindow.IsVisible && !_menuOpen) ResizeToContent();
    }

    private void ShowError(Exception error)
    {
        TrayError.Title = "Needs attention";
        TrayError.Message = error.Message;
        TrayError.IsOpen = true;
        UpdateScrollRegion();
        if (AppWindow.IsVisible && !_menuOpen) ResizeToContent();
    }

    internal void SetPreview(ClientPreview preview) => _viewModel.SetPreview(preview);

    internal async Task CheckStatusMotionAsync(string output, ElementTheme theme)
    {
        var prior = _viewModel.Preview;
        try
        {
            foreach (var state in new[] { ClientState.Syncing, ClientState.Paused, ClientState.Connecting, ClientState.UpToDate })
            {
                var preview = ClientPreview.ForState(state);
                SetPreview(preview with { Settings = preview.Settings with { Theme = theme.ToString() } });
                ShowAtTray(keepOpenForInspection: true);
                await UiSmokeCapture.CheckStatusMotionAsync(TrayStatusGlyph, state is ClientState.Syncing or ClientState.Connecting, output, "Mini window " + state + " " + theme);
                if (state == ClientState.Syncing)
                    await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(output, $"mini-syncing-{theme}.png"));
            }
        }
        finally { AppWindow.Hide(); _viewModel.SetPreview(prior); }
    }

    public async Task RunUiSmokeAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var themeArgument = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--ui-smoke-theme=", StringComparison.Ordinal))?[17..];
        foreach (var theme in themeArgument == "Light" ? new[] { ElementTheme.Light } : new[] { ElementTheme.Dark })
        {
            var suffix = theme == ElementTheme.Light ? "-light" : "";
            foreach (var state in new[] { ClientState.NotConnected, ClientState.Connecting, ClientState.UpToDate, ClientState.Syncing, ClientState.Paused, ClientState.Offline, ClientState.Attention })
            {
                var preview = ClientPreview.ForState(state);
                _viewModel.SetPreview(preview with { Settings = preview.Settings with { Theme = theme.ToString() } });
                ShowAtTray();
                await Task.Delay(220);
                ResizeToContent();
                TrayRoot.UpdateLayout();
                AssertTrayLayout(state, outputDirectory);
                if (state != ClientState.NotConnected)
                {
                    AssertTrayActivityActions(TrayActivitySection, 0, openFolder: true, cloud: true);
                    AssertTrayActivityActions(TrayActivitySection, 2, openFolder: true, cloud: false);
                }
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                    $"PASS: {state}{suffix} has the correct contextual content, native gear dimensions, and reachable footer actions.{Environment.NewLine}");
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"), $"tray-{state}{suffix}: width={AppWindow.Size.Width}, height={AppWindow.Size.Height}{Environment.NewLine}");
                await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-{state}{suffix}.png"));
            }
            var historyHeight = AppWindow.Size.Height;
            var actions = ClientPreview.ActivityActions();
            _viewModel.SetPreview(actions with { Settings = actions.Settings with { Theme = theme.ToString() } });
            ShowAtTray();
            await Task.Delay(220);
            ResizeToContent();
            TrayRoot.UpdateLayout();
            AssertTrayActivityActions(TrayActivitySection, 0, openFolder: true, cloud: true);
            AssertTrayActivityActions(TrayActivitySection, 1, openFolder: true, cloud: true);
            AssertTrayActivityActions(TrayActivitySection, 2, openFolder: true, cloud: false);
            await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-row-actions{suffix}.png"));
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "activity-action-assertions.txt"),
                $"PASS: tray {theme} contextual local/cloud icons have accessible names and fit inside long-filename history rows; folder entries do not pretend to be cloud files.{Environment.NewLine}");
            var quiet = ClientPreview.Connected() with { Activity = [] };
            _viewModel.SetPreview(quiet with { Settings = quiet.Settings with { Theme = theme.ToString() } });
            ShowAtTray();
            await Task.Delay(220);
            ResizeToContent();
            if (TrayScrollRegion.Visibility != Visibility.Collapsed || TrayActivitySection.Visibility != Visibility.Collapsed ||
                AppWindow.Size.Height >= historyHeight)
                throw new InvalidOperationException("The tray must shrink when there is no activity to display.");
            await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-quiet{suffix}.png"));

            var live = ClientPreview.TransferQueue();
            foreach (var cloudOnlyState in new[] { ClientState.Syncing, ClientState.Paused })
            {
                _viewModel.SetPreview(live with
                {
                    Settings = new AppSettings { Theme = theme.ToString() },
                    ConnectedOneDriveAccounts = 1,
                    Snapshot = live.Snapshot with { State = cloudOnlyState },
                    Activity = []
                });
                ShowAtTray();
                await Task.Delay(220);
                ResizeToContent();
                TrayRoot.UpdateLayout();
                if (!PauseMenu.IsEnabled || !ResumeMenu.IsEnabled || QuickSyncNow.IsEnabled || QuickOpenFolder.IsEnabled ||
                    (ResumeMenu.Visibility == Visibility.Visible) != (cloudOnlyState == ClientState.Paused))
                    throw new InvalidOperationException("OneDrive-only transfer work must retain pause and resume without enabling B2 sync or Explorer actions.");
                await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory,
                    $"tray-onedrive-only-{cloudOnlyState.ToString().ToLowerInvariant()}{suffix}.png"));
            }
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                $"PASS: OneDrive-only transfer pause/resume remains available without a configured B2 account{suffix}.{Environment.NewLine}");
            _viewModel.SetPreview(live with { Settings = live.Settings with { Theme = theme.ToString() } });
            ShowAtTray();
            await Task.Delay(220);
            ResizeToContent();
            TrayContentScroll.ChangeView(null, 0, null, true);
            TrayRoot.UpdateLayout();
            AssertTrayLayout(ClientState.Syncing, outputDirectory);
            AssertTrayActivityActions(TrayTransferList, 0, openFolder: true, cloud: false);
            AssertTrayActivityActions(TrayTransferList, 1, openFolder: true, cloud: true);
            var livePosition = TrayLiveTransfers.TransformToVisual(TrayContentScroll).TransformPoint(new global::Windows.Foundation.Point());
            var historyPosition = TrayActivityHeading.TransformToVisual(TrayContentScroll).TransformPoint(new global::Windows.Foundation.Point());
            if (_viewModel.RecentTransfers.Count != 3 ||
                !_viewModel.RecentTransfers.Any(row => row.Glyph == "\uE898") ||
                !_viewModel.RecentTransfers.Any(row => row.Glyph == "\uE896") ||
                livePosition.Y + TrayLiveTransfers.ActualHeight > historyPosition.Y || TrayQueueAction.Visibility != Visibility.Visible)
                throw new InvalidOperationException("The tray must show live uploads and downloads above recent history and expose its queue action.");
            if (TrayTransferSpeed.Visibility != Visibility.Visible ||
                !TrayTransferSpeed.Text.Contains("MiB/s", StringComparison.Ordinal) ||
                !TrayTransferSpeed.Text.Contains("KiB/s", StringComparison.Ordinal) ||
                _viewModel.RecentTransfers.Count(item => item.SpeedText.Length > 0) != 2 ||
                ClientViewModel.FormatSpeed(512) != "512 B/s" || ClientViewModel.FormatSpeed(65536) != "64 KiB/s")
                throw new InvalidOperationException("The tray must render measured per-file upload/download rates and aggregate directional rates using B/s, KiB/s or MiB/s.");
            double? trackWidth = null;
            foreach (var transfer in _viewModel.RecentTransfers)
            {
                var container = (FrameworkElement)TrayTransferList.ContainerFromItem(transfer);
                var metrics = FindActivityDescendant<TextBlock>(container, item => item.Name == "TrayFileMetrics");
                var bar = FindActivityDescendant<ProgressBar>(container, item => item.Name == "TrayFileProgress");
                if (metrics is not { ActualHeight: > 0, Visibility: Visibility.Visible, TextWrapping: TextWrapping.Wrap } ||
                    metrics.Text != transfer.StatusLine || !metrics.Text.Contains(transfer.Summary, StringComparison.Ordinal) ||
                    (transfer.SpeedText.Length > 0 && !metrics.Text.Contains(transfer.SpeedText, StringComparison.Ordinal)) ||
                    (transfer.ProgressLabelVisibility == Visibility.Visible && !metrics.Text.Contains(transfer.ProgressLabel, StringComparison.Ordinal)))
                    throw new InvalidOperationException("Each compact transfer must show its phase, measured speed and available progress together.");
                if (bar is not { ActualWidth: > 0 } || Math.Abs(bar.ActualWidth - (trackWidth ?? bar.ActualWidth)) > 1)
                    throw new InvalidOperationException("Per-file progress tracks must keep the same width with one or two row actions.");
                trackWidth = bar.ActualWidth;
            }
            await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-live-transfers{suffix}.png"));
            await UiSmokeCapture.SaveAsync(QuickSettingsButton, Path.Combine(outputDirectory, $"tray-gear-idle{suffix}.png"));
            AnimatedIcon.SetState(QuickSettingsIcon, "PointerOver");
            try
            {
                await Task.Delay(140);
                await UiSmokeCapture.SaveAsync(QuickSettingsButton, Path.Combine(outputDirectory, $"tray-gear-hover{suffix}.png"));
            }
            finally { AnimatedIcon.SetState(QuickSettingsIcon, "Normal"); }
            await CheckPinnedStatusAsync(TrayLiveTransfers, outputDirectory, $"tray-live-scrolled{suffix}");
            foreach (var mixedState in new[] { ClientState.Attention, ClientState.Offline })
            {
                _viewModel.SetPreview(live with { Settings = live.Settings with { Theme = theme.ToString() },
                    Snapshot = live.Snapshot with { State = mixedState, Message = "Another folder needs attention; these transfers continue." } });
                ShowAtTray();
                await Task.Delay(220);
                ResizeToContent();
                TrayRoot.UpdateLayout();
                if (TrayTransferSpeed.Visibility != Visibility.Visible ||
                    _viewModel.RecentTransfers.Count(row => row.SpeedVisibility == Visibility.Visible) != 2)
                    throw new InvalidOperationException("The tray must retain live directional rates while another sync root needs attention or is offline.");
                await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory,
                    $"tray-live-transfers-{mixedState.ToString().ToLowerInvariant()}{suffix}.png"));
            }
            _viewModel.SetPreview(live with { Settings = live.Settings with { Theme = theme.ToString() },
                Snapshot = live.Snapshot with { State = ClientState.Paused } });
            Refresh();
            if (TrayTransferSpeed.Visibility != Visibility.Collapsed ||
                _viewModel.RecentTransfers.Any(row => row.SpeedVisibility == Visibility.Visible))
                throw new InvalidOperationException("Global pause must hide the tray's aggregate and per-file wire rates.");

            _viewModel.SetPreview(live with
            {
                Settings = live.Settings with { Theme = theme.ToString() }, Activity = [],
                Snapshot = live.Snapshot with
                {
                    State = ClientState.Syncing, Message = "Discovering cloud files", ActiveTransfers = 0, QueuedTransfers = 0,
                    Transfers = [], TransferTotalKnown = false, TransferredBytes = 1048576, TransferTotalBytes = 2097152,
                    UploadBytesPerSecond = 0, DownloadBytesPerSecond = 0
                }
            });
            ShowAtTray(); await Task.Delay(220); ResizeToContent(); TrayRoot.UpdateLayout();
            AssertTrayLayout(ClientState.Syncing, outputDirectory);
            if (!TrayProgress.IsIndeterminate || TrayProgressDetail.Visibility != Visibility.Visible ||
                TrayProgressDetail.Text != "1 MiB transferred · 2 MiB discovered so far")
                throw new InvalidOperationException("Tray aggregate discovery must show measured bytes without a misleading completion percentage.");
            await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-discovery-progress{suffix}.png"));

            var onlyQueued = live with
            {
                Activity = [],
                Snapshot = live.Snapshot with
                {
                    ActiveTransfers = 0,
                    Transfers = live.Snapshot.Transfers.Where(transfer => transfer.Phase == TransferPhase.Queued).ToArray()
                }
            };
            _viewModel.SetPreview(onlyQueued with { Settings = onlyQueued.Settings with { Theme = theme.ToString() } });
            ShowAtTray();
            await Task.Delay(220);
            ResizeToContent();
            AssertTrayLayout(ClientState.Syncing, outputDirectory);
            if (TrayActivitySection.Visibility != Visibility.Collapsed || TrayViewActivity.Visibility != Visibility.Visible ||
                TrayQueueAction.Visibility != Visibility.Visible || TrayLiveTransfers.Visibility != Visibility.Collapsed ||
                TrayTransferSpeed.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A queue without completed history must still offer Activity and a direct queue action.");
            await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-queue-only{suffix}.png"));
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                $"PASS: transfers{suffix} places live upload/download rows and measured per-file/aggregate rates above history, hides inactive rates, caps visible live rows at three, keeps the complete queue count, and exposes queue/activity actions without history.{Environment.NewLine}");

            var bounded = ClientPreview.ForState(ClientState.Attention);
            _viewModel.SetPreview(bounded with
            {
                Settings = bounded.Settings with { Theme = theme.ToString() },
                Snapshot = bounded.Snapshot with
                {
                    Message = string.Join(" ", Enumerable.Repeat(
                        "CloudInlet is waiting for you to review changes before it syncs these deletions to Backblaze B2.", 6))
                }
            });
            ShowAtTray();
            var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
            AppWindow.Resize(new SizeInt32((int)Math.Round(448 * scale), (int)Math.Round(320 * scale)));
            await Task.Delay(220);
            TrayRoot.UpdateLayout();
            AssertFooterWithinViewport();
            if (TrayContentScroll.ScrollableHeight <= 0)
                throw new InvalidOperationException("A height-constrained tray must scroll its content while retaining the footer.");
            await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-bounded{suffix}.png"));
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                $"PASS: quiet{suffix} shrinks and hides empty history; bounded{suffix} scrolls long content while retaining both footer actions.{Environment.NewLine}");

            // Exercise double-size captions offscreen. Visible previews use the Windows typography settings.
            AppWindow.Hide();
            try
            {
                TrayPrimaryLabel.FontSize *= 2;
                TrayActivityLabel.FontSize *= 2;
                UpdateFooterLayout();
                TrayRoot.UpdateLayout();
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                    $"Scaled footer{suffix} stacked={_footerStacked} primary={TrayOpenFolder.ActualWidth} activity={TrayViewActivity.ActualWidth} text={TrayPrimaryLabel.FontSize} web={TrayOpenWeb.Visibility}.{Environment.NewLine}");
                if (!_footerStacked || Grid.GetRow(TrayViewActivity) != (TrayOpenWeb.Visibility == Visibility.Visible ? 2 : 1) || Grid.GetColumn(TrayViewActivity) != 0)
                    throw new InvalidOperationException("Large tray action text must stack rather than overflow two narrow columns.");
                AssertFooterWithinViewport();
                foreach (var button in new[] { TrayOpenFolder, TrayOpenWeb, TrayViewActivity }.Where(b => b.Visibility == Visibility.Visible))
                {
                    var content = (FrameworkElement)button.Content;
                    if (content.DesiredSize.Width + button.Padding.Left + button.Padding.Right +
                        button.BorderThickness.Left + button.BorderThickness.Right > button.ActualWidth + 1)
                        throw new InvalidOperationException("A large-text tray action must fit completely within its button.");
                }
            }
            finally
            {
                TrayPrimaryLabel.ClearValue(TextBlock.FontSizeProperty);
                TrayActivityLabel.ClearValue(TextBlock.FontSizeProperty);
                UpdateFooterLayout();
            }
            _viewModel.SetPreview(bounded with { Settings = bounded.Settings with { Theme = theme.ToString() } });
            ShowAtTray();
            _suppressAutoResize = true;
            try
            {
                AppWindow.Resize(new SizeInt32((int)Math.Round(264 * scale), (int)Math.Round(380 * scale)));
                await Task.Delay(220);
                TrayRoot.UpdateLayout();
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                    $"Narrow footer{suffix} stacked={_footerStacked} scrollable={TrayContentScroll.ScrollableHeight}.{Environment.NewLine}");
                if (!_footerStacked || TrayContentScroll.ScrollableHeight <= 0)
                    throw new InvalidOperationException("A narrow tray must stack its actions and keep its body scrollable.");
                AssertFooterWithinViewport();
                await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(outputDirectory, $"tray-narrow-footer{suffix}.png"));
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-assertions.txt"),
                    $"PASS: double-size captions fit the stacked footer, and the narrow preview uses native caption sizes{suffix}.{Environment.NewLine}");
            }
            finally { _suppressAutoResize = false; }
            var current = ClientPreview.ForState(ClientState.UpToDate);
            _viewModel.SetPreview(current with { Settings = current.Settings with { Theme = theme.ToString() } });
            ShowAtTray();
            _suppressAutoResize = true;
            try
            {
                AppWindow.Resize(new SizeInt32((int)Math.Round(448 * scale), (int)Math.Round(300 * scale)));
                await Task.Delay(220);
                TrayRoot.UpdateLayout();
                await CheckPinnedStatusAsync(TrayActivityHeading, outputDirectory, $"tray-up-to-date-scrolled{suffix}");
            }
            finally { _suppressAutoResize = false; }
        }
        _viewModel.SetPreview(null);
        Refresh();
    }

    internal async Task RunQuickSettingsAlignmentValidationAsync(TrayContextMenuWindow host, string outputDirectory)
    {
        var theme = Environment.GetCommandLineArgs().Any(arg => arg == "--ui-smoke-theme=Light") ? "Light" : "Dark";
        var suffix = theme == "Light" ? "-light" : "";
        var priorPreview = _viewModel.Preview;
        try
        {
            QuickSettingsMenu.Hide();
            foreach (var enabled in new[] { false, true })
            {
                var preview = ClientPreview.Connected();
                _viewModel.SetPreview(preview with { Settings = preview.Settings with
                {
                    Theme = theme, PauseOnMetered = enabled, PauseOnBatterySaver = enabled
                } });
                Refresh();
                await host.CaptureMenuAsync(QuickSettingsMenu,
                    Path.Combine(outputDirectory, $"tray-quick-settings-{(enabled ? "checked" : "unchecked")}{suffix}.png"), theme,
                    presenter =>
                    {
                        var rows = QuickSettingsMenu.Items.OfType<MenuFlyoutItemBase>().Where(item => item.Visibility == Visibility.Visible)
                            .Where(item => item is MenuFlyoutItem or MenuFlyoutSubItem).ToArray();
                        var positions = rows.Select(item =>
                        {
                            var caption = item is MenuFlyoutSubItem submenu ? submenu.Text : ((MenuFlyoutItem)item).Text;
                            var label = FindActivityDescendant<TextBlock>(item, block => block.Text == caption && block.ActualWidth > 0)
                                ?? throw new InvalidOperationException("A quick-settings menu label was not rendered: " + caption);
                            return label.TransformToVisual(presenter).TransformPoint(new global::Windows.Foundation.Point()).X;
                        }).ToArray();
                        if (positions.Length != 8 || positions.Max() - positions.Min() > 0.5 ||
                            MeteredQuickSetting.IsChecked != enabled || BatteryQuickSetting.IsChecked != enabled ||
                            MeteredQuickSetting.Icon is null || BatteryQuickSetting.Icon is null)
                            throw new InvalidOperationException("Quick-settings normal, submenu and toggle labels must share one aligned text column.");
                    });
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "tray-quick-settings-assertions.txt"),
                    $"PASS {theme} {(enabled ? "checked" : "unchecked")}: eight labels share the same text column; pause options have native network/battery icons and independent checkbox state.{Environment.NewLine}");
            }
        }
        finally { _viewModel.SetPreview(priorPreview); Refresh(); }
    }

    private void AssertTrayLayout(ClientState state, string outputDirectory)
    {
        var clientOrigin = new Point();
        if (!GetWindowRect(_frameWindow, out var windowBounds) ||
            !GetClientRect(_frameWindow, out var clientBounds) || !ClientToScreen(_frameWindow, ref clientOrigin))
            throw new InvalidOperationException("The native tray window geometry could not be inspected.");
        var width = windowBounds.Right - windowBounds.Left;
        var height = windowBounds.Bottom - windowBounds.Top;
        var clientWidth = clientBounds.Right - clientBounds.Left;
        var clientHeight = clientBounds.Bottom - clientBounds.Top;
        File.AppendAllText(Path.Combine(outputDirectory, "tray-native-frame.txt"),
            $"{state}: theme={TrayRoot.ActualTheme}; style={unchecked((uint)GetWindowLongPtr(_frameWindow, -16).ToInt64()):X8}; exStyle={unchecked((uint)GetWindowLongPtr(_frameWindow, -20).ToInt64()):X8}; outer={width}x{height}; client={clientWidth}x{clientHeight}; clientOrigin={clientOrigin.X - windowBounds.Left},{clientOrigin.Y - windowBounds.Top}; subclass={_frameHookInstalled}; border={_appliedBorderColor:X8}/{_borderApplyResult:X8}{Environment.NewLine}");
        if (!_frameHookInstalled || width != clientWidth || height != clientHeight ||
            clientOrigin.X != windowBounds.Left || clientOrigin.Y != windowBounds.Top)
            throw new InvalidOperationException("The tray's XAML client surface must cover its entire native window without a classic frame strip.");
        if (AppWindow.Presenter is not OverlappedPresenter { HasBorder: false, HasTitleBar: false })
            throw new InvalidOperationException("The tray must retain its borderless native presenter.");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
            // DWMWA_BORDER_COLOR is a setter-only attribute. DWM rejects
            // reading it with E_INVALIDARG, even after successfully applying it.
            var borderResult = _borderApplyResult;
            var border = _appliedBorderColor;
            var darkResult = DwmGetWindowAttribute(window, DwmUseImmersiveDarkMode, out var dark, sizeof(int));
            var cornerResult = DwmGetWindowAttribute(window, DwmCornerPreference, out var corners, sizeof(int));
            if (borderResult < 0 || border != (UseContrastFrame() ? DwmColorDefault : DwmColorNone) ||
                darkResult < 0 || dark != (TrayRoot.ActualTheme == ElementTheme.Dark ? 1 : 0) ||
                cornerResult < 0 || corners != 2)
            {
                File.AppendAllText(Path.Combine(outputDirectory, "tray-assertions.txt"),
                    $"FAIL native frame: theme={TrayRoot.ActualTheme}; contrast={UseContrastFrame()}; border={border:X8}/{borderResult:X8}; dark={dark}/{darkResult:X8}; corners={corners}/{cornerResult:X8}{Environment.NewLine}");
                throw new InvalidOperationException("The native tray frame must match its theme and suppress its stroke while retaining rounded corners.");
            }
        }
        var hasHistory = _viewModel.HasActivity;
        var hasProgress = (state is ClientState.Syncing or ClientState.Connecting) && _viewModel.ProgressLabel.Length > 0 && !_viewModel.HasTransfers;
        var hasActivityAction = hasHistory || _viewModel.HasTransferSummary;
        if ((TrayActivitySection.Visibility == Visibility.Visible) != hasHistory ||
            (TrayActivityHeading.Visibility == Visibility.Visible) != hasHistory ||
            (TrayViewActivity.Visibility == Visibility.Visible) != hasActivityAction ||
            (TrayTransferPanel.Visibility == Visibility.Visible) != hasProgress ||
            (TrayLiveTransfers.Visibility == Visibility.Visible) != _viewModel.HasTransfers ||
            (TrayQueueAction.Visibility == Visibility.Visible) != _viewModel.HasQueue ||
            _viewModel.RecentTransfers.Count > 3 ||
            (ResumeMenu.Visibility == Visibility.Visible) != (state == ClientState.Paused))
            throw new InvalidOperationException($"The {state} tray contains an irrelevant section or omits a relevant action.");
        if (state == ClientState.Attention && TrayPrimaryLabel.Text != "Review changes")
            throw new InvalidOperationException("A pending-deletion warning must offer its review action instead of opening Explorer.");
        if (Math.Abs(QuickSettingsIcon.ActualWidth - 20) > 0.5 ||
            Math.Abs(QuickSettingsIcon.ActualHeight - 20) > 0.5 ||
            QuickSettingsButton.ActualWidth < 40 || QuickSettingsButton.ActualHeight < 40)
            throw new InvalidOperationException("The settings animation must stay within a 20 px icon and a 40 px button.");
        var gearPresenter = FindActivityDescendant<ContentPresenter>(QuickSettingsButton, presenter => ReferenceEquals(presenter.Content, QuickSettingsIcon))
            ?? throw new InvalidOperationException("The quick settings button needs a content presenter for its gear.");
        var gearOrigin = QuickSettingsIcon.TransformToVisual(gearPresenter).TransformPoint(new global::Windows.Foundation.Point());
        var gearPadding = gearPresenter.Padding;
        if (gearOrigin.X < gearPadding.Left || gearOrigin.Y < gearPadding.Top ||
            gearOrigin.X + QuickSettingsIcon.ActualWidth > gearPresenter.ActualWidth - gearPadding.Right + 0.5 ||
            gearOrigin.Y + QuickSettingsIcon.ActualHeight > gearPresenter.ActualHeight - gearPadding.Bottom + 0.5)
            throw new InvalidOperationException("The quick settings presenter must leave room for every edge of the gear.");
        if (!hasActivityAction && TrayOpenWeb.Visibility == Visibility.Collapsed && Math.Abs(TrayOpenFolder.ActualWidth - (TrayRoot.ActualWidth - TrayFooter.Padding.Left - TrayFooter.Padding.Right)) > 1)
            throw new InvalidOperationException("A quiet tray's primary action must fill its footer without a gap for the hidden action.");
        if (hasHistory && TrayContentScroll.ScrollableHeight <= 0.5 &&
            TrayActivitySection.ContainerFromIndex(_viewModel.RecentActivity.Count - 1) is FrameworkElement lastEntry)
        {
            var origin = lastEntry.TransformToVisual(TrayContentScroll).TransformPoint(new global::Windows.Foundation.Point(0, 0));
            if (origin.Y + lastEntry.ActualHeight > TrayContentScroll.ActualHeight - TrayContentScroll.Padding.Bottom + 1)
                throw new InvalidOperationException("The final recent activity entry must fit completely inside the tray viewport.");
        }
        AssertFooterWithinViewport();
    }

    private static T? FindActivityDescendant<T>(DependencyObject parent, Func<T, bool> predicate) where T : DependencyObject
    {
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T match && predicate(match)) return match;
            if (FindActivityDescendant(child, predicate) is { } descendant) return descendant;
        }
        return null;
    }

    private static void AssertTrayActivityActions(ItemsControl list, int index, bool openFolder, bool cloud)
    {
        if (list.ContainerFromIndex(index) is not FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } container)
            throw new InvalidOperationException("Tray activity actions need a rendered row.");
        foreach (var (name, expected) in new[] { ("TrayActivityOpenFolder", openFolder), ("TrayActivityViewCloud", cloud) })
        {
            var button = FindActivityDescendant<Button>(container, item => item.Name == name)
                ?? throw new InvalidOperationException("Tray activity rows must contain contextual actions.");
            if ((button.Visibility == Visibility.Visible) != expected)
                throw new InvalidOperationException("Tray activity actions must match their exact current root and file identity.");
            if (!expected) continue;
            var leading = FindActivityDescendant<Grid>(container, grid => Equals(grid.Tag, "TrayActivityRow"));
            if (leading?.Children.FirstOrDefault() is not IconElement icon ||
                !ReferenceEquals(FluentIconMotion.ActivityCardIcon(leading), icon) ||
                !ReferenceEquals(FluentIconMotion.ActivityCardIcon(button), icon) || icon.IsHitTestVisible)
                throw new InvalidOperationException("Hovering anywhere on a tray row must target the same leading icon.");
            var position = button.TransformToVisual(container).TransformPoint(new global::Windows.Foundation.Point());
            if (button.ActualWidth < 32 || button.ActualHeight < 32 || position.X < 0 || position.Y < 0 ||
                position.X + button.ActualWidth > container.ActualWidth + 1 || position.Y + button.ActualHeight > container.ActualHeight + 1 ||
                string.IsNullOrWhiteSpace(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button)))
                throw new InvalidOperationException("Tray icons must have accessible names and stay inside their activity row.");
        }
    }

    private void AssertFooterWithinViewport()
    {
        foreach (var button in new[] { TrayOpenFolder, TrayOpenWeb, TrayViewActivity }.Where(button => button.Visibility == Visibility.Visible))
        {
            var origin = button.TransformToVisual(TrayRoot).TransformPoint(new global::Windows.Foundation.Point(0, 0));
            if (button.ActualHeight < 32 || origin.Y < 0 || origin.Y + button.ActualHeight > TrayRoot.ActualHeight + 1)
                throw new InvalidOperationException("Tray footer actions must retain their target size and remain inside the window.");
        }
    }

    private async Task CheckPinnedStatusAsync(FrameworkElement bodyItem, string output, string captureName)
    {
        double Top(FrameworkElement element) => element.TransformToVisual(TrayRoot).TransformPoint(new global::Windows.Foundation.Point()).Y;
        double title = Top(TrayStatusTitle), details = Top(TrayPinnedDetail), footer = Top(TrayFooter), body = Top(bodyItem);
        if (TrayContentScroll.ScrollableHeight <= 1 || Top(TrayContentScroll) < title + TrayStatusTitle.ActualHeight - 1)
            throw new InvalidOperationException("The transfer and history viewport must start below the fixed status.");
        var start = TrayContentScroll.VerticalOffset;
        TrayContentScroll.ChangeView(null, start < 1 ? TrayContentScroll.ScrollableHeight : 0, null, true);
        await Task.Delay(180);
        TrayRoot.UpdateLayout();
        var distance = TrayContentScroll.VerticalOffset - start;
        if (Math.Abs(distance) <= 1 || Math.Abs(Top(bodyItem) - body + distance) > 1 ||
            Math.Abs(Top(TrayStatusTitle) - title) > 0.5 || (TrayPinnedDetail.Visibility == Visibility.Visible && Math.Abs(Top(TrayPinnedDetail) - details) > 0.5) || Math.Abs(Top(TrayFooter) - footer) > 0.5)
            throw new InvalidOperationException("Scrolling must move activity while the status and footer stay in place.");
        await UiSmokeCapture.SaveAsync(TrayRoot, Path.Combine(output, captureName + ".png"));
        await File.AppendAllTextAsync(Path.Combine(output, "tray-assertions.txt"),
            $"{captureName}: activity scrolled {Math.Abs(distance):0.#} px, status stayed at {title:0.#} px, footer at {footer:0.#} px.{Environment.NewLine}");
        TrayContentScroll.ChangeView(null, 0, null, true);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct HighContrast { public uint Size, Flags; public nint DefaultScheme; }
    private delegate nint NativeFrameProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(nint window, NativeFrameProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(nint window, NativeFrameProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SystemParametersInfo(uint action, uint parameter, ref HighContrast value, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Rectangle rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint window, out Rectangle rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
