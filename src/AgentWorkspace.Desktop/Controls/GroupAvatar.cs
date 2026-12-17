using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentWorkspace.Desktop.Services;

namespace AgentWorkspace.Desktop.Controls;

/// <summary>Resolution-independent circular group portraits shared by the picker and navigation.</summary>
public sealed class GroupAvatar : FrameworkElement
{
    private sealed record Motif(string Name, Brush Background, Geometry Shape);
    private static Motif Create(string name, string color, string path)
    {
        var background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        background.Freeze();
        var shape = Geometry.Parse(path);
        shape.Freeze();
        return new(name, background, shape);
    }
    private static readonly Motif[] Motifs =
    [
        Create("山峰", "#3865A0", "M3 18 L10 6 L14 12 L16 9 L22 18 Z"),
        Create("新叶", "#247765", "M4 17 Q3 5 21 4 Q21 19 8 19 L16 10 L6 18 Z"),
        Create("星芒", "#7653A5", "M12 2 Q13 10 22 12 Q14 13 12 22 Q10 14 2 12 Q10 10 12 2 Z"),
        Create("帆船", "#A25133", "M11 3 V15 H4 Z M13 6 L20 15 H13 Z M2 17 H22 L18 21 H6 Z"),
        Create("月牙", "#52599A", "M16 3 A9 9 0 1 0 21 16 A9 9 0 0 1 16 3 Z"),
        Create("花朵", "#A04675", "M12 9 C4 -2 0 12 9 12 C-1 20 12 25 12 15 C20 25 25 12 15 12 C25 3 12 -1 12 9 Z")
    ];
    public static string NameOf(int index) => Motifs[index].Name;
    public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(nameof(Index), typeof(int),
        typeof(GroupAvatar), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));
    public int Index { get => (int)GetValue(IndexProperty); set => SetValue(IndexProperty, value); }
    public static readonly DependencyProperty PixelsProperty = DependencyProperty.Register(nameof(Pixels), typeof(string),
        typeof(GroupAvatar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (owner, args) => ((GroupAvatar)owner)._bitmap = GroupAvatarImage.Decode((string?)args.NewValue)));
    public string? Pixels { get => (string?)GetValue(PixelsProperty); set => SetValue(PixelsProperty, value); }
    private BitmapSource? _bitmap;
    public GroupAvatar() { Width = Height = 26; }
    protected override void OnRender(DrawingContext dc)
    {
        var motif = Motifs[Index >= 0 && Index < Motifs.Length ? Index : 0];
        double size = Math.Min(ActualWidth, ActualHeight);
        dc.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        if (_bitmap is not null)
        {
            dc.PushClip(new EllipseGeometry(new Point(size / 2, size / 2), size / 2, size / 2));
            dc.DrawImage(_bitmap, new Rect(0, 0, size, size));
            dc.Pop();
            dc.Pop();
            return;
        }
        dc.PushTransform(new ScaleTransform(size / 32, size / 32));
        dc.DrawEllipse(motif.Background, null, new Point(16, 16), 16, 16);
        dc.PushTransform(new TranslateTransform(4, 4));
        dc.DrawGeometry(Brushes.White, null, motif.Shape);
        dc.Pop(); dc.Pop(); dc.Pop();
    }
}
