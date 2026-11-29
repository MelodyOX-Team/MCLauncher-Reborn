using System.Text.Json.Serialization;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Models;

public enum AccountKind
{
    Offline,
    Microsoft,
    External,
}

// 离线 UUID 必须按 UUID.nameUUIDFromBytes(("OfflinePlayer:" + name).getBytes(UTF_8)) 派生，
// 自己编一个皮肤/统计/成就全乱。
public sealed class Account
{
    public AccountKind Kind { get; set; } = AccountKind.Offline;

    public string Name { get; set; } = string.Empty;

    public string Uuid { get; set; } = string.Empty;

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string AccessToken { get; set; } = "0";

    public string? Xuid { get; set; }

    public string? XboxName { get; set; }

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? RefreshToken { get; set; }

    public string? AuthServer { get; set; }

    public string? AuthServerName { get; set; }

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? ClientToken { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public bool IsDisabled { get; set; }

    public string? DisabledReason { get; set; }

    [JsonIgnore]
    public bool IsMicrosoft => Kind == AccountKind.Microsoft;

    [JsonIgnore]
    public bool IsExternal => Kind == AccountKind.External;

    // ${user_type}：微软/外置登录用 msa，离线用 legacy。
    [JsonIgnore]
    public string UserType => IsMicrosoft || IsExternal ? "msa" : "legacy";

    public string? ClientId { get; set; }

    public bool IsExpired(TimeSpan margin) =>
        ExpiresAt is not null && ExpiresAt.Value - margin <= DateTimeOffset.Now;

    public static Account CreateOffline(string name, string? uuid = null) => new()
    {
        Kind = AccountKind.Offline,
        Name = name,
        Uuid = string.IsNullOrWhiteSpace(uuid) ? HashUtil.OfflinePlayerUuid(name) : uuid!,
        AccessToken = "0",
    };

    public override string ToString() => Kind switch
    {
        AccountKind.Microsoft => $"{Name}（微软）",
        AccountKind.External => $"{Name}（{AuthServerName ?? "外置登录"}）",
        _ => $"{Name}（离线）",
    };
}
