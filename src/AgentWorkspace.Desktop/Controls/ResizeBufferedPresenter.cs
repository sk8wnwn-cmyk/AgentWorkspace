using System.Windows;
using System.Windows.Controls;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>Keeps expensive chat layout at a recent viewport size during native window resizing.</summary>
public sealed class ResizeBufferedPresenter : Decorator
{
    public static readonly DependencyProperty IsResizingProperty = DependencyProperty.Register(
        nameof(IsResizing), typeof(bool), typeof(ResizeBufferedPresenter),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public bool IsResizing
    {
        get => (bool)GetValue(IsResizingProperty);
        set => SetValue(IsResizingProperty, value);
    }

    private Size? _layoutSize;

    public ResizeBufferedPresenter()
    {
        ClipToBounds = true;
        Unloaded += (_, _) => _layoutSize = null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return new Size();
        if (!IsResizing || _layoutSize is null ||
            !double.IsFinite(availableSize.Width) || !double.IsFinite(availableSize.Height))
            _layoutSize = availableSize;

        child.Measure(_layoutSize.Value);
        return new Size(Math.Min(availableSize.Width, child.DesiredSize.Width),
            Math.Min(availableSize.Height, child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = IsResizing && _layoutSize is { } buffer &&
            double.IsFinite(buffer.Width) && double.IsFinite(buffer.Height) ? buffer : finalSize;
        Child?.Arrange(new Rect(new Point(), size));
        return finalSize;
    }
}
