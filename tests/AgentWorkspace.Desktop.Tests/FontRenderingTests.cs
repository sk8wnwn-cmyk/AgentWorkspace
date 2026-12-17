using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentWorkspace.Desktop.Services;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public class FontRenderingTests
{
    [Fact]
    public void SwitchingBodyFontChangesChineseGlyphsAndUsesPackagedFaces()
    {
        WpfTestHost.RunOnWpfSta(app =>
        {
            var previous = app.FindResource("BodyFont");
            var text = new TextBlock { Text = "今天想做点什么", FontSize = 28, Foreground = Brushes.Black };
            text.SetResourceReference(TextBlock.FontFamilyProperty, "BodyFont");
            var window = new Window { Content = text, Width = 500, Height = 110, ShowInTaskbar = false,
                ShowActivated = false, WindowStyle = WindowStyle.None, Left = -8000, Top = -8000 };
            window.Show();
            try
            {
                foreach (var weight in new[] { FontWeights.Normal, FontWeights.SemiBold })
                {
                    text.FontWeight = weight;
                    var seen = new HashSet<string>();
                    foreach (var (key, family) in new[] { ("HarmonyOS", "HarmonyOS Sans SC"), ("MiSans", "MiSans"), ("System", "Microsoft YaHei UI") })
                    {
                        ThemeService.ApplyFont(key, animate: true, reduceMotion: true);
                        window.UpdateLayout();
                        Assert.Equal(app.FindResource("BodyFont"), text.FontFamily);
                        var face = Glyphs(VisualTreeHelper.GetDrawing(text)).First();
                        Assert.Contains(family, face.FamilyNames.Values);
                        Assert.True(seen.Add(face.FontUri.AbsoluteUri));
                        if (key != "System") Assert.Equal("pack", face.FontUri.Scheme);
                    }
                }
            }
            finally
            {
                window.Close();
                ThemeService.ApplyFont("HarmonyOS");
                app.Resources["BodyFont"] = previous;
            }
        });
    }

    private static IEnumerable<GlyphTypeface> Glyphs(Drawing? drawing)
    {
        if (drawing is GlyphRunDrawing { GlyphRun: { } run }) yield return run.GlyphTypeface;
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children)
                foreach (var face in Glyphs(child)) yield return face;
    }
}
