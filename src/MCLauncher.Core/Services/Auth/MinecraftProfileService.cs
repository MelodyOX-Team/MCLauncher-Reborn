using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;

namespace MCLauncher.Core.Services.Auth;

public enum SkinVariant
{
    Classic,
    Slim,
}

public sealed class MinecraftCape
{
    public required string Id { get; init; }

    public required string Url { get; init; }

    public string? Alias { get; init; }

    public bool IsActive { get; init; }
}

public sealed class MinecraftSkinProfile
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? SkinUrl { get; init; }

    public SkinVariant SkinVariant { get; init; }

    public IReadOnlyList<MinecraftCape> Capes { get; init; } = Array.Empty<MinecraftCape>();

    public MinecraftCape? ActiveCape => Capes.FirstOrDefault(cape => cape.IsActive);
}

public sealed class MinecraftProfileException : Exception
{
    public MinecraftProfileException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

public sealed class MinecraftProfileService
{
    private const string ApiBase = "https://api.minecraftservices.com";

    private readonly HttpDownloader _downloader;
    private readonly ILogger _log;

    public MinecraftProfileService(HttpDownloader downloader, ILogger log)
    {
        _downloader = downloader;
        _log = log;
    }

    public async Task<MinecraftSkinProfile> GetProfileAsync(Account account, CancellationToken ct = default)
    {
        EnsureMicrosoft(account);

        string json;
        try
        {
            json = await _downloader
                .RequestStringAsync(
                    $"{ApiBase}/minecraft/profile",
                    HttpMethod.Get,
                    null,
                    null,
                    AuthHeaders(account),
                    ct)
                .ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw new MinecraftProfileException(Describe(ex, "读取皮肤与披风失败"), ex);
        }

        try
        {
            return ParseProfile(json);
        }
        catch (JsonException ex)
        {
            throw new MinecraftProfileException("服务器返回的档案格式无法解析", ex);
        }
    }

    // 必须是 64×64 或 64×32 的 PNG
    public async Task UploadSkinAsync(
        Account account,
        byte[] png,
        SkinVariant variant,
        CancellationToken ct = default)
    {
        EnsureMicrosoft(account);

        if (png.Length == 0)
        {
            throw new MinecraftProfileException("皮肤文件为空");
        }

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "skin.png");
        form.Add(
            new StringContent(variant == SkinVariant.Slim ? "SLIM" : "CLASSIC"),
            "variant");

        try
        {
            await _downloader
                .RequestContentAsync(
                    $"{ApiBase}/minecraft/profile/skins",
                    HttpMethod.Post,
                    form,
                    AuthHeaders(account),
                    ct)
                .ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw new MinecraftProfileException(Describe(ex, "上传皮肤失败"), ex);
        }

        _log.Info($"已上传皮肤：{account.Name}（{variant}）");
    }

    public async Task ResetSkinAsync(Account account, CancellationToken ct = default)
    {
        EnsureMicrosoft(account);

        try
        {
            await _downloader
                .RequestStringAsync(
                    $"{ApiBase}/minecraft/profile/skins",
                    HttpMethod.Delete,
                    null,
                    null,
                    AuthHeaders(account),
                    ct)
                .ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw new MinecraftProfileException(Describe(ex, "恢复默认皮肤失败"), ex);
        }

        _log.Info($"已恢复默认皮肤：{account.Name}");
    }

    public async Task SetCapeAsync(Account account, string? capeId, CancellationToken ct = default)
    {
        EnsureMicrosoft(account);

        try
        {
            if (string.IsNullOrWhiteSpace(capeId))
            {
                await _downloader
                    .RequestStringAsync(
                        $"{ApiBase}/minecraft/profile/capes/active",
                        HttpMethod.Delete,
                        null,
                        null,
                        AuthHeaders(account),
                        ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await _downloader
                    .RequestStringAsync(
                        $"{ApiBase}/minecraft/profile/capes/active",
                        HttpMethod.Put,
                        JsonSerializer.Serialize(new { capeId }),
                        "application/json",
                        AuthHeaders(account),
                        ct)
                    .ConfigureAwait(false);
            }
        }
        catch (HttpApiException ex)
        {
            throw new MinecraftProfileException(Describe(ex, "更换披风失败"), ex);
        }
    }

    public Task<byte[]> DownloadTextureAsync(string url, CancellationToken ct = default) =>
        _downloader.GetBytesAsync(url, ct);

    private static void EnsureMicrosoft(Account account)
    {
        if (!account.IsMicrosoft)
        {
            throw new MinecraftProfileException("只有微软账户支持更换皮肤与披风");
        }

        if (string.IsNullOrWhiteSpace(account.AccessToken))
        {
            throw new MinecraftProfileException("该账号没有可用的登录令牌，请重新登录");
        }
    }

    private static IReadOnlyDictionary<string, string> AuthHeaders(Account account) =>
        new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer " + account.AccessToken,
        };

    private static MinecraftSkinProfile ParseProfile(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // 根节点不是对象时 TryGetProperty 会抛 InvalidOperationException（外层只兜 JsonException）。
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new MinecraftProfileException("玩家档案返回的内容不是 JSON 对象");
        }

        string? skinUrl = null;
        var variant = SkinVariant.Classic;

        if (root.TryGetProperty("skins", out var skins) && skins.ValueKind == JsonValueKind.Array)
        {
            JsonElement? selected = null;
            foreach (var skin in skins.EnumerateArray())
            {
                selected ??= skin;
                if (skin.TryGetProperty("state", out var state) &&
                    string.Equals(state.GetString(), "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    selected = skin;
                    break;
                }
            }

            if (selected is { } entry)
            {
                skinUrl = entry.TryGetProperty("url", out var url) ? url.GetString() : null;
                if (entry.TryGetProperty("variant", out var variantElement) &&
                    string.Equals(variantElement.GetString(), "SLIM", StringComparison.OrdinalIgnoreCase))
                {
                    variant = SkinVariant.Slim;
                }
            }
        }

        var capes = new List<MinecraftCape>();
        if (root.TryGetProperty("capes", out var capesElement) && capesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var cape in capesElement.EnumerateArray())
            {
                var id = cape.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                var url = cape.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                capes.Add(new MinecraftCape
                {
                    Id = id!,
                    Url = url!,
                    Alias = cape.TryGetProperty("alias", out var aliasElement) ? aliasElement.GetString() : null,
                    IsActive = cape.TryGetProperty("state", out var stateElement) &&
                               string.Equals(stateElement.GetString(), "ACTIVE", StringComparison.OrdinalIgnoreCase),
                });
            }
        }

        return new MinecraftSkinProfile
        {
            Id = root.TryGetProperty("id", out var profileId) ? profileId.GetString() ?? string.Empty : string.Empty,
            Name = root.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
            SkinUrl = skinUrl,
            SkinVariant = variant,
            Capes = capes,
        };
    }

    private static string Describe(HttpApiException ex, string fallback)
    {
        var (code, detail) = ReadError(ex.ResponseBody);

        return ex.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "登录已失效，请重新登录微软账户后再试",
            HttpStatusCode.Forbidden => "该微软账户没有修改皮肤或披风的权限",
            HttpStatusCode.TooManyRequests => "操作过于频繁，请稍后再试",
            HttpStatusCode.BadRequest => code switch
            {
                "INVALID_SKIN" => "皮肤文件无效：请使用 64×64（或 64×32）的 PNG",
                "INVALID_CAPE" => "披风 ID 无效，可能该披风已不属于此账号",
                _ => string.IsNullOrWhiteSpace(detail) ? fallback : $"{fallback}：{detail}",
            },
            _ => $"{fallback}（HTTP {(int)ex.StatusCode}）" +
                 (string.IsNullOrWhiteSpace(detail) ? string.Empty : $"：{detail}"),
        };
    }

    private static (string? Code, string? Detail) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            // 响应体可能是数组或字段类型异常，不能直接 GetString，否则会替换掉原始 HttpApiException。
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var code = ReadStringProperty(root, "errorType");
            var detail = ReadStringProperty(root, "errorMessage") ?? ReadStringProperty(root, "error");
            return (code, detail);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private static string? ReadStringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
