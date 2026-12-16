using System.Net;
using System.Text.Json;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services.Auth;

// 换链顺序不能乱：设备码 → MSA → Xbox Live → XSTS（拿 uhs）→ login_with_xbox → 所有权 → profile
// XErr 2148916227/33/35/38 分别是封禁 / 无 Xbox 档案 / 地区不支持 / 未成年
public sealed class MicrosoftAuthService
{
    private const long XErrBanned = 2148916227;
    private const long XErrNoXboxAccount = 2148916233;
    private const long XErrRegionBlocked = 2148916235;
    private const long XErrChildAccount = 2148916238;

    private readonly HttpDownloader _downloader;
    private readonly ConfigService _config;
    private readonly ILogger _log;

    public MicrosoftAuthService(HttpDownloader downloader, ConfigService config, ILogger log)
    {
        _downloader = downloader;
        _config = config;
        _log = log;
    }

    public string? ClientId => _config.ResolveMsClientId();

    public bool IsConfigured => ClientId is not null;

    public async Task<Account> RefreshAsync(
        Account account,
        IProgress<MsAuthProgress>? progress = null,
        CancellationToken ct = default)
    {
        var clientId = account.ClientId ?? ClientId
                       ?? throw new MsAuthException(MsAuthFailure.NotConfigured, "尚未配置微软客户端 ID");

        if (string.IsNullOrWhiteSpace(account.RefreshToken))
        {
            throw new MsAuthException(MsAuthFailure.MustSignInAgain, "没有刷新令牌，需要重新登录");
        }

        Report(progress, "刷新令牌", "正在用刷新令牌续期");

        var token = await RequestTokenAsync(
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["refresh_token"] = account.RefreshToken!,
                ["grant_type"] = "refresh_token",
                ["scope"] = MsAuthEndpoints.Scope,
            },
            ct).ConfigureAwait(false);

        // 刷新响应可能不带新的 refresh_token，得保留旧的
        token.RefreshToken ??= account.RefreshToken;

        return await WalkChainAsync(token, clientId, progress, ct).ConfigureAwait(false);
    }

    public async Task<Account> EnsureFreshAsync(
        Account account,
        TimeSpan margin,
        IProgress<MsAuthProgress>? progress = null,
        CancellationToken ct = default)
    {
        // 旧迁移账号可能带着过期的 token 却没有 ExpiresAt；未知一律视为过期，强制刷新。
        if (!account.IsMicrosoft || (account.ExpiresAt is not null && !account.IsExpired(margin)))
        {
            return account;
        }

        _log.Info("微软令牌即将过期，自动刷新");
        return await RefreshAsync(account, progress, ct).ConfigureAwait(false);
    }

    public string DescribeSetup()
        => "启动器会打开浏览器并显示一次性验证码，确认授权后自动完成登录。";

    public async Task<Account> LoginWithDeviceCodeAsync(
        IProgress<MsDeviceCodePrompt>? prompt,
        IProgress<MsAuthProgress>? progress = null,
        CancellationToken ct = default)
    {
        var clientId = ClientId
                       ?? throw new MsAuthException(MsAuthFailure.NotConfigured, "尚未配置微软客户端 ID");

        Report(progress, "申请设备码", "正在向微软申请一次性登录码");

        string json;
        try
        {
            json = await _downloader.PostFormAsync(
                new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["scope"] = MsAuthEndpoints.Scope,
                },
                MsAuthEndpoints.DeviceCodeUrl,
                ct).ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw MapApiException(ex);
        }

        var device = JsonUtil.Deserialize<MsDeviceCodeResponse>(json)
                     ?? throw new MsAuthException(MsAuthFailure.Unknown, "设备码响应无法解析");

        if (string.IsNullOrWhiteSpace(device.DeviceCode) || string.IsNullOrWhiteSpace(device.UserCode))
        {
            throw new MsAuthException(MsAuthFailure.Unknown, "微软没有返回可用的设备码");
        }

        var verificationUri = string.IsNullOrWhiteSpace(device.VerificationUri)
            ? MsAuthEndpoints.VerificationPage
            : device.VerificationUri!;

        var linkUri = !string.IsNullOrWhiteSpace(device.VerificationUriComplete)
            ? device.VerificationUriComplete!
            : verificationUri;

        prompt?.Report(new MsDeviceCodePrompt
        {
            UserCode = device.UserCode!,
            VerificationUri = verificationUri,
            LinkUri = linkUri,
            Message = device.Message,
            ExpiresInSeconds = device.ExpiresIn,
        });

        // 不能记录 linkUri：VerificationUriComplete 里带一次性 user_code
        _log.Info($"设备码登录已发起，验证地址 {verificationUri}");
        Report(progress, "等待授权", "浏览器已打开登录页，请粘贴验证码并确认授权");

        var interval = TimeSpan.FromSeconds(Math.Max(3, device.Interval));
        var deadline = DateTimeOffset.Now.AddSeconds(device.ExpiresIn > 0 ? device.ExpiresIn : 900);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (DateTimeOffset.Now > deadline)
            {
                throw new MsAuthException(MsAuthFailure.Timeout, "设备码已过期，请重新发起登录。");
            }

            // 得守住微软给的最小间隔，否则会被判 slow_down
            await Task.Delay(interval, ct).ConfigureAwait(false);

            try
            {
                var tokenJson = await _downloader.PostFormAsync(
                    new Dictionary<string, string>
                    {
                        ["client_id"] = clientId,
                        ["device_code"] = device.DeviceCode!,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    },
                    MsAuthEndpoints.TokenUrl,
                    ct).ConfigureAwait(false);

                var token = JsonUtil.Deserialize<MsTokenResponse>(tokenJson)
                            ?? throw new MsAuthException(MsAuthFailure.Unknown, "令牌响应无法解析");

                return await WalkChainAsync(token, clientId, progress, ct).ConfigureAwait(false);
            }
            catch (HttpApiException ex)
            {
                // 未授权时是 HTTP 400 + authorization_pending，这是正常中间态
                switch (ParseOAuthErrorDetail(ex.ResponseBody).Error)
                {
                    case "authorization_pending":
                        continue;

                    case "slow_down":
                        interval += TimeSpan.FromSeconds(5);
                        continue;

                    case "expired_token":
                        throw new MsAuthException(MsAuthFailure.Timeout, "设备码已过期，请重新发起登录。", ex);

                    case "authorization_declined":
                    case "access_denied":
                        throw new MsAuthException(MsAuthFailure.UserCancelled, "你已拒绝授权。", ex);

                    default:
                        throw MapApiException(ex);
                }
            }
        }
    }

    // 错误响应体正常是 OAuth JSON；不是 JSON 时按没有结构化错误处理，保留原有 HTTP 映射。
    private static (string? Error, string? Description) ParseOAuthErrorDetail(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            var response = JsonUtil.Deserialize<MsTokenResponse>(body);
            return (response?.Error, response?.ErrorDescription);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private async Task<Account> WalkChainAsync(
        MsTokenResponse token,
        string clientId,
        IProgress<MsAuthProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token.AccessToken))
        {
            throw new MsAuthException(MsAuthFailure.Unknown, "微软没有返回访问令牌");
        }

        // 记下实际授予的 scope，换链失败时能分清是权限没同意还是账号问题
        _log.Info($"MSA 令牌已获取，实际授予的 scope：{token.Scope ?? "(未返回 scope 字段)"}");

        if (token.Scope is { Length: > 0 } granted
            && !granted.Contains("XboxLive.signin", StringComparison.OrdinalIgnoreCase))
        {
            throw new MsAuthException(
                MsAuthFailure.Unknown,
                $"微软只授予了 scope「{granted}」，其中没有 XboxLive.signin，"
                + "因此无法换取 Xbox 令牌。请在 Azure 应用注册的「API 权限」里确认可以请求 Xbox Live 权限，"
                + "并在「支持的账户类型」里包含个人 Microsoft 账户。");
        }

        Report(progress, "验证 Xbox Live", "正在用微软令牌换取 Xbox Live 令牌");
        var xblToken = await AuthenticateXboxLiveAsync(token.AccessToken!, ct).ConfigureAwait(false);

        Report(progress, "获取 XSTS 令牌", "正在向 Xbox 安全令牌服务申请令牌");
        var (xstsToken, uhs, gamertag) = await AuthorizeXstsAsync(xblToken, ct).ConfigureAwait(false);

        gamertag ??= await FetchGamertagAsync(xblToken, ct).ConfigureAwait(false);

        Report(progress, "登录 Minecraft", "正在用 Xbox 令牌换取 Minecraft 访问令牌");
        var mcToken = await LoginWithXboxAsync(uhs, xstsToken, ct).ConfigureAwait(false);

        Report(progress, "检查游戏所有权", "正在确认该账号是否拥有 Minecraft");
        await EnsureGameOwnershipAsync(mcToken, ct).ConfigureAwait(false);

        Report(progress, "读取玩家档案", "正在获取玩家名与 UUID");
        var profile = await GetProfileAsync(mcToken, ct).ConfigureAwait(false);

        var account = new Account
        {
            Kind = AccountKind.Microsoft,
            Name = profile.Name ?? "Player",
            Uuid = profile.Id ?? string.Empty,
            AccessToken = mcToken,
            Xuid = uhs,
            XboxName = gamertag,
            RefreshToken = token.RefreshToken,
            ExpiresAt = DateTimeOffset.Now.AddSeconds(Math.Max(60, token.ExpiresIn)),
            ClientId = clientId,
        };

        _log.Info($"微软登录成功：{account.Name}（{account.Uuid}）");

        // refresh_token 不是必然返回的（用户拒绝 offline_access、租户策略限制等），
        // 缺了它账号只能用当前 access token 撑到期，之后必须重新登录，这里先留个可查的记录。
        if (string.IsNullOrWhiteSpace(account.RefreshToken))
        {
            _log.Warn($"登录 {account.Name} 时未获得 refresh_token，过期后需要重新登录");
        }
        Report(progress, "完成", $"已登录 {account.Name}");
        return account;
    }

    private async Task<MsTokenResponse> RequestTokenAsync(
        Dictionary<string, string> form,
        CancellationToken ct)
    {
        string json;
        try
        {
            json = await _downloader.PostFormAsync(form, MsAuthEndpoints.TokenUrl, ct).ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw MapApiException(ex);
        }

        var token = JsonUtil.Deserialize<MsTokenResponse>(json)
                    ?? throw new MsAuthException(MsAuthFailure.Unknown, "令牌响应无法解析");

        if (!string.IsNullOrWhiteSpace(token.Error))
        {
            _log.Warn($"令牌端点返回错误：{token.Error} {token.ErrorDescription}");
            throw new MsAuthException(
                token.Error switch
                {
                    "invalid_grant" or "interaction_required" => MsAuthFailure.MustSignInAgain,
                    "authorization_pending" => MsAuthFailure.Timeout,
                    _ => MsAuthFailure.Unknown,
                },
                token.ErrorDescription ?? token.Error!);
        }

        return token;
    }

    // RpsTicket 前缀看令牌来源：v2 端点是 JWT 用 d=，Live SDK 是紧凑令牌用 t=
    // 国内两种都有人踩过，d= 失败就换 t= 再试，两次都失败仍抛第一次的错
    private async Task<string> AuthenticateXboxLiveAsync(string msaToken, CancellationToken ct)
    {
        try
        {
            return await RequestXboxLiveTokenAsync("d=" + msaToken, ct).ConfigureAwait(false);
        }
        catch (MsAuthException first)
        {
            _log.Warn($"Xbox Live 认证用 d= 前缀失败（{first.Failure}），改用 t= 前缀重试一次");

            try
            {
                return await RequestXboxLiveTokenAsync("t=" + msaToken, ct).ConfigureAwait(false);
            }
            catch (MsAuthException)
            {
                throw first;
            }
        }
    }

    private async Task<string> RequestXboxLiveTokenAsync(string rpsTicket, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = rpsTicket,
            },
            RelyingParty = MsAuthEndpoints.XboxLiveRelyingParty,
            TokenType = "JWT",
        });

        try
        {
            var json = await _downloader
                .PostJsonAsync("https://user.auth.xboxlive.com/user/authenticate", payload, null, ct)
                .ConfigureAwait(false);

            var response = JsonUtil.Deserialize<XblTokenResponse>(json);
            return response?.Token
                   ?? throw new MsAuthException(MsAuthFailure.Unknown, "Xbox Live 没有返回令牌");
        }
        catch (HttpApiException ex)
        {
            throw MapXboxFailure(ex);
        }
    }

    private async Task<(string Token, string Uhs, string? Gamertag)> AuthorizeXstsAsync(string xblToken, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken },
            },
            RelyingParty = MsAuthEndpoints.XstsRelyingParty,
            TokenType = "JWT",
        });

        try
        {
            var json = await _downloader
                .PostJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize", payload, null, ct)
                .ConfigureAwait(false);

            var response = JsonUtil.Deserialize<XblTokenResponse>(json)
                           ?? throw new MsAuthException(MsAuthFailure.Unknown, "XSTS 响应无法解析");

            var claims = response.DisplayClaims?.Xui?.FirstOrDefault();
            var uhs = claims?.GetValueOrDefault("uhs");
            var gamertag = claims?.GetValueOrDefault("gtg");
            if (string.IsNullOrWhiteSpace(response.Token) || string.IsNullOrWhiteSpace(uhs))
            {
                throw new MsAuthException(MsAuthFailure.Unknown, "XSTS 没有返回令牌或 uhs");
            }

            return (response.Token!, uhs!, gamertag);
        }
        catch (HttpApiException ex)
        {
            throw MapXboxFailure(ex);
        }
    }

    private async Task<string?> FetchGamertagAsync(string xblToken, CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                Properties = new
                {
                    SandboxId = "RETAIL",
                    UserTokens = new[] { xblToken },
                },
                RelyingParty = MsAuthEndpoints.XboxProfileRelyingParty,
                TokenType = "JWT",
            });

            var json = await _downloader
                .PostJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize", payload, null, ct)
                .ConfigureAwait(false);

            var response = JsonUtil.Deserialize<XblTokenResponse>(json);
            var gamertag = response?.DisplayClaims?.Xui?.FirstOrDefault()?.GetValueOrDefault("gtg");
            return string.IsNullOrWhiteSpace(gamertag) ? null : gamertag;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("获取 Xbox 玩家代号失败（不影响登录）", ex);
            return null;
        }
    }

    private async Task<string> LoginWithXboxAsync(string uhs, string xstsToken, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            identityToken = $"XBL3.0 x={uhs};{xstsToken}",
        });

        try
        {
            var json = await _downloader
                .PostJsonAsync(MsAuthEndpoints.MinecraftLoginUrl, payload, null, ct)
                .ConfigureAwait(false);

            var response = JsonUtil.Deserialize<MinecraftTokenResponse>(json);
            return response?.AccessToken
                   ?? throw new MsAuthException(MsAuthFailure.Unknown, "Minecraft 登录没有返回访问令牌");
        }
        catch (HttpApiException ex)
        {
            throw MapApiException(ex);
        }
    }

    private async Task EnsureGameOwnershipAsync(string mcToken, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + mcToken };

        string json;
        try
        {
            json = await _downloader
                .RequestStringAsync(MsAuthEndpoints.MinecraftEntitlementsUrl, HttpMethod.Get, null, null, headers, ct)
                .ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw MapApiException(ex);
        }

        var entitlements = JsonUtil.Deserialize<MinecraftEntitlements>(json);
        var owned = entitlements?.Items?.Any(item =>
            item.Name is not null
            && (item.Name.StartsWith("product_minecraft", StringComparison.OrdinalIgnoreCase)
                || item.Name.StartsWith("game_minecraft", StringComparison.OrdinalIgnoreCase))) ?? false;

        if (!owned)
        {
            throw new MsAuthException(MsAuthFailure.NoGameOwnership, "该账号没有 Minecraft：Java 版的授权");
        }
    }

    private async Task<MinecraftProfile> GetProfileAsync(string mcToken, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + mcToken };

        string json;
        try
        {
            json = await _downloader
                .RequestStringAsync(MsAuthEndpoints.MinecraftProfileUrl, HttpMethod.Get, null, null, headers, ct)
                .ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            // 404 = 这个账号没有 Minecraft 档案
            throw ex.StatusCode == HttpStatusCode.NotFound
                ? new MsAuthException(MsAuthFailure.NoGameOwnership, "该账号没有 Minecraft 档案", ex)
                : MapApiException(ex);
        }

        var profile = JsonUtil.Deserialize<MinecraftProfile>(json);
        if (profile?.Id is null || profile.Name is null)
        {
            throw new MsAuthException(MsAuthFailure.Unknown, "玩家档案缺少 id 或 name");
        }

        return profile;
    }

    private MsAuthException MapXboxFailure(HttpApiException ex)
    {
        var body = ex.ResponseBody;
        if (!string.IsNullOrWhiteSpace(body))
        {
            XblTokenResponse? parsed = null;
            try
            {
                parsed = JsonUtil.Deserialize<XblTokenResponse>(body);
            }
            catch (JsonException)
            {
            }

            if (parsed is not null && parsed.XErr != 0)
            {
                return parsed.XErr switch
                {
                    XErrBanned => new MsAuthException(MsAuthFailure.AccountBanned, "Xbox 账号被封禁", ex),
                    XErrNoXboxAccount => new MsAuthException(MsAuthFailure.NoXboxAccount, "该账号没有 Xbox 档案", ex),
                    XErrRegionBlocked => new MsAuthException(MsAuthFailure.RegionBlocked, "所在地区不支持 Xbox Live", ex),
                    XErrChildAccount => new MsAuthException(MsAuthFailure.ChildAccount, "未成年账号需要家长授权", ex),
                    _ => new MsAuthException(
                        MsAuthFailure.Unknown,
                        $"Xbox 验证失败：XErr={parsed.XErr} {parsed.Message}（{ex.Url}）",
                        ex),
                };
            }
        }

        return MapApiException(ex);
    }

    private static MsAuthException MapApiException(HttpApiException ex)
    {
        // 403 + "Invalid app registration" 是新应用没进白名单，不是配置写错
        if (ex.ResponseBody is { } rawBody
            && rawBody.Contains("Invalid app registration", StringComparison.OrdinalIgnoreCase))
        {
            return new MsAuthException(MsAuthFailure.AppNotApproved, ex.Message, ex);
        }
        switch (ex.StatusCode)
        {
            case HttpStatusCode.TooManyRequests:
                return new MsAuthException(MsAuthFailure.RateLimited, "请求过于频繁", ex);

            case HttpStatusCode.ServiceUnavailable:
            case HttpStatusCode.BadGateway:
            case HttpStatusCode.GatewayTimeout:
                return new MsAuthException(MsAuthFailure.ServiceUnavailable, "微软服务暂时不可用", ex);

            case HttpStatusCode.Unauthorized when ex.ResponseBody?.Contains("must sign in again", StringComparison.OrdinalIgnoreCase) == true:
                return new MsAuthException(MsAuthFailure.MustSignInAgain, "令牌已失效", ex);
        }

        var body = ex.ResponseBody ?? string.Empty;

        // 令牌端点的 HTTP 错误会把 OAuth error 放在响应体里：refresh_token 过期/被撤销是
        // invalid_grant，交互授权失效是 interaction_required，必须映射成需要重新登录，
        // 否则检查账号时会被当成 Unknown，账号永远不会被标记为失效。
        var (oauthError, oauthDescription) = ParseOAuthErrorDetail(ex.ResponseBody);
        if (oauthError is "invalid_grant" or "interaction_required" or "consent_required" or "login_required")
        {
            var message = string.IsNullOrWhiteSpace(oauthDescription)
                ? "令牌已失效，请重新登录"
                : oauthDescription!;
            return new MsAuthException(MsAuthFailure.MustSignInAgain, message, ex);
        }

        if (body.Contains("must sign in again", StringComparison.OrdinalIgnoreCase))
        {
            return new MsAuthException(MsAuthFailure.MustSignInAgain, "令牌已失效", ex);
        }

        if (body.Contains("ACCOUNT_SUSPENDED", StringComparison.OrdinalIgnoreCase))
        {
            return new MsAuthException(MsAuthFailure.AccountSuspended, "账号已停用", ex);
        }

        return ex.StatusCode switch
        {
            // 401/403 必须带上接口和服务端原话，否则没法排查
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new MsAuthException(
                    MsAuthFailure.Unknown,
                    $"微软拒绝了这次请求（HTTP {(int)ex.StatusCode}）｜接口：{ex.Url}｜服务端返回：{Summarize(ex.ResponseBody)}",
                    ex),
            _ => new MsAuthException(
                MsAuthFailure.Unknown,
                $"请求失败（HTTP {(int)ex.StatusCode}）｜接口：{ex.Url}｜服务端返回：{Summarize(ex.ResponseBody)}",
                ex),
        };
    }

    private static string Summarize(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "（无响应体）";
        }

        var text = body.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    private static void Report(IProgress<MsAuthProgress>? progress, string stage, string? detail = null) =>
        progress?.Report(new MsAuthProgress { Stage = stage, Detail = detail });
}
