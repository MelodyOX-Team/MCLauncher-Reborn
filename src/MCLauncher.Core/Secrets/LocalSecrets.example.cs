// 模板：复制为 LocalSecrets.cs 再填值，留空表示未配置，上层会退回环境变量和界面设置。
// 真实凭据不要提交。

namespace MCLauncher.Core.Secrets;

internal static class LocalSecrets
{
    // Azure 应用要支持个人账户并允许公共客户端流；新应用还得过 Mojang AppID 审核，否则 login_with_xbox 403。
    public const string MsClientId = "";

    // 为空时 CurseForge 检索和整合包导入不可用，Modrinth 不需要 Key。
    public const string CurseForgeApiKey = "";
}
