using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AgentWorkspace.Desktop.Controls;

public sealed class InputRailList : ListBox
{
    public static readonly DependencyProperty ReduceMotionProperty = DependencyProperty.Register(
        nameof(ReduceMotion), typeof(bool), typeof(InputRailList), new PropertyMetadata(false,
            (sender, _) => ((InputRailList)sender).RefreshMarkers()));
    public bool ReduceMotion
    {
        get => (bool)GetValue(ReduceMotionProperty);
        set => SetValue(ReduceMotionProperty, value);
    }

    private bool _fadeQueued;
    private bool _mouseActive;
    private double _pointerRow = double.NaN;

    public InputRailList()
    {
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueueFade()));
        ItemContainerGenerator.StatusChanged += (_, _) => QueueFade();
        SizeChanged += (_, _) => QueueFade();
        IsVisibleChanged += (_, _) => QueueFade();
        PreviewMouseMove += (_, e) =>
        {
            if (ReduceMotion || !SystemParameters.ClientAreaAnimation) return;
            double row = Math.Floor(e.GetPosition(this).Y);
            bool active = e.StylusDevice is null;
            if (active == _mouseActive && row == _pointerRow) return;
            _pointerRow = row;
            _mouseActive = active;
            QueueFade();
        };
        MouseLeave += (_, _) =>
        {
            _mouseActive = false;
            _pointerRow = double.NaN;
            QueueFade();
        };
    }

    protected override DependencyObject GetContainerForItemOverride() => new InputRailItem();

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is InputRailItem container) container.ScaleMarker(1, false);
        base.ClearContainerForItemOverride(element, item);
    }

    private void QueueFade()
    {
        if (_fadeQueued || !IsVisible) return;
        _fadeQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _fadeQueued = false;
            RefreshMarkers();
        });
    }

    private void RefreshMarkers()
    {
        if (GetTemplateChild("RailScroll") is not ScrollViewer { Content: ItemsPresenter presenter } scroll ||
            scroll.ActualHeight <= 0 || VisualTreeHelper.GetChildrenCount(presenter) == 0 ||
            VisualTreeHelper.GetChild(presenter, 0) is not Panel panel) return;

        double midpoint = scroll.ActualHeight / 2;
        double pointerY = _mouseActive && IsMouseOver ? Mouse.GetPosition(scroll).Y : double.NegativeInfinity;
        bool animate = !ReduceMotion && SystemParameters.ClientAreaAnimation;
        foreach (var item in panel.Children.OfType<InputRailItem>())
        {
            double y = item.TranslatePoint(new Point(0, item.ActualHeight / 2), scroll).Y;
            double position = Math.Clamp(Math.Abs(y - midpoint) / midpoint, 0, 1);
            item.MarkerOpacity = SystemParameters.HighContrast ? 1 :
                Items.Count <= 3 ? 0.66 : 0.14 + 0.60 * (1 - Math.Pow(position, 1.65));
            if (item.ActualHeight <= 0) continue;
            double distance = Math.Abs(y - pointerY) / item.ActualHeight;
            double scale = distance switch { < 0.5 => 3.4, < 1.5 => 2.25, < 2.5 => 1.55, < 3.5 => 1.2, _ => 1 };
            item.ScaleMarker(animate ? scale : 1, animate);
        }
    }
}

public sealed class InputRailItem : ListBoxItem
{
    public static readonly DependencyProperty MarkerOpacityProperty = DependencyProperty.Register(
        nameof(MarkerOpacity), typeof(double), typeof(InputRailItem), new PropertyMetadata(0.66));

    public double MarkerOpacity
    {
        get => (double)GetValue(MarkerOpacityProperty);
        internal set => SetValue(MarkerOpacityProperty, value);
    }

    public ScaleTransform MarkerTransform { get; } = new();
    private double _targetScale = 1;

    internal void ScaleMarker(double scale, bool animate)
    {
        if (_targetScale == scale && (animate || !MarkerTransform.HasAnimatedProperties)) return;
        _targetScale = scale;
        double current = MarkerTransform.ScaleX;
        MarkerTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MarkerTransform.ScaleX = scale;
        if (!animate || Math.Abs(current - scale) < 0.01) return;
        MarkerTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(current, scale,
            TimeSpan.FromMilliseconds(scale > current ? 140 : 160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }
}
