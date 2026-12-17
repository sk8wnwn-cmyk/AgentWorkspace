using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentWorkspace.Desktop.Controls;

public sealed class ToggleSwitch : CheckBox
{
    public static readonly DependencyProperty ReduceMotionProperty = DependencyProperty.Register(
        nameof(ReduceMotion), typeof(bool), typeof(ToggleSwitch), new PropertyMetadata(false));

    public bool ReduceMotion { get => (bool)GetValue(ReduceMotionProperty); set => SetValue(ReduceMotionProperty, value); }

    private TranslateTransform? _thumbOffset;
    private double _travel;
    private bool _pointerRelease;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _thumbOffset = null;
        if (GetTemplateChild("Track") is not Border track || GetTemplateChild("Thumb") is not Border thumb) return;
        _travel = track.Width - track.Padding.Left - track.Padding.Right - thumb.Width;
        thumb.RenderTransform = _thumbOffset = new TranslateTransform();
        UpdateThumb(animate: false);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _pointerRelease = true;
        try { base.OnMouseLeftButtonUp(e); }
        finally { _pointerRelease = false; }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsCheckedProperty) UpdateThumb(_pointerRelease);
        else if (e.Property == ReduceMotionProperty && ReduceMotion) UpdateThumb(animate: false);
    }

    private void UpdateThumb(bool animate)
    {
        if (_thumbOffset is not { } offset) return;
        double current = offset.X;
        double target = IsChecked == true ? _travel : 0;
        offset.BeginAnimation(TranslateTransform.XProperty, null);
        offset.X = target;
        if (!animate || !IsLoaded || !IsVisible || ReduceMotion || !SystemParameters.ClientAreaAnimation || current == target)
            return;
        offset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }
}
