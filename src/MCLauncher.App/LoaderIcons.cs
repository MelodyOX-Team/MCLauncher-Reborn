using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MCLauncher.App;

// 加载器 logo / 实例图标解析：内置图标按加载器类型取，实例有自定义图片时优先用自定义。
public static class LoaderIcons
{
    private static readonly ConcurrentDictionary<string, ImageSource> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource ForLoader(string? loaderName) =>
        LoadPack(loaderName?.Trim().ToLowerInvariant() switch
        {
            "forge" => "loaders/forge.png",
            "neoforge" => "loaders/neoforge.png",
            "fabric" => "loaders/fabric.png",
            "quilt" => "loaders/quilt.png",
            "optifine" => "loaders/optifine.png",
            _ => "instances/grass.png",
        });

    public static ImageSource ForInstance(string? customIconPath, string? loaderName)
    {
        if (!string.IsNullOrWhiteSpace(customIconPath))
        {
            var custom = TryLoadFile(customIconPath);
            if (custom is not null)
            {
                return custom;
            }
        }

        return ForLoader(loaderName);
    }

    private static ImageSource LoadPack(string relativePath) =>
        Cache.GetOrAdd("pack:" + relativePath, _ =>
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(
                "pack://application:,,,/MCLauncher-Reborn;component/Assets/" + relativePath,
                UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        });

    private static ImageSource? TryLoadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 16 * 1024 * 1024)
            {
                return null;
            }

            var key = $"file:{info.FullName}|{info.LastWriteTimeUtc.Ticks}";
            return Cache.GetOrAdd(key, _ =>
            {
                var bytes = File.ReadAllBytes(info.FullName);
                using var stream = new MemoryStream(bytes);

                // 先读原始尺寸：小图（像素画）保持原样解码，避免平滑插值把像素画糊掉；
                // 大图才在解码时缩小，防止整图解码占用过多内存。
                var probe = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                var frame = probe.Frames[0];
                var width = frame.PixelWidth;
                var height = frame.PixelHeight;
                stream.Position = 0;

                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = stream;
                image.CacheOption = BitmapCacheOption.OnLoad;
                if (width >= height && width > 96)
                {
                    image.DecodePixelWidth = 96;
                }
                else if (height > width && height > 96)
                {
                    image.DecodePixelHeight = 96;
                }

                image.EndInit();
                image.Freeze();
                return image;
            });
        }
        catch
        {
            return null;
        }
    }
}
