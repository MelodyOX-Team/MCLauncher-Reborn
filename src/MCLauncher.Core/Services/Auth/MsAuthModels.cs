using System.Text.Json.Serialization;

namespace MCLauncher.Core.Services.Auth;

public enum MsAuthFailure
{
    NotConfigured,

    UserCancelled,

    Timeout,

    NoXboxAccount,

    AccountBanned,

    RegionBlocked,

    ChildAccount,

    AccountSuspended,

    // Mojang 现在要求新的第三方应用先过白名单审核才能访问 Java 版服务
    AppNotApproved,

    NoGameOwnership,

    MustSignInAgain,

    RateLimited,

    ServiceUnavailable,

    Network,

    Unknown,
}

public sealed class MsAuthProgress
{
    public required string Stage { get; init; }

    public string? Detail { get; init; }

    public override string ToString() => Stage;
}

public sealed class MsDeviceCodePrompt
{
    public required string UserCode { get; init; }

    public required string VerificationUri { get; init; }

    // 别自己加 ?otc=，微软会按第一方应用处理然后拒绝普通应用
    public required string LinkUri { get; init; }

    public string? Message { get; init; }

    public int ExpiresInSeconds { get; init; }
}

public sealed class MsAuthException : Exception
{
    public MsAuthException(MsAuthFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public MsAuthFailure Failure { get; }

    public string ToUserMessage() => Failure switch
    {
        MsAuthFailure.NotConfigured => "当前版本未配置微软登录客户端 ID，无法使用微软正版登录；请改用离线或外置登录。",
        MsAuthFailure.UserCancelled => "已取消登录。",
        MsAuthFailure.Timeout => Message,
        MsAuthFailure.NoXboxAccount => "该微软账号还没有 Xbox 档案：请先用它登录一次 xbox.com 创建档案，然后回来重试。",
        MsAuthFailure.AccountBanned => "该 Xbox 账号已被封禁，无法登录。",
        MsAuthFailure.RegionBlocked => "该账号所在地区不支持 Xbox Live。",
        MsAuthFailure.ChildAccount => "这是未成年账号：请让家长账号先把它加入 Microsoft 家庭组（且家长已同意）。",
        MsAuthFailure.AccountSuspended => "该账号已被停用，请到微软账号中心查看。",
        MsAuthFailure.AppNotApproved =>
            "Mojang 拒绝了这次登录：该 Azure 应用注册不在 Java 版游戏服务 API 的允许清单里。\n"
            + "Mojang 现在要求访问 Java 版游戏服务 API 的**新应用**先提交审核"
            + "（https://aka.ms/mce-reviewappid ，每周审核一次，重复提交不会更快）。\n"
            + "既有的启动器属于历史保留、无需中断，所以不能参照它们认为新应用也不用申请。\n"
            + "审核通过前，请先用离线账号启动游戏。",
        MsAuthFailure.NoGameOwnership => "该微软账号没有购买 Minecraft：Java 版，无法用作正版登录。",
        MsAuthFailure.MustSignInAgain => "登录状态已失效，请重新登录。",
        MsAuthFailure.RateLimited => "请求过于频繁，请稍后再试。",
        MsAuthFailure.ServiceUnavailable => "微软服务暂时不可用，请稍后再试。",
        MsAuthFailure.Network => "网络异常，请检查网络后重试。",
        _ => Message,
    };
}

public sealed class MsTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; set; }

    // 没有 XboxLive.signin 说明授权页没同意这个权限，后面换链必然失败，跟客户端 ID 无关
    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; set; }
}

public sealed class MsDeviceCodeResponse
{
    [JsonPropertyName("device_code")]
    public string? DeviceCode { get; set; }

    [JsonPropertyName("user_code")]
    public string? UserCode { get; set; }

    [JsonPropertyName("verification_uri")]
    public string? VerificationUri { get; set; }

    // 微软通常不返回，缺省时让用户手动粘短码
    [JsonPropertyName("verification_uri_complete")]
    public string? VerificationUriComplete { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("interval")]
    public int Interval { get; set; } = 5;

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

public sealed class XblDisplayClaims
{
    [JsonPropertyName("xui")]
    public List<Dictionary<string, string>>? Xui { get; set; }
}

public sealed class XblTokenResponse
{
    [JsonPropertyName("Token")]
    public string? Token { get; set; }

    [JsonPropertyName("DisplayClaims")]
    public XblDisplayClaims? DisplayClaims { get; set; }

    [JsonPropertyName("XErr")]
    public long XErr { get; set; }

    [JsonPropertyName("Message")]
    public string? Message { get; set; }
}

public sealed class MinecraftTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }
}

public sealed class MinecraftProfile
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

public sealed class MinecraftEntitlements
{
    [JsonPropertyName("items")]
    public List<MinecraftEntitlementItem>? Items { get; set; }
}

public sealed class MinecraftEntitlementItem
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}
