using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>One 24-unit vector grid for icons; no font glyph or Unicode fallback.</summary>
public sealed class AppIcon : Control
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(AppIcon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(DrawingGroup), typeof(AppIcon), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public DrawingGroup? Glyph { get => (DrawingGroup?)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public AppIcon() { IsHitTestVisible = false; Focusable = false; Width = 20; Height = 20; }
    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if ((Glyph is null && Data is null) || ActualWidth <= 0 || ActualHeight <= 0) return;
        var size = Math.Min(ActualWidth, ActualHeight);
        context.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        context.PushTransform(new ScaleTransform(size / 24, size / 24));
        var pen = new Pen(Foreground, Glyph is null ? 1.65 : 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (Glyph is { } glyph)
        {
            foreach (GeometryDrawing part in glyph.Children)
            {
                var filled = part.Brush is not null;
                context.DrawGeometry(filled ? Foreground : null, filled ? null : pen, part.Geometry);
            }
        }
        else context.DrawGeometry(null, pen, Data);
        context.Pop(); context.Pop();
    }
}
