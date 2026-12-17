using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>Accumulate wheel deltas in pixels and ease toward the destination on presentation frames.</summary>
internal sealed class PixelWheel
{
    private ScrollViewer? _view;
    private double _from, _target;
    private long _start;
    public bool Move(ScrollViewer viewer, MouseWheelEventArgs e, bool animate)
    {
        if (e.Delta == 0 || SystemParameters.WheelScrollLines == 0 || viewer.ScrollableHeight <= 0) return false;
        double unit = SystemParameters.WheelScrollLines < 0 ? viewer.ViewportHeight : 18d * SystemParameters.WheelScrollLines;
        double delta = -e.Delta / 120d * unit;
        double current = viewer.VerticalOffset;
        bool continuing = viewer == _view && Math.Sign(delta) == Math.Sign(_target - current);
        double target = Math.Clamp((continuing ? _target : current) + delta, 0, viewer.ScrollableHeight);
        Stop();
        if (!animate) viewer.ScrollToVerticalOffset(target);
        else if (Math.Abs(target - current) > 0.1)
        {
            _view = viewer; _from = current; _target = target; _start = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += Frame;
        }
        return true;
    }
    private void Frame(object? sender, EventArgs e)
    {
        if (_view is not { } viewer) return;
        double t = Math.Min(1, Stopwatch.GetElapsedTime(_start).TotalMilliseconds / 170);
        viewer.ScrollToVerticalOffset(_target + (_from - _target) * Math.Pow(1 - t, 3));
        if (t >= 1) Stop();
    }
    public void Stop()
    {
        if (_view is null) return;
        CompositionTarget.Rendering -= Frame; _view = null;
    }
}
