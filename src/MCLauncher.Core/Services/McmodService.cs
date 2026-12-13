using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Services;

public sealed record McmodSearchItem(
    int Id,
    string Kind,
    string Title,
    string ChineseName,
    string EnglishName,
    string Abbreviation,
    string Url);

public sealed record McmodProjectLinks(string? CurseForgeSlug, string? ModrinthSlug)
{
    public static McmodProjectLinks Empty { get; } = new(null, null);

    public bool HasAnySlug =>
        !string.IsNullOrWhiteSpace(CurseForgeSlug) || !string.IsNullOrWhiteSpace(ModrinthSlug);
}

// MC百科没有公开 API：只在用户主动用中文搜索时请求一次搜索页，
// 并做全局串行、最小间隔与结果缓存，避免给站点造成压力。
public sealed class McmodService
{
    private const string SearchUrl = "https://search.mcmod.cn/s?key=";

    private const string UserAgent =
        "MCLauncher-Reborn (+https://github.com/MelodyOX-Team/MCLauncher-Reborn)";

    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(1200);

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);

    private const int CacheLimit = 200;

    private static readonly HttpClient Http = CreateHttpClient();

    // 每个结果项里第一个指向 /class/{id} 或 /modpack/{id} 的链接就是标题链接。
    private static readonly Regex ResultPattern = new(
        "<a[^>]+href=\"[^\"]*?/(class|modpack)/(\\d+)\\.html\"[^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static readonly Regex TagPattern = new("<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex AbbreviationPattern = new(@"^\[([^\]]+)\]\s*", RegexOptions.Compiled);

    private static readonly Regex EnglishNamePattern = new(@"\(([^()]*)\)\s*$", RegexOptions.Compiled);

    // MC百科把外部链接编码成 link.mcmod.cn/target/{base64url}。
    private static readonly Regex TargetLinkPattern = new(
        "link\\.mcmod\\.cn/target/([A-Za-z0-9_\\-=]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProjectLinksEntry> _linkCache = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;

    public McmodService(ILogger log)
    {
        _log = log;
    }

    public async Task<IReadOnlyList<McmodSearchItem>> SearchAsync(string keyword, CancellationToken ct)
    {
        var key = (keyword ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return Array.Empty<McmodSearchItem>();
        }

        if (TryGetCached(key, out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 排队期间可能已经有同关键词的结果，直接复用。
            if (TryGetCached(key, out cached))
            {
                return cached;
            }

            await WaitForTurnAsync(ct).ConfigureAwait(false);
            var html = await FetchHtmlAsync(SearchUrl + Uri.EscapeDataString(key), ct).ConfigureAwait(false);
            var items = ParseSearchResults(html);

            lock (_cache)
            {
                if (_cache.Count >= CacheLimit)
                {
                    _cache.Clear();
                }

                _cache[key] = new CacheEntry(items, DateTimeOffset.UtcNow + CacheLifetime);
            }

            return items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            _log.Warn("MC百科搜索失败，已跳过中文名匹配", ex);
            return Array.Empty<McmodSearchItem>();
        }
        finally
        {
            _gate.Release();
        }
    }

    // 详情页只在需要精确匹配时抓一次，结果同样缓存并共用限流。
    public async Task<McmodProjectLinks> GetProjectLinksAsync(McmodSearchItem item, CancellationToken ct)
    {
        if (TryGetCachedLinks(item.Url, out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetCachedLinks(item.Url, out cached))
            {
                return cached;
            }

            await WaitForTurnAsync(ct).ConfigureAwait(false);
            var html = await FetchHtmlAsync(item.Url, ct).ConfigureAwait(false);
            var links = ParseProjectLinks(html);

            lock (_linkCache)
            {
                if (_linkCache.Count >= CacheLimit)
                {
                    _linkCache.Clear();
                }

                _linkCache[item.Url] = new ProjectLinksEntry(links, DateTimeOffset.UtcNow + CacheLifetime);
            }

            return links;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            _log.Warn($"MC百科项目页读取失败：{item.Url}", ex);
            return McmodProjectLinks.Empty;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static McmodProjectLinks ParseProjectLinks(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return McmodProjectLinks.Empty;
        }

        string? curseForgeSlug = null;
        string? modrinthSlug = null;

        foreach (Match match in TargetLinkPattern.Matches(html))
        {
            var url = DecodeTargetLink(match.Groups[1].Value);
            if (url is null)
            {
                continue;
            }

            if (curseForgeSlug is null && TryGetCurseForgeSlug(url, out var curseForge))
            {
                curseForgeSlug = curseForge;
            }
            else if (modrinthSlug is null && TryGetModrinthSlug(url, out var modrinth))
            {
                modrinthSlug = modrinth;
            }

            if (curseForgeSlug is not null && modrinthSlug is not null)
            {
                break;
            }
        }

        return new McmodProjectLinks(curseForgeSlug, modrinthSlug);
    }

    private bool TryGetCachedLinks(string url, out McmodProjectLinks links)
    {
        lock (_linkCache)
        {
            if (_linkCache.TryGetValue(url, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
            {
                links = entry.Links;
                return true;
            }
        }

        links = McmodProjectLinks.Empty;
        return false;
    }

    private async Task WaitForTurnAsync(CancellationToken ct)
    {
        var wait = MinRequestInterval - (DateTimeOffset.UtcNow - _lastRequestAt);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        _lastRequestAt = DateTimeOffset.UtcNow;
    }

    private static async Task<string> FetchHtmlAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");

        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? DecodeTargetLink(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2:
                base64 += "==";
                break;
            case 3:
                base64 += "=";
                break;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool TryGetCurseForgeSlug(string url, out string slug)
    {
        slug = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !(uri.Host.Equals("curseforge.com", StringComparison.OrdinalIgnoreCase)
                 || uri.Host.EndsWith(".curseforge.com", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 3
            || !segments[0].Equals("minecraft", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        slug = segments[2];
        return slug.Length > 0;
    }

    private static bool TryGetModrinthSlug(string url, out string slug)
    {
        slug = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Host.Equals("modrinth.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2)
        {
            return false;
        }

        slug = segments[1];
        return slug.Length > 0;
    }

    public bool TryGetCached(string keyword, out IReadOnlyList<McmodSearchItem> items)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(keyword.Trim(), out var entry)
                && entry.ExpiresAt > DateTimeOffset.UtcNow)
            {
                items = entry.Items;
                return true;
            }
        }

        items = Array.Empty<McmodSearchItem>();
        return false;
    }

    public static IReadOnlyList<McmodSearchItem> ParseSearchResults(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return Array.Empty<McmodSearchItem>();
        }

        var items = new List<McmodSearchItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 先按结果项切块，避免某个结果项没有有效链接时跨到下一项错配。
        // 第 0 块是页面头部，不是搜索结果。
        var blocks = html.Split(
            "<div class=\"result-item\">",
            StringSplitOptions.None);

        for (var index = 1; index < blocks.Length; index++)
        {
            var match = ResultPattern.Match(blocks[index]);
            if (!match.Success)
            {
                continue;
            }

            if (!int.TryParse(match.Groups[2].Value, out var id) || id <= 0)
            {
                continue;
            }

            var kind = match.Groups[1].Value.ToLowerInvariant() == "modpack" ? "modpack" : "class";
            if (!seen.Add(kind + ":" + id))
            {
                continue;
            }

            var rawTitle = CleanTitle(match.Groups[3].Value);
            if (rawTitle.Length == 0)
            {
                continue;
            }

            var abbreviation = string.Empty;
            var abbrMatch = AbbreviationPattern.Match(rawTitle);
            if (abbrMatch.Success)
            {
                abbreviation = abbrMatch.Groups[1].Value.Trim();
                rawTitle = rawTitle[abbrMatch.Length..].Trim();
            }

            var englishName = string.Empty;
            var chineseName = rawTitle;
            var englishMatch = EnglishNamePattern.Match(rawTitle);
            if (englishMatch.Success)
            {
                var candidate = englishMatch.Groups[1].Value.Trim();
                var chinesePart = rawTitle[..englishMatch.Index].Trim();
                if (candidate.Length > 0 && !ContainsChinese(candidate))
                {
                    englishName = candidate;
                    if (chinesePart.Length > 0)
                    {
                        chineseName = chinesePart;
                    }
                }
            }

            var title = chineseName;
            if (englishName.Length > 0)
            {
                title += " (" + englishName + ")";
            }

            if (abbreviation.Length > 0)
            {
                title = "[" + abbreviation + "] " + title;
            }

            items.Add(new McmodSearchItem(
                id,
                kind,
                title,
                chineseName,
                englishName,
                abbreviation,
                $"https://www.mcmod.cn/{kind}/{id}.html"));
        }

        return items;
    }

    public static bool ContainsChinese(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch >= '\u4e00' && ch <= '\u9fff')
            {
                return true;
            }
        }

        return false;
    }

    private static string CleanTitle(string html)
    {
        var text = TagPattern.Replace(html, string.Empty);
        text = WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
    }

    private sealed record CacheEntry(IReadOnlyList<McmodSearchItem> Items, DateTimeOffset ExpiresAt);

    private sealed record ProjectLinksEntry(McmodProjectLinks Links, DateTimeOffset ExpiresAt);
}
