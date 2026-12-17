using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentWorkspace.Desktop.Services;

internal static class HomeLogoArtwork
{
    private static readonly Lazy<BitmapSource> OriginalImage = new(LoadOriginal);
    private static readonly Lazy<BitmapSource> LightImage = new(() => CreateGlass(false));
    private static readonly Lazy<BitmapSource> DarkImage = new(() => CreateGlass(true));

    internal static Color Face(bool dark) => dark
        ? Color.FromArgb(0x10, 0xDA, 0xE3, 0xFD)
        : Color.FromArgb(0x24, 0xF6, 0xFA, 0xFF);

    public static BitmapSource Get(bool isDark, bool highContrast) =>
        highContrast ? OriginalImage.Value : (isDark ? DarkImage.Value : LightImage.Value);

    private static BitmapSource LoadOriginal()
    {
        var image = new BitmapImage(new Uri("pack://application:,,,/AgentWorkspace;component/Assets/Brand.png"));
        image.Freeze();
        return image;
    }

    private static BitmapSource CreateGlass(bool dark)
    {
        var glass = Face(dark);
        double opacity = glass.A / 255d;
        var image = new FormatConvertedBitmap(OriginalImage.Value, PixelFormats.Bgra32, null, 0);
        int width = image.PixelWidth;
        int height = image.PixelHeight;
        int stride = width * 4;
        var pixels = new byte[stride * height];
        image.CopyPixels(pixels, stride, 0);

        // Preserve both the rounded silhouette and the ink coverage of the original.
        // Use light ink on dark themes so the same transparent face stays legible.
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] == 0) continue;
            int white = Math.Min(pixels[offset], Math.Min(pixels[offset + 1], pixels[offset + 2]));
            double glassAlpha = white * opacity;
            double alpha = 255 - white + glassAlpha;
            double ink = dark ? (255 - white) * 245 : 0;
            pixels[offset] = (byte)Math.Round((ink + glass.B * glassAlpha) / alpha);
            pixels[offset + 1] = (byte)Math.Round((ink + glass.G * glassAlpha) / alpha);
            pixels[offset + 2] = (byte)Math.Round((ink + glass.R * glassAlpha) / alpha);
            pixels[offset + 3] = (byte)Math.Round(pixels[offset + 3] * alpha / 255);
        }

        var result = BitmapSource.Create(width, height, image.DpiX, image.DpiY,
            PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }
}
