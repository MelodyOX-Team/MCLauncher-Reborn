namespace MCLauncher.Core.Services.Auth;

// 设备码流程，不需要注册回调地址
public static class MsAuthEndpoints
{
    public const string Scope = "XboxLive.signin offline_access";

    public const string DeviceCodeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";

    public const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";

    public const string VerificationPage = "https://microsoft.com/devicelogin";

    public const string XboxLiveRelyingParty = "http://auth.xboxlive.com";

    public const string XstsRelyingParty = "rp://api.minecraftservices.com/";

    // Minecraft 的 XSTS 响应只有 uhs，换这个 relying party 再请求一次才有 gtg（玩家代号）
    public const string XboxProfileRelyingParty = "http://xboxlive.com";

    public const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";

    public const string MinecraftProfileUrl = "https://api.minecraftservices.com/minecraft/profile";

    public const string MinecraftEntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";
}
