using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MCLauncher.App;

public static class SkinPreviewRenderer
{
    public static BitmapSource? LoadTexture(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data);
            var decoder = BitmapDecoder.Create(
                stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool IsValidSkinSize(BitmapSource texture) =>
        texture.PixelWidth == 64 && texture.PixelHeight is 64 or 32;

    public static bool DetectSlim(BitmapSource texture)
    {
        if (texture.PixelWidth < 64 || texture.PixelHeight < 64)
        {
            return false;
        }

        var converted = new FormatConvertedBitmap(texture, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(54, 20, 1, 1), pixel, 4, 0);
        return pixel[3] == 0;
    }

    public static BitmapSource? DrawCape(BitmapSource texture, int width, int height)
    {
        if (texture.PixelWidth < 12 || texture.PixelHeight < 18 || width <= 0 || height <= 0)
        {
            return null;
        }

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);

        using (var dc = visual.RenderOpen())
        {
            var cape = new CroppedBitmap(texture, new Int32Rect(1, 1, 10, 16));
            dc.DrawImage(cape, new Rect(0, 0, width, height));
        }

        return Render(visual, width, height);
    }

    private static BitmapSource Render(DrawingVisual visual, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
