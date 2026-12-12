using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace CloudInlet.Windows;

/// <summary>Lets WinUI fill a titleless window while Windows draws the Mica backdrop, corners and shadow.</summary>
internal sealed class MicaWindowFrame
{
    private readonly Window _window;
    private readonly FrameworkElement _surface;
    private readonly DispatcherQueueHandler? _onDeactivate;
    private bool _closed;
    private int _appliedBorderColor;
    private int _borderApplyResult;
    private readonly NativeFrameProc _nativeFrameProc;
    internal nint Handle { get; }
    private readonly bool _frameHookInstalled;
    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);

    internal MicaWindowFrame(Window window, FrameworkElement surface, DispatcherQueueHandler? onDeactivate = null)
    {
        _window = window;
        _surface = surface;
        _onDeactivate = onDeactivate;
        window.ExtendsContentIntoTitleBar = true;
        if (window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        Handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _nativeFrameProc = NativeFrameWindowProc;
        _frameHookInstalled = SetWindowSubclass(Handle, _nativeFrameProc, 0xCB03, 0);
        // Recalculate the native client rectangle after installing its handler.
        // A borderless presenter can otherwise retain a classic non-client
        // strip, which DWMWA_BORDER_COLOR cannot suppress.
        if (_frameHookInstalled)
            SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0037);
        surface.ActualThemeChanged += OnThemeChanged;
        window.Activated += OnActivated;
        window.Closed += OnClosed;
        Apply();
    }

    private void OnThemeChanged(FrameworkElement sender, object args) => Apply();
    private void OnActivated(object sender, WindowActivatedEventArgs args) => Apply();

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _surface.ActualThemeChanged -= OnThemeChanged;
        _window.Activated -= OnActivated;
        _window.Closed -= OnClosed;
        if (_frameHookInstalled) RemoveWindowSubclass(Handle, _nativeFrameProc, 0xCB03);
    }

    private nint NativeFrameWindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (_closed) return DefSubclassProc(window, message, wParam, lParam);
        // WM_NCCALCSIZE. Preserve the proposed rectangle so that even the
        // outermost pixels belong to the XAML surface.
        if (message == 0x0083) return 0;
        if (message == 0x0006 && (wParam & 0xffff) == 0 && _onDeactivate is not null)
            _window.DispatcherQueue.TryEnqueue(_onDeactivate);
        // WM_SETTINGCHANGE / WM_THEMECHANGED include contrast theme changes.
        if (message is 0x001A or 0x031A)
            _window.DispatcherQueue.TryEnqueue(Apply);
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private static bool UseContrastFrame()
    {
        var contrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        return !SystemParametersInfo(0x0042, contrast.Size, ref contrast, 0) || (contrast.Flags & 1) != 0;
    }

    internal void Apply()
    {
        if (_closed || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var window = Handle;
        var dark = _surface.ActualTheme == ElementTheme.Dark ? 1 : 0;
        var rounded = 2;
        // XAML's theme does not opt the native frame into dark mode. Keep its
        // theme in step, and suppress the window stroke through DWM so Windows
        // still owns the rounded corners and shadow. Contrast themes retain
        // the system frame for a visible boundary.
        var border = UseContrastFrame() ? DwmColorDefault : DwmColorNone;
        DwmSetWindowAttribute(window, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
        DwmSetWindowAttribute(window, DwmCornerPreference, ref rounded, sizeof(int));
        _borderApplyResult = DwmSetWindowAttribute(window, DwmBorderColor, ref border, sizeof(int));
        _appliedBorderColor = border;
    }

    internal void Validate(string outputDirectory, string name, string state)
    {
        var clientOrigin = new Point();
        if (!GetWindowRect(Handle, out var windowBounds) ||
            !GetClientRect(Handle, out var clientBounds) || !ClientToScreen(Handle, ref clientOrigin))
            throw new InvalidOperationException("The native window geometry could not be inspected.");
        var width = windowBounds.Right - windowBounds.Left;
        var height = windowBounds.Bottom - windowBounds.Top;
        var clientWidth = clientBounds.Right - clientBounds.Left;
        var clientHeight = clientBounds.Bottom - clientBounds.Top;
        File.AppendAllText(Path.Combine(outputDirectory, $"{name}-native-frame.txt"),
            $"{state}: theme={_surface.ActualTheme}; style={unchecked((uint)GetWindowLongPtr(Handle, -16).ToInt64()):X8}; exStyle={unchecked((uint)GetWindowLongPtr(Handle, -20).ToInt64()):X8}; outer={width}x{height}; client={clientWidth}x{clientHeight}; clientOrigin={clientOrigin.X - windowBounds.Left},{clientOrigin.Y - windowBounds.Top}; subclass={_frameHookInstalled}; border={_appliedBorderColor:X8}/{_borderApplyResult:X8}{Environment.NewLine}");
        if (!_frameHookInstalled || width != clientWidth || height != clientHeight ||
            clientOrigin.X != windowBounds.Left || clientOrigin.Y != windowBounds.Top)
            throw new InvalidOperationException("The XAML client surface must cover its entire native window without a classic frame strip.");
        if (_window.AppWindow.Presenter is not OverlappedPresenter { HasBorder: false, HasTitleBar: false })
            throw new InvalidOperationException("Expected a borderless native presenter.");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var window = Handle;
            // DWMWA_BORDER_COLOR is a setter-only attribute. DWM rejects
            // reading it with E_INVALIDARG, even after successfully applying it.
            var borderResult = _borderApplyResult;
            var border = _appliedBorderColor;
            var darkResult = DwmGetWindowAttribute(window, DwmUseImmersiveDarkMode, out var dark, sizeof(int));
            var cornerResult = DwmGetWindowAttribute(window, DwmCornerPreference, out var corners, sizeof(int));
            if (borderResult < 0 || border != (UseContrastFrame() ? DwmColorDefault : DwmColorNone) ||
                darkResult < 0 || dark != (_surface.ActualTheme == ElementTheme.Dark ? 1 : 0) ||
                cornerResult < 0 || corners != 2)
            {
                File.AppendAllText(Path.Combine(outputDirectory, $"{name}-assertions.txt"),
                    $"FAIL native frame: theme={_surface.ActualTheme}; contrast={UseContrastFrame()}; border={border:X8}/{borderResult:X8}; dark={dark}/{darkResult:X8}; corners={corners}/{cornerResult:X8}{Environment.NewLine}");
                throw new InvalidOperationException("The native frame must match its theme and suppress its stroke while retaining rounded corners.");
            }
        }
        if (_window.SystemBackdrop is not MicaBackdrop { Kind: MicaKind.BaseAlt })
            throw new InvalidOperationException("Expected the application's Mica Alt backdrop.");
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
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Rectangle rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint window, out Rectangle rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
