using System.Windows.Media.Animation;

namespace AgentWorkspace.Desktop.Services;

internal static class DrawerMotion
{
    private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(180);

    internal static DoubleAnimationUsingKeyFrames Slide(double from, double to)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = SlideDuration, FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(SlideDuration), new KeySpline(.32, .72, 0, 1)));
        return animation;
    }

    internal static DoubleAnimationUsingKeyFrames Fade(double from, double to)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = FadeDuration, FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(FadeDuration), new KeySpline(.23, 1, .32, 1)));
        return animation;
    }

    internal static DoubleAnimationUsingKeyFrames FadeSidebarLabels(double from, bool compact)
    {
        // Fade before the closing edge crosses the labels. On opening, let the
        // drawer expose the first few characters before increasing contrast.
        TimeSpan duration = TimeSpan.FromMilliseconds(compact ? 100 : 165);
        var animation = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (!compact)
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(32))));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(compact ? 0 : 1, KeyTime.FromTimeSpan(duration), new KeySpline(.23, 1, .32, 1)));
        return animation;
    }
}
