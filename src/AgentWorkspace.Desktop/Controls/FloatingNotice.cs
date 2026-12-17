using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AgentWorkspace.Desktop.Controls;

public sealed class FloatingNotice : Border
{
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
        nameof(Message), typeof(string), typeof(FloatingNotice),
        new PropertyMetadata("", (owner, args) => ((FloatingNotice)owner).Show(args.NewValue as string)));
    public string Message { get => (string)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }

    private static readonly DependencyPropertyKey DisplayTextKey = DependencyProperty.RegisterReadOnly(
        nameof(DisplayText), typeof(string), typeof(FloatingNotice), new PropertyMetadata(""));
    public static readonly DependencyProperty DisplayTextProperty = DisplayTextKey.DependencyProperty;
    public string DisplayText => (string)GetValue(DisplayTextProperty);
    private int _generation;

    public FloatingNotice() => Visibility = Visibility.Collapsed;

    private void Show(string? message)
    {
        int generation = ++_generation;
        if (!string.IsNullOrWhiteSpace(message))
        {
            bool first = Visibility != Visibility.Visible;
            SetValue(DisplayTextKey, message);
            Visibility = Visibility.Visible;
            IsHitTestVisible = true;
            FloatingMotion.Enter(this, first);
            return;
        }

        // Retain the old text throughout the fade. A newer message cancels this dismissal.
        IsHitTestVisible = false;
        void Hide()
        {
            if (_generation != generation) return;
            Visibility = Visibility.Collapsed;
            SetValue(DisplayTextKey, "");
        }
        if (!FloatingMotion.Enabled || !IsVisible || Opacity == 0) { Hide(); return; }
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) => Hide();
        BeginAnimation(OpacityProperty, fade);
    }
}

public static class FloatingMotion
{
    internal static bool Enabled => ButtonPressFeedback.AllowsMotion && !SystemParameters.HighContrast;

    public static readonly DependencyProperty PopupContentProperty = DependencyProperty.RegisterAttached(
        "PopupContent", typeof(bool), typeof(FloatingMotion), new PropertyMetadata(false, OnPopupContent));
    public static void SetPopupContent(DependencyObject element, bool value) => element.SetValue(PopupContentProperty, value);
    public static bool GetPopupContent(DependencyObject element) => (bool)element.GetValue(PopupContentProperty);

    private static void OnPopupContent(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        element.Loaded -= OnOpened;
        if ((bool)e.NewValue) element.Loaded += OnOpened;
    }

    private static void OnOpened(object sender, RoutedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        var popup = element.Parent as Popup ?? (element.TemplatedParent as ToolTip)?.Parent as Popup;
        // WPF owns the popup HWND and handles its closing fade.
        popup?.SetCurrentValue(Popup.PopupAnimationProperty, Enabled ? PopupAnimation.Fade : PopupAnimation.None);
        Enter(element, true);
    }

    internal static void Enter(FrameworkElement element, bool first)
    {
        var offset = element.RenderTransform as TranslateTransform;
        if (offset is null || offset.IsFrozen) element.RenderTransform = offset = new TranslateTransform();
        var y = first ? -10 : offset.Y;
        var opacity = first ? 0 : element.Opacity;
        bool animate = Enabled;
        offset.BeginAnimation(TranslateTransform.YProperty, animate && y != 0
            ? new DoubleAnimation(y, 0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            } : null);
        element.BeginAnimation(UIElement.OpacityProperty, animate && opacity < 1
            ? new DoubleAnimation(opacity, 1, TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            } : null);
    }
}
