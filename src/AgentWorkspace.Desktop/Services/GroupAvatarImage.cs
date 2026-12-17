using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Services;

internal static class GroupAvatarImage
{
    internal static string Load(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 20 * 1024 * 1024) throw new FormatException("请选择不超过 20 MiB 的图片。");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or BmpBitmapDecoder or GifBitmapDecoder) || decoder.Frames.Count == 0)
            throw new FormatException("请选择 PNG、JPEG、BMP 或 GIF 图片。");
        var frame = decoder.Frames[0];
        if (frame.PixelWidth < 1 || frame.PixelHeight < 1 || (long)frame.PixelWidth * frame.PixelHeight > 48_000_000)
            throw new FormatException("图片尺寸超出范围。");

        const int size = ChatGroup.AvatarImageSize;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, size, size);
            drawing.DrawRectangle(Brushes.White, null, bounds);
            drawing.DrawRectangle(new ImageBrush(frame) { Stretch = Stretch.UniformToFill }, null, bounds);
        }
        var thumbnail = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        thumbnail.Render(visual);
        var rgb = new FormatConvertedBitmap(thumbnail, PixelFormats.Rgb24, null, 0);
        var pixels = new byte[ChatGroup.AvatarImageBytes];
        rgb.CopyPixels(pixels, ChatGroup.AvatarImageStride, 0);
        return Convert.ToBase64String(pixels).Replace('+', '-').Replace('/', '_');
    }

    internal static BitmapSource? Decode(string? encoded)
    {
        if (encoded?.Length != ChatGroup.AvatarImageEncodedLength) return null;
        Span<byte> pixels = stackalloc byte[ChatGroup.AvatarImageBytes];
        if (!Convert.TryFromBase64String(encoded.Replace('-', '+').Replace('_', '/'), pixels, out int written) ||
            written != pixels.Length) return null;
        const int size = ChatGroup.AvatarImageSize;
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Rgb24, null, pixels.ToArray(), ChatGroup.AvatarImageStride);
        bitmap.Freeze();
        return bitmap;
    }
}
