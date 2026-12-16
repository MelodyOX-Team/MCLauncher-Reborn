using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Utils;

namespace MCLauncher.App;

public sealed class AvatarService
{
    private const string ProfileUrl = "https://sessionserver.mojang.com/session/minecraft/profile/";
    private const string NameLookupUrl = "https://api.mojang.com/users/profiles/minecraft/";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly string[] DefaultSkins = { "alex", "ari", "efe", "kai", "makena", "noor", "steve", "sunny", "zuri" };

    private static readonly Dictionary<string, ImageSource> DefaultHeadCache = new();

    // 主页和账号页各有一个 AvatarService，缓存放静态里共享，切账号时先用缓存顶上，别先闪默认头像。
    private static readonly ConcurrentDictionary<string, ImageSource> HeadCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> HeadMissUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> HeadLookups = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ImageSource> PremiumHeads = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> PremiumMissUntil = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> PremiumLookups = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);

    private readonly string _cacheDirectory;
    private readonly ILogger _log;

    public AvatarService(string configDirectory, ILogger log)
    {
        _cacheDirectory = Path.Combine(configDirectory, "avatars");
        _log = log;
    }

    public static ImageSource DefaultHeadFor(string uuid)
    {
        var index = FloorMod(JavaUuidHash(uuid), DefaultSkins.Length);
        return LoadDefaultHead(DefaultSkins[index]);
    }

    private static ImageSource LoadDefaultHead(string name)
    {
        lock (DefaultHeadCache)
        {
            if (DefaultHeadCache.TryGetValue(name, out var cached))
            {
                return cached;
            }

            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(
                $"pack://application:,,,/MCLauncher-Reborn;component/Assets/heads/{name}.png",
                UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();

            DefaultHeadCache[name] = image;
            return image;
        }
    }

    private static int JavaUuidHash(string uuid)
    {
        var raw = uuid.Replace("-", string.Empty);
        if (raw.Length == 32 &&
            ulong.TryParse(raw[..16], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var high) &&
            ulong.TryParse(raw[16..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var low))
        {
            return (int)((high >> 32) ^ high ^ (low >> 32) ^ low);
        }

        var hash = 2166136261u;
        foreach (var ch in uuid)
        {
            hash = (hash ^ ch) * 16777619u;
        }

        return (int)hash;
    }

    private static int FloorMod(int value, int mod) => ((value % mod) + mod) % mod;

    public Task<ImageSource?> LoadMicrosoftHeadAsync(string uuid, CancellationToken ct) =>
        LoadHeadAsync(ProfileUrl + uuid, UuidCacheKey(uuid), ct);

    public Task<ImageSource?> LoadExternalHeadAsync(string authServer, string uuid, CancellationToken ct)
    {
        var root = authServer.Trim().TrimEnd('/');
        return LoadHeadAsync($"{root}/sessionserver/session/minecraft/profile/{uuid}",
            ExternalCacheKey(root, uuid), ct);
    }

    public ImageSource? TryGetCachedHead(string uuid) =>
        string.IsNullOrWhiteSpace(uuid) ? null : TryGetCachedByKey(UuidCacheKey(uuid));

    public ImageSource? TryGetCachedExternalHead(string authServer, string uuid)
    {
        var root = authServer.Trim().TrimEnd('/');
        return TryGetCachedByKey(ExternalCacheKey(root, uuid));
    }

    public ImageSource? TryGetCachedPremiumHead(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var key = SanitizeCacheKey(username);
        if (PremiumHeads.TryGetValue(key, out var memory))
        {
            return memory;
        }

        if (PremiumMissUntil.TryGetValue(key, out var until) && until > DateTime.UtcNow)
        {
            return null;
        }

        if (IsFreshFile(PremiumMissPath(key), CacheLifetime))
        {
            return null;
        }

        var uuid = ReadPremiumUuid(PremiumUuidPath(key));
        if (uuid is null)
        {
            return null;
        }

        var cached = TryGetCachedByKey(UuidCacheKey(uuid));
        if (cached is not null)
        {
            PremiumHeads[key] = cached;
        }

        return cached;
    }

    public async Task<ImageSource?> TryLoadPremiumHeadByNameAsync(string username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var cached = TryGetCachedPremiumHead(username);
        if (cached is not null)
        {
            return cached;
        }

        var key = SanitizeCacheKey(username);
        if (PremiumMissUntil.TryGetValue(key, out var until) && until > DateTime.UtcNow)
        {
            return null;
        }

        if (IsFreshFile(PremiumMissPath(key), CacheLifetime))
        {
            return null;
        }

        // 同一个用户名可能被主页和账号页同时请求，共用一个任务，少打几次 Mojang。
        var task = PremiumLookups.GetOrAdd(key, _ => LookupPremiumHeadAsync(username, key));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // 调用方取消后共享任务还在跑，等它结束再清掉，免得同一个名字一直占着。
            _ = task.ContinueWith(
                _ => PremiumLookups.TryRemove(new KeyValuePair<string, Task<ImageSource?>>(key, task)),
                TaskScheduler.Default);
        }
    }

    private async Task<ImageSource?> LookupPremiumHeadAsync(string username, string key)
    {
        try
        {
            var uuid = await ResolvePremiumUuidAsync(username, CancellationToken.None).ConfigureAwait(false);
            if (uuid is null)
            {
                SaveMiss(PremiumMissPath(key));
                PremiumMissUntil[key] = DateTime.UtcNow + CacheLifetime;
                return null;
            }

            SavePremiumUuid(PremiumUuidPath(key), uuid);
            TryDeleteFile(PremiumMissPath(key));

            var head = await LoadHeadAsync(ProfileUrl + uuid, UuidCacheKey(uuid), CancellationToken.None).ConfigureAwait(false);
            if (head is null)
            {
                PremiumMissUntil[key] = DateTime.UtcNow + FailureBackoff;
                return null;
            }

            PremiumHeads[key] = head;
            PremiumMissUntil.TryRemove(key, out _);
            return head;
        }
        catch (OperationCanceledException)
        {
            _log.Warn($"查询正版用户名超时：{username}");
            PremiumMissUntil[key] = DateTime.UtcNow + FailureBackoff;
            return null;
        }
        catch (Exception ex)
        {
            _log.Warn($"查询正版用户名失败（{username}）", ex);
            PremiumMissUntil[key] = DateTime.UtcNow + FailureBackoff;
            return null;
        }
    }

    private static string ExternalCacheKey(string root, string uuid) =>
        "ext-" + HashUtil.Sha1OfString(root)[..12] + "-" + UuidCacheKey(uuid);

    // 外置认证服务器可以决定 profile id，不能把原值直接拼进缓存路径：
    // 合法 UUID 统一成 32 位小写十六进制，其它值做不可逆哈希。
    private static string UuidCacheKey(string uuid)
    {
        var value = uuid.Trim();
        if (Guid.TryParse(value, out var guid))
        {
            return guid.ToString("N");
        }

        return "h" + HashUtil.ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    // 最后一道防线：缓存键即使意外出现路径分隔符，也绝不允许写出头像缓存目录。
    private string CachePath(string fileName)
    {
        var root = Path.GetFullPath(_cacheDirectory);
        var full = Path.GetFullPath(Path.Combine(root, fileName));
        if (!PathUtil.IsParentOf(root, full))
        {
            throw new InvalidOperationException($"头像缓存路径越界：{fileName}");
        }

        return full;
    }

    private string PremiumMissPath(string key) =>
        CachePath("premium-miss-" + key + ".txt");

    private string PremiumUuidPath(string key) =>
        CachePath("premium-uuid-" + key + ".txt");

    private static bool IsFreshFile(string path, TimeSpan lifetime) =>
        File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < lifetime;

    private static string? ReadPremiumUuid(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path).Trim();
            return text.Length == 32 && text.All(Uri.IsHexDigit) ? text : null;
        }
        catch
        {
            return null;
        }
    }

    private void SavePremiumUuid(string path, string uuid)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempPath, uuid);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"写入正版 UUID 缓存失败：{path}", ex);
        }
    }

    private ImageSource? TryGetCachedByKey(string cacheKey)
    {
        if (HeadCache.TryGetValue(cacheKey, out var memory))
        {
            return memory;
        }

        var path = CachePath(cacheKey + ".png");
        if (!IsFreshFile(path, CacheLifetime))
        {
            return null;
        }

        var cached = TryLoadBitmap(path);
        if (cached is not null)
        {
            HeadCache[cacheKey] = cached;
        }

        return cached;
    }

    private static async Task<string?> ResolvePremiumUuidAsync(string username, CancellationToken ct)
    {
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var response = await Http
            .GetAsync(NameLookupUrl + Uri.EscapeDataString(username), requestCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(requestCts.Token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
    }

    private void SaveMiss(string path)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            File.WriteAllText(path, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"写入正版用户名缓存失败：{path}", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string SanitizeCacheKey(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        }

        return builder.ToString().ToLowerInvariant();
    }

    private async Task<ImageSource?> LoadHeadAsync(string profileUrl, string cacheKey, CancellationToken ct)
    {
        if (HeadCache.TryGetValue(cacheKey, out var memory))
        {
            return memory;
        }

        var cachePath = CachePath(cacheKey + ".png");
        var cached = TryLoadBitmap(cachePath);
        if (cached is not null && IsFreshFile(cachePath, CacheLifetime))
        {
            HeadCache[cacheKey] = cached;
            return cached;
        }

        // 无纹理/404/网络失败都记负缓存：每次账号列表刷新都重试会造成请求风暴。
        if (HeadMissUntil.TryGetValue(cacheKey, out var until) && until > DateTime.UtcNow)
        {
            return cached;
        }

        if (IsFreshFile(MissPath(cacheKey), FailureBackoff))
        {
            return cached;
        }

        // 主页和账号页可能同时请求同一账号，共用一个任务，少打几次 Mojang/外置服。
        var task = HeadLookups.GetOrAdd(cacheKey, _ => LoadHeadCoreAsync(profileUrl, cacheKey));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ = task.ContinueWith(
                _ => HeadLookups.TryRemove(new KeyValuePair<string, Task<ImageSource?>>(cacheKey, task)),
                TaskScheduler.Default);
        }
    }

    private async Task<ImageSource?> LoadHeadCoreAsync(string profileUrl, string cacheKey)
    {
        try
        {
            // 共享任务不跟随单个调用方取消，避免一方取消让另一方也拿不到头像。
            var skinUrl = await ResolveSkinUrlAsync(profileUrl, CancellationToken.None).ConfigureAwait(false);
            if (skinUrl is null)
            {
                return RememberMiss(cacheKey);
            }

            var skin = await Http.GetByteArrayAsync(skinUrl, CancellationToken.None).ConfigureAwait(false);
            var head = ComposeHead(skin);
            if (head is null)
            {
                return RememberMiss(cacheKey);
            }

            var cachePath = CachePath(cacheKey + ".png");
            SavePng(head, cachePath);
            HeadCache[cacheKey] = head;
            HeadMissUntil.TryRemove(cacheKey, out _);
            TryDeleteFile(MissPath(cacheKey));
            return head;
        }
        catch (Exception ex)
        {
            _log.Warn($"获取账号头像失败（{cacheKey}）", ex);
            return RememberMiss(cacheKey);
        }
    }

    private string MissPath(string cacheKey) =>
        CachePath("head-miss-" + cacheKey + ".txt");

    private ImageSource? RememberMiss(string cacheKey)
    {
        HeadMissUntil[cacheKey] = DateTime.UtcNow + FailureBackoff;
        SaveMiss(MissPath(cacheKey));
        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MCLauncher-Reborn/6.0");
        return client;
    }

    private static async Task<string?> ResolveSkinUrlAsync(string profileUrl, CancellationToken ct)
    {
        var json = await Http.GetStringAsync(profileUrl, ct).ConfigureAwait(false);
        using var profile = JsonDocument.Parse(json);
        if (!profile.RootElement.TryGetProperty("properties", out var properties))
        {
            return null;
        }

        foreach (var property in properties.EnumerateArray())
        {
            if (!property.TryGetProperty("name", out var name) || name.GetString() != "textures")
            {
                continue;
            }

            if (!property.TryGetProperty("value", out var value) || value.GetString() is not { } base64)
            {
                continue;
            }

            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            using var textures = JsonDocument.Parse(decoded);
            if (textures.RootElement.TryGetProperty("textures", out var bundle) &&
                bundle.TryGetProperty("SKIN", out var skin) &&
                skin.TryGetProperty("url", out var url))
            {
                // Mojang 给的是 http，要换 https 才能走现代 TLS。
                return url.GetString()?.Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);
            }
        }

        return null;
    }

    // 脸在 (8,8)，帽檐覆盖层在 (40,8)，裁出 8×8 头部后由界面最近邻放大。
    private static BitmapSource? ComposeHead(byte[] skinPng)
    {
        using var stream = new MemoryStream(skinPng);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var source = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);

        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width < 16 || height < 16)
        {
            return null;
        }

        var pixels = new byte[width * height * 4];
        source.CopyPixels(pixels, width * 4, 0);

        // 只有 64×64 新格式有帽檐覆盖层，旧版 64×32 同位置是无关像素。
        var hasOverlay = width >= 64 && height >= 64;
        var head = new byte[8 * 8 * 4];
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                int pixel = ((y + 8) * width + (x + 8)) * 4;
                int target = ((y * 8) + x) * 4;
                head[target] = pixels[pixel];
                head[target + 1] = pixels[pixel + 1];
                head[target + 2] = pixels[pixel + 2];
                head[target + 3] = pixels[pixel + 3];

                if (!hasOverlay)
                {
                    continue;
                }

                int overlay = ((y + 8) * width + (x + 40)) * 4;
                int alpha = pixels[overlay + 3];
                if (alpha == 0)
                {
                    continue;
                }

                // 帽檐可能半透明。
                for (var channel = 0; channel < 3; channel++)
                {
                    head[target + channel] = (byte)(((pixels[overlay + channel] * alpha)
                                                    + (head[target + channel] * (255 - alpha))) / 255);
                }

                head[target + 3] = 255;
            }
        }

        var result = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, head, 8 * 4);
        result.Freeze();
        return result;
    }

    private static BitmapFrame? TryLoadBitmap(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    private void SavePng(BitmapSource head, string path)
    {
        // 主页和账号页会并发刷新同一个头像，写临时文件再原子替换，避免 File.Create 冲突。
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            using (var output = File.Create(tempPath))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(head));
                encoder.Save(output);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.Warn($"保存账号头像缓存失败：{path}", ex);

            try
            {
                File.Delete(tempPath);
            }
            catch
            {
            }
        }
    }
}
