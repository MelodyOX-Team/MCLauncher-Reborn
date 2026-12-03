using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// 清单必须用 version_manifest_v2.json；每个版本的 JSON 地址只能取清单条目的 url，不能自己拼
public sealed class VersionManifestService
{
    public const string ManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);

    private readonly HttpDownloader _downloader;
    private readonly DownloadSourceResolver _resolver;
    private readonly ILogger _log;
    private readonly string _cacheFile;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private VersionManifest? _manifest;

    public VersionManifestService(
        HttpDownloader downloader,
        DownloadSourceResolver resolver,
        ILogger log,
        string cacheDirectory)
    {
        _downloader = downloader;
        _resolver = resolver;
        _log = log;
        _cacheFile = Path.Combine(cacheDirectory, "version_manifest_v2.json");
    }

    public VersionManifest? Cached => _manifest;

    public async Task<VersionManifest> GetAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _manifest is not null)
            {
                return _manifest;
            }

            if (!forceRefresh && TryReadDiskCache(allowStale: false, out var cached))
            {
                _manifest = cached;
                return cached;
            }

            try
            {
                var text = await _downloader
                    .GetStringRaceAsync(_resolver.Resolve(ManifestUrl, DownloadUrlKind.Metadata), ct)
                    .ConfigureAwait(false);

                var manifest = JsonUtil.Deserialize<VersionManifest>(text)
                               ?? throw new InvalidDataException("版本清单反序列化结果为空");

                if (manifest.Versions.Count == 0)
                {
                    throw new InvalidDataException("版本清单里没有任何版本条目");
                }

                _manifest = manifest;
                WriteDiskCache(text);
                _log.Info($"已获取版本清单：共 {manifest.Versions.Count} 个版本，最新正式版 {manifest.Latest.Release}");
                return manifest;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (TryReadDiskCache(allowStale: true, out var stale))
                {
                    _log.Warn("版本清单更新失败，已退回本地缓存", ex);
                    _manifest = stale;
                    return stale;
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VersionManifestEntry?> FindAsync(string id, CancellationToken ct = default)
    {
        var manifest = await GetAsync(ct: ct).ConfigureAwait(false);
        var entry = Find(manifest, id);
        if (entry is not null)
        {
            return entry;
        }

        _log.Info($"清单里没有 {id}，强制刷新后重试");
        manifest = await GetAsync(forceRefresh: true, ct).ConfigureAwait(false);
        return Find(manifest, id);
    }

    public async Task<string> GetVersionJsonTextAsync(VersionManifestEntry entry, CancellationToken ct = default)
    {
        if (entry.Url is null)
        {
            throw new InvalidOperationException($"版本 {entry.Id} 在清单里没有 url");
        }

        // 清单条目带 JSON 的 SHA-1，对不上说明被镜像或中间人改过。竞速拿到的文本校验失败时
        // 无法知道是哪个源坏了，所以改成串行：下载 → 校验 → 失败换下一个源。
        if (string.IsNullOrWhiteSpace(entry.Sha1))
        {
            throw new InvalidDataException($"版本 {entry.Id} 在清单里没有 SHA-1，无法校验 JSON");
        }

        var candidates = _resolver.Resolve(entry.Url, DownloadUrlKind.Metadata);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException($"版本 {entry.Id} 的 JSON 没有可用的下载源");
        }

        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var text = await _downloader
                    .GetStringAsync(new[] { candidate }, ct)
                    .ConfigureAwait(false);

                // UTF-8 BOM 会改变内容字节，校验前先去掉
                text = text.TrimStart('\uFEFF');

                var actual = HashUtil.Sha1OfString(text);
                if (string.Equals(actual, entry.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    return text;
                }

                lastError = new InvalidDataException(
                    $"版本 {entry.Id} 的 JSON 校验失败（源：{candidate.SourceName}，期望 {entry.Sha1}，实际 {actual}）");
                _log.Warn(lastError.Message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _log.Warn($"从 {candidate.SourceName} 获取版本 {entry.Id} 的 JSON 失败", ex);
            }
        }

        throw new InvalidDataException(
            $"版本 {entry.Id} 的 JSON 无法从任何源获取或校验失败", lastError);
    }

    public async Task<GameVersionJson> GetVersionJsonAsync(VersionManifestEntry entry, CancellationToken ct = default)
    {
        var text = await GetVersionJsonTextAsync(entry, ct).ConfigureAwait(false);
        var json = JsonUtil.Deserialize<GameVersionJson>(text)
                   ?? throw new InvalidDataException($"版本 {entry.Id} 的 JSON 解析失败");

        json.Id ??= entry.Id;
        return json;
    }

    public void Invalidate() => _manifest = null;

    private static VersionManifestEntry? Find(VersionManifest manifest, string id) =>
        manifest.Versions.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));

    private bool TryReadDiskCache(bool allowStale, out VersionManifest manifest)
    {
        manifest = new VersionManifest();

        try
        {
            if (!File.Exists(_cacheFile))
            {
                return false;
            }

            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(_cacheFile);
            if (!allowStale && age > CacheLifetime)
            {
                _log.Trace($"版本清单缓存已过期（{age.TotalMinutes:0} 分钟），将重新获取");
                return false;
            }

            var cached = JsonUtil.DeserializeFromFile<VersionManifest>(_cacheFile);
            if (cached is null || cached.Versions.Count == 0)
            {
                return false;
            }

            manifest = cached;
            _log.Trace($"使用本地缓存的版本清单（{age.TotalMinutes:0} 分钟前）：{_cacheFile}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"版本清单缓存不可用：{_cacheFile}", ex);
            return false;
        }
    }

    private void WriteDiskCache(string text)
    {
        try
        {
            PathUtil.EnsureParentDirectory(_cacheFile);
            File.WriteAllText(_cacheFile, text, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            _log.Warn($"版本清单缓存写入失败：{_cacheFile}", ex);
        }
    }
}
