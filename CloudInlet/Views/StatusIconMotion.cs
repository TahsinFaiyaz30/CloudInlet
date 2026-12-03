using CloudInlet.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace CloudInlet.Views;

internal sealed class StatusIconMotion : IDisposable
{
    private readonly IconSourceElement _current, _previous;
    private readonly UISettings _settings = new();
    private readonly Storyboard _turn = new() { RepeatBehavior = RepeatBehavior.Forever };
    private readonly Storyboard _blend = new() { FillBehavior = FillBehavior.Stop };
    private string _glyph = "";
    private bool _busy, _visible, _rotating, _disposed;

    public StatusIconMotion(IconSourceElement current, IconSourceElement previous)
    {
        _current = current;
        _previous = previous;
        var rotation = new RotateTransform();
        current.RenderTransformOrigin = new(0.5, 0.5);
        current.RenderTransform = rotation;
        Animate(_turn, rotation, "Angle", 0, 360, 1600);
        Animate(_blend, previous, "Opacity", 1, 0, 220);
        Animate(_blend, current, "Opacity", 0, 1, 220);
        current.Loaded += SurfaceChanged;
        current.Unloaded += SurfaceChanged;
        _settings.AnimationsEnabledChanged += AnimationsChanged;
    }

    public void Update(ClientState state, string glyph, bool visible)
    {
        _busy = state is ClientState.Connecting or ClientState.Syncing;
        _visible = visible;
        if (_glyph != glyph)
        {
            _blend.Stop();
            _previous.IconSource = _current.IconSource;
            _current.IconSource = FluentIcons.SourceFromGlyph(glyph, _current.Width);
            _glyph = glyph;
            if (CanAnimate && _previous.IconSource is not null) _blend.Begin();
        }
        UpdateMotion();
    }

    private bool CanAnimate => !_disposed && _visible && _current.IsLoaded && _settings.AnimationsEnabled;

    private void UpdateMotion()
    {
        var enabled = CanAnimate;
        if (!enabled) _blend.Stop();
        var rotate = enabled && _busy;
        if (_rotating == rotate) return;
        _rotating = rotate;
        if (rotate) _turn.Begin(); else _turn.Stop();
    }

    private static void Animate(Storyboard board, DependencyObject target, string property, double from, double to, int durationMs)
    {
        var animation = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromMilliseconds(durationMs) };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }

    private void SurfaceChanged(object sender, RoutedEventArgs args) => UpdateMotion();
    private void AnimationsChanged(UISettings sender, object args) => _current.DispatcherQueue.TryEnqueue(UpdateMotion);

    public void Dispose()
    {
        _disposed = true;
        _settings.AnimationsEnabledChanged -= AnimationsChanged;
        _current.Loaded -= SurfaceChanged;
        _current.Unloaded -= SurfaceChanged;
        UpdateMotion();
    }
}
