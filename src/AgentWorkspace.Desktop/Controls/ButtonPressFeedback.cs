using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgentWorkspace.Desktop.ViewModels;

namespace AgentWorkspace.Desktop.Controls;

public static class ButtonPressFeedback
{
    public static readonly DependencyProperty IsPressedProperty = DependencyProperty.RegisterAttached(
        "IsPressed", typeof(bool), typeof(ButtonPressFeedback), new PropertyMetadata(false, PressedChanged));
    public static readonly DependencyProperty IsHoveredProperty = DependencyProperty.RegisterAttached(
        "IsHovered", typeof(bool), typeof(ButtonPressFeedback), new PropertyMetadata(false, HoveredChanged));

    public static bool GetIsPressed(DependencyObject target) => (bool)target.GetValue(IsPressedProperty);
    public static void SetIsPressed(DependencyObject target, bool value) => target.SetValue(IsPressedProperty, value);
    public static bool GetIsHovered(DependencyObject target) => (bool)target.GetValue(IsHoveredProperty);
    public static void SetIsHovered(DependencyObject target, bool value) => target.SetValue(IsHoveredProperty, value);

    // Decide from the template owner so embedded buttons and popup items also
    // use the same timing. Track switches and drag handles keep their own feel.
    private static bool UsesActionFeedback(FrameworkElement tint) =>
        tint.TemplatedParent is not ToggleSwitch &&
        tint.TemplatedParent is ButtonBase or ListBoxItem or ComboBox or MenuItem;

    internal static bool AllowsMotion => SystemParameters.ClientAreaAnimation &&
        (Application.Current?.MainWindow?.DataContext as ShellViewModel)?.State.Settings.ReduceMotion != true;

    // ListBoxItem has no IsPressed. Observe the routed pointer events without
    // taking capture or changing selection, scrolling or keyboard handling.
    public static readonly DependencyProperty TrackItemPressProperty = DependencyProperty.RegisterAttached(
        "TrackItemPress", typeof(bool), typeof(ButtonPressFeedback), new PropertyMetadata(false, TrackChanged));
    public static bool GetTrackItemPress(DependencyObject target) => (bool)target.GetValue(TrackItemPressProperty);
    public static void SetTrackItemPress(DependencyObject target, bool value) => target.SetValue(TrackItemPressProperty, value);

    private static void TrackChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not ListBoxItem row) return;
        if ((bool)e.NewValue)
        {
            row.PreviewMouseLeftButtonDown += RowDown;
            row.PreviewMouseLeftButtonUp += RowUp;
            row.MouseLeave += RowUp;
            row.LostMouseCapture += RowUp;
            row.Unloaded += RowUp;
            row.IsEnabledChanged += RecycleRow;
            row.DataContextChanged += RecycleRow;
        }
        else
        {
            row.PreviewMouseLeftButtonDown -= RowDown;
            row.PreviewMouseLeftButtonUp -= RowUp;
            row.MouseLeave -= RowUp;
            row.LostMouseCapture -= RowUp;
            row.Unloaded -= RowUp;
            row.IsEnabledChanged -= RecycleRow;
            row.DataContextChanged -= RecycleRow;
            ResetRow(row);
        }
    }

    private static void RowDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { IsEnabled: true } row &&
            row.Template?.FindName("PressTint", row) is Border tint)
            SetIsPressed(tint, true);
    }

    private static void RowUp(object sender, RoutedEventArgs e)
    {
        var row = (ListBoxItem)sender;
        if (row.Template?.FindName("PressTint", row) is Border tint)
            SetIsPressed(tint, false);
    }

    private static void RecycleRow(object sender, DependencyPropertyChangedEventArgs e) =>
        ResetRow((ListBoxItem)sender);

    private static void ResetRow(ListBoxItem row)
    {
        if (row.Template?.FindName("PressTint", row) is Border press)
        {
            SetIsPressed(press, false);
            press.BeginAnimation(UIElement.OpacityProperty, null);
        }
        if (row.Template?.FindName("Hover", row) is Border hover)
            hover.BeginAnimation(UIElement.OpacityProperty, null);
        if (row.Template?.FindName("PressContent", row) is FrameworkElement { RenderTransform: TranslateTransform { IsFrozen: false } offset })
            offset.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private static bool CanAnimate(FrameworkElement tint) =>
        tint.TemplatedParent is Control { IsLoaded: true, IsEnabled: true, IsVisible: true } &&
        AllowsMotion && !SystemParameters.HighContrast;

    public static readonly DependencyProperty UsePressOffsetProperty = DependencyProperty.RegisterAttached(
        "UsePressOffset", typeof(bool), typeof(ButtonPressFeedback),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetUsePressOffset(DependencyObject target) => (bool)target.GetValue(UsePressOffsetProperty);
    public static void SetUsePressOffset(DependencyObject target, bool value) => target.SetValue(UsePressOffsetProperty, value);

    private static void PressedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var tint = (FrameworkElement)sender;
        bool pressed = (bool)e.NewValue;
        bool animate = CanAnimate(tint);
        bool action = UsesActionFeedback(tint);
        bool transition = animate && !(pressed && action);
        int duration = pressed ? 75 : 125;
        // Snap on press. On release the content settles before its highlight fades.
        Fade(tint, pressed ? 1 : 0, action ? 360 : duration, transition, softRelease: action && !pressed);
        // Move only the content. Mouse capture and hit testing stay on the original bounds.
        if (tint.TemplatedParent is not Control button || !GetUsePressOffset(button) ||
            button.Template?.FindName("PressContent", button) is not FrameworkElement content ||
            content.RenderTransform is not TranslateTransform offset) return;
        if (offset.IsFrozen) content.RenderTransform = offset = offset.Clone();
        double from = offset.Y;
        double to = animate && pressed ? 1 : 0;
        offset.Y = to;
        offset.BeginAnimation(TranslateTransform.YProperty, transition && from != to
            ? new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(action ? 210 : duration))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            }
            : null);
    }

    private static void HoveredChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var tint = (FrameworkElement)sender;
        bool entering = (bool)e.NewValue;
        double from = tint.Opacity;
        double target = entering ? 1 : 0;
        tint.Opacity = target;

        bool action = UsesActionFeedback(tint);
        // A short pass can end before the first rendered frame. Let the highlight
        // reach a modest peak even then, without jumping to full brightness.
        const double skimPeak = .50;
        bool skim = action && !entering && from < skimPeak &&
            Mouse.LeftButton == MouseButtonState.Released && Mouse.DirectlyOver is not null;
        if (!CanAnimate(tint) || (!skim && Math.Abs(from - target) < .001) ||
            InputManager.Current.MostRecentInputDevice is not MouseDevice)
        {
            tint.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }

        int milliseconds = action ? (entering ? 310 : 560) : (entering ? 200 : 280);
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var curve = entering ? new KeySpline(.32, .08, action ? .36 : .28, 1) : new KeySpline(.32, 0, .42, 1);
        var transition = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
        transition.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (skim)
            transition.KeyFrames.Add(new SplineDoubleKeyFrame(skimPeak,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80)), new KeySpline(.28, .12, .36, 1)));
        transition.KeyFrames.Add(new SplineDoubleKeyFrame(target, KeyTime.FromTimeSpan(duration), curve));
        tint.BeginAnimation(UIElement.OpacityProperty, transition, HandoffBehavior.SnapshotAndReplace);
    }

    internal static void Fade(FrameworkElement tint, double target, int duration, bool animate, bool hold = false, bool softRelease = false)
    {
        double current = tint.Opacity;
        tint.BeginAnimation(UIElement.OpacityProperty, null);
        tint.Opacity = target;
        if (!animate || current == target) return;
        tint.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(current, target,
            TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = softRelease
                ? new SineEase { EasingMode = EasingMode.EaseInOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = hold ? FillBehavior.HoldEnd : FillBehavior.Stop
        });
    }
}
