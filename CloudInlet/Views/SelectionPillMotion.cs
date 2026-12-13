using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace CloudInlet.Views;

/// <summary>Stretch the leading end toward the selection, then draw the trailing end in.</summary>
internal sealed class SelectionPillMotion
{
    private readonly CompositeTransform _transform = new();
    private readonly bool _horizontal;
    private readonly double _length;
    private Storyboard? _motion;

    internal SelectionPillMotion(Border pill)
    {
        _horizontal = pill.Width > pill.Height;
        _length = Math.Max(pill.Width, pill.Height);
        pill.RenderTransformOrigin = new(0.5, 0.5);
        pill.RenderTransform = _transform;
    }

    internal void Stop()
    {
        _motion?.Stop();
        _motion = null;
    }

    // Layout owns the final position. Only the render transform moves, so the
    // rest of the page doesn't have to measure or arrange during the animation.
    internal void MoveFrom(double previousOffset, bool animate)
    {
        // A second selection can interrupt the first while the mark is stretched.
        var offset = previousOffset + (_horizontal ? _transform.TranslateX : _transform.TranslateY);
        var scale = _horizontal ? _transform.ScaleX : _transform.ScaleY;
        Stop();
        if (!animate || Math.Abs(offset) < 0.5) return;

        // Both tracks reach the midpoint together. The center keeps moving
        // while the length eases into its peak. Bound the stretch on long jumps
        // such as Home to Settings, and leave the thickness unchanged.
        var peak = 1 + Math.Min(0.54 * Math.Abs(offset) / _length, 4);
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        Track(_horizontal ? "TranslateX" : "TranslateY", offset, offset / 2, 0, 0.6, 0.4);
        Track(_horizontal ? "ScaleX" : "ScaleY", scale, peak, 1, 1, 0);
        _motion = motion;
        motion.Begin();

        void Track(string property, double start, double middle, double end, double approach, double release)
        {
            var track = new DoubleAnimationUsingKeyFrames();
            track.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = start });
            track.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(120), Value = middle,
                KeySpline = new KeySpline { ControlPoint1 = new(0.35, 0), ControlPoint2 = new(0.7, approach) }
            });
            track.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(340), Value = end,
                KeySpline = new KeySpline { ControlPoint1 = new(0.164, release), ControlPoint2 = new(0.36, 1) }
            });
            Storyboard.SetTarget(track, _transform);
            Storyboard.SetTargetProperty(track, property);
            motion.Children.Add(track);
        }
    }
}
