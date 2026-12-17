using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>Follow a moving target without restarting the curve at every token.</summary>
internal sealed class FeedFollow
{
    private ScrollViewer? _viewer;
    private long _last;
    private double _lastOffset;
    public bool Active => _viewer != null;

    public void Track(ScrollViewer viewer, bool animate)
    {
        if (!animate || viewer.ScrollableHeight - viewer.VerticalOffset > viewer.ViewportHeight)
        {
            Stop();
            viewer.ScrollToEnd();
            return;
        }
        if (_viewer == viewer) return;
        Stop();
        _viewer = viewer;
        _lastOffset = -1;
        _last = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs args)
    {
        if (_viewer is not { IsVisible: true } view) { Stop(); return; }
        double dt = Stopwatch.GetElapsedTime(_last).TotalMilliseconds;
        _last = Stopwatch.GetTimestamp();
        var distance = view.ScrollableHeight - view.VerticalOffset;
        if (view.VerticalOffset < _lastOffset) { Stop(); return; }
        if (distance < 1.5 || dt > 150 || view.VerticalOffset == _lastOffset)
        {
            Stop();
            view.ScrollToEnd();
            return;
        }
        _lastOffset = view.VerticalOffset;
        view.ScrollToVerticalOffset(view.VerticalOffset + distance * (1 - Math.Exp(-dt / 36)));
    }

    public void Stop()
    {
        if (_viewer is null) return;
        CompositionTarget.Rendering -= OnFrame;
        _viewer = null;
    }
}
