using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace CloudInlet.Views;

public sealed partial class HomeArtwork : UserControl
{
    private readonly UISettings _preferences = new();
    private long _lastPlay;

    public HomeArtwork()
    {
        InitializeComponent();
        Loaded += (_, _) => Play();
    }

    internal void Play()
    {
        if (!IsLoaded || Visibility != Visibility.Visible || !_preferences.AnimationsEnabled ||
            Environment.TickCount64 - _lastPlay < 950) return;
        _lastPlay = Environment.TickCount64;
        Lift(Cloud, 5, 780);
        Lift(Folder, 2, 560);
        Lift(Paper, 10, 670);
    }

    private static void Lift(UIElement element, float rise, int milliseconds)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.22f, 0), new(.15f, 1));
        var motion = visual.Compositor.CreateVector3KeyFrameAnimation();
        motion.InsertKeyFrame(.42f, new Vector3(0, -rise, 0), ease);
        motion.InsertKeyFrame(1, Vector3.Zero, ease);
        motion.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Translation", motion);
    }
}
