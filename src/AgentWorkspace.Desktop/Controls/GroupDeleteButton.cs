using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace AgentWorkspace.Desktop.Controls;

public sealed class GroupDeleteButton : Button
{
    private const string DeleteText = "永久删除…";
    private const string ConfirmText = "确定删除";
    private const double DefaultWidth = 88;
    private const double ConfirmationWidth = 132;

    private static readonly DependencyPropertyKey IsArmedPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsArmed), typeof(bool), typeof(GroupDeleteButton), new PropertyMetadata(false));
    public static readonly DependencyProperty IsArmedProperty = IsArmedPropertyKey.DependencyProperty;

    private readonly TextBlock _deleteLabel = new() { Text = DeleteText, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _confirmLabel = new() { Text = ConfirmText, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0 };

    public bool IsArmed => (bool)GetValue(IsArmedProperty);
    internal bool IsPointerClick { get; private set; }

    public GroupDeleteButton()
    {
        Width = DefaultWidth;
        var labels = new Grid { IsHitTestVisible = false };
        labels.Children.Add(_deleteLabel);
        labels.Children.Add(_confirmLabel);
        Content = labels;
        AutomationProperties.SetName(this, DeleteText);
    }

    internal void SetArmed(bool armed, bool animate)
    {
        SetValue(IsArmedPropertyKey, armed);
        AutomationProperties.SetName(this, armed ? ConfirmText : DeleteText);
        bool motion = animate && IsLoaded && IsVisible && ButtonPressFeedback.AllowsMotion;
        ButtonPressFeedback.Fade(_deleteLabel, armed ? 0 : 1, 140, motion);
        ButtonPressFeedback.Fade(_confirmLabel, armed ? 1 : 0, 140, motion);

        double current = Width;
        double target = armed ? ConfirmationWidth : DefaultWidth;
        BeginAnimation(WidthProperty, null);
        Width = target;
        if (motion && current != target)
            BeginAnimation(WidthProperty, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsArmed && e.ClickCount > 1) { e.Handled = true; return; }
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        IsPointerClick = true;
        try { base.OnMouseLeftButtonUp(e); }
        finally { IsPointerClick = false; }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.IsRepeat && e.Key is Key.Enter or Key.Space) { e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }
}
