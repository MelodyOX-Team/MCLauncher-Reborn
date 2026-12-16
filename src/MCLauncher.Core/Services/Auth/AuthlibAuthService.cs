using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;

namespace MCLauncher.Core.Services.Auth;

public sealed class AuthlibAuthException : Exception
{
    public AuthlibAuthException(string message, Exception? inner = null, string? errorCode = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }

    // 用来区分「账号确实被拒绝」和「这次响应读不懂」，不能只看消息
    public string? ErrorCode { get; }
}

public sealed class AuthServerMetadata
{
    public required string RawJson { get; init; }

    public string? Name { get; init; }

    public string? Homepage { get; init; }

    public string? Register { get; init; }
}

public sealed class AuthlibAuthService
{
    private readonly HttpDownloader _downloader;
    private readonly ILogger _log;

    public AuthlibAuthService(HttpDownloader downloader, ILogger log)
    {
        _downloader = downloader;
        _log = log;
    }

    // 必须 HTTPS；只有 localhost / 回环地址允许 HTTP
    public static bool IsSecureServerUrl(string? url, out Uri? uri)
    {
        uri = null;

        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme == Uri.UriSchemeHttps)
        {
            uri = parsed;
            return true;
        }

        if (parsed.Scheme == Uri.UriSchemeHttp
            && (parsed.IsLoopback
                || parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    public static string RequireSecureServerUrl(string url)
    {
        if (!IsSecureServerUrl(url, out _))
        {
            throw new AuthlibAuthException(
                "认证服务器地址必须使用 https（本机调试可用 http://localhost）。");
        }

        return NormalizeUrl(url);
    }

    public async Task<AuthServerMetadata> FetchMetadataAsync(string apiRoot, CancellationToken ct = default)
    {
        var root = RequireSecureServerUrl(apiRoot);

        string json;
        try
        {
            json = await _downloader
                .RequestStringAsync(root, HttpMethod.Get, null, null, null, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (HttpApiException ex)
        {
            throw new AuthlibAuthException($"无法访问认证服务器（HTTP {(int)ex.StatusCode}）：{root}", ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AuthlibAuthException($"无法访问认证服务器：{root}", ex);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var type = document.RootElement;
            if (type.ValueKind != JsonValueKind.Object)
            {
                throw new AuthlibAuthException("这个地址不是有效的 authlib-injector 认证服务器（返回内容不是 JSON 对象）");
            }

            if (!type.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
            {
                throw new AuthlibAuthException("这个地址不是有效的 authlib-injector 认证服务器（缺少 meta）");
            }

            string? homepage = null;
            string? register = null;
            if (meta.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object)
            {
                homepage = ReadStringProperty(links, "homepage");
                register = ReadStringProperty(links, "register");
            }

            return new AuthServerMetadata
            {
                RawJson = json,
                Name = ReadStringProperty(meta, "serverName"),
                Homepage = homepage,
                Register = register,
            };
        }
        catch (JsonException ex)
        {
            throw new AuthlibAuthException("认证服务器返回的内容不是有效 JSON", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new AuthlibAuthException("认证服务器返回的元数据格式不正确", ex);
        }
    }

    // 元数据字段可能不是字符串，只有真正为 String 时才读取，其余按缺失处理。
    private static string? ReadStringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public async Task<Account> LoginAsync(
        AuthServerEntry server,
        string username,
        string password,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new AuthlibAuthException("用户名不能为空");
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new AuthlibAuthException("密码不能为空");
        }

        var root = RequireSecureServerUrl(server.Url);
        var clientToken = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.Serialize(new
        {
            agent = new { name = "Minecraft", version = 1 },
            username = username.Trim(),
            password,
            clientToken,
            requestUser = false,
        });

        var json = await PostAsync($"{root}/authserver/authenticate", payload, "登录", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var response = JsonSerializer.Deserialize<YggdrasilAuthResponse>(json)
                       ?? throw new AuthlibAuthException("认证服务器响应无法解析");

        if (string.IsNullOrWhiteSpace(response.AccessToken))
        {
            throw new AuthlibAuthException("认证服务器没有返回访问令牌");
        }

        var profile = response.SelectedProfile
                      ?? response.AvailableProfiles?.FirstOrDefault();

        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
        {
            throw new AuthlibAuthException("该账号没有可用的 Minecraft 角色");
        }

        var account = new Account
        {
            Kind = AccountKind.External,
            Name = profile.Name!,
            Uuid = profile.Id!.ToLowerInvariant(),
            AccessToken = response.AccessToken,
            ClientToken = string.IsNullOrWhiteSpace(response.ClientToken) ? clientToken : response.ClientToken,
            AuthServer = root,
            AuthServerName = server.Name,
        };

        _log.Info($"外置登录成功：{account.Name}（{account.AuthServerName}，{account.Uuid}）");
        return account;
    }

    public async Task<bool> ValidateAsync(Account account, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account.AuthServer) || string.IsNullOrWhiteSpace(account.ClientToken))
        {
            return false;
        }

        if (!IsSecureServerUrl(account.AuthServer, out _))
        {
            _log.Warn($"认证服务器地址不是 HTTPS，已跳过令牌校验：{account.AuthServer}");
            return false;
        }

        var payload = JsonSerializer.Serialize(new
        {
            accessToken = account.AccessToken,
            clientToken = account.ClientToken,
        });

        try
        {
            await _downloader
                .PostJsonAsync($"{NormalizeUrl(account.AuthServer!)}/authserver/validate", payload, null, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return true;
        }
        catch (HttpApiException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            // 取消不是「令牌无效」，吞掉会让调用方拿已取消的令牌继续刷新
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("校验外置登录令牌失败", ex);
            return false;
        }
    }

    public async Task<Account> RefreshAsync(Account account, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account.AuthServer) || string.IsNullOrWhiteSpace(account.ClientToken))
        {
            throw new AuthlibAuthException("外置登录信息不完整，请重新登录");
        }

        var root = RequireSecureServerUrl(account.AuthServer!);

        var payload = JsonSerializer.Serialize(new
        {
            accessToken = account.AccessToken,
            clientToken = account.ClientToken,
            requestUser = false,
        });

        string json;
        try
        {
            json = await _downloader
                .PostJsonAsync($"{root}/authserver/refresh", payload, null, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (HttpApiException ex)
        {
            throw MapAuthError(ex, "外置登录已失效，请重新登录", AuthStage.Refresh);
        }

        var response = JsonSerializer.Deserialize<YggdrasilAuthResponse>(json)
                       ?? throw new AuthlibAuthException("认证服务器响应无法解析");

        if (string.IsNullOrWhiteSpace(response.AccessToken))
        {
            throw new AuthlibAuthException("外置登录已失效，请重新登录");
        }

        // 返回新实例，别原地改传入的 Account，否则刷新失败时回滚不了
        var refreshed = new Account
        {
            Kind = account.Kind,
            Name = account.Name,
            Uuid = account.Uuid,
            AccessToken = response.AccessToken,
            Xuid = account.Xuid,
            XboxName = account.XboxName,
            RefreshToken = account.RefreshToken,
            AuthServer = account.AuthServer,
            AuthServerName = account.AuthServerName,
            ClientToken = string.IsNullOrWhiteSpace(response.ClientToken) ? account.ClientToken : response.ClientToken,
            ExpiresAt = account.ExpiresAt,
            IsDisabled = account.IsDisabled,
            DisabledReason = account.DisabledReason,
            ClientId = account.ClientId,
        };

        var profile = response.SelectedProfile ?? response.AvailableProfiles?.FirstOrDefault();
        if (profile?.Id is { Length: > 0 } id && profile.Name is { Length: > 0 } name)
        {
            refreshed.Uuid = id.ToLowerInvariant();
            refreshed.Name = name;
        }

        _log.Info($"外置登录令牌已续期：{refreshed.Name}（{refreshed.AuthServerName}）");
        return refreshed;
    }

    public async Task<Account> EnsureValidAsync(Account account, CancellationToken ct = default)
    {
        if (await ValidateAsync(account, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            return account;
        }

        var refreshed = await RefreshAsync(account, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return refreshed;
    }

    public static string NormalizeUrl(string url) => url.Trim().TrimEnd('/');

    private async Task<string> PostAsync(string url, string payload, string stage, CancellationToken ct)
    {
        try
        {
            var json = await _downloader.PostJsonAsync(url, payload, null, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return json;
        }
        catch (HttpApiException ex)
        {
            throw MapAuthError(ex, $"外置{stage}失败", AuthStage.Login);
        }
    }

    private enum AuthStage
    {
        Login,

        Refresh,
    }

    private static AuthlibAuthException MapAuthError(HttpApiException ex, string fallback, AuthStage stage)
    {
        var message = fallback;
        var code = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(ex.ResponseBody ?? string.Empty);
            var root = document.RootElement;

            // 认证服务器返回数组/字符串时 TryGetProperty 会抛 InvalidOperationException，
            // 那会把原始的 HttpApiException 替换掉，此处必须只看对象。
            if (root.ValueKind == JsonValueKind.Object)
            {
                code = ReadStringProperty(root, "error") ?? string.Empty;
                var errorMessage = ReadStringProperty(root, "errorMessage");
                if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    message = errorMessage!;
                }
            }
        }
        catch (Exception parseEx) when (parseEx is JsonException or InvalidOperationException)
        {
        }

        message = code switch
        {
            // 仅登录场景的 ForbiddenOperationException 代表用户名或密码错误；
            // 刷新失败时保留「外置登录已失效」提示或服务端原始错误信息，别把用户引去核对密码。
            "ForbiddenOperationException" when stage == AuthStage.Login => "用户名或密码错误，或该账号不存在",
            "IllegalArgumentException" => string.IsNullOrWhiteSpace(message) ? "登录参数不合法" : message,
            _ => message,
        };

        return new AuthlibAuthException(
            message, ex, string.IsNullOrWhiteSpace(code) ? null : code);
    }

    private sealed class YggdrasilAuthResponse
    {
        [JsonPropertyName("accessToken")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("clientToken")]
        public string? ClientToken { get; set; }

        [JsonPropertyName("selectedProfile")]
        public YggdrasilProfile? SelectedProfile { get; set; }

        [JsonPropertyName("availableProfiles")]
        public List<YggdrasilProfile>? AvailableProfiles { get; set; }
    }

    private sealed class YggdrasilProfile
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }
}
