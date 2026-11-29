namespace MCLauncher.Core.Models;

// 对应 servers.dat 的 acceptTextures：0 询问、1 总是、2 从不。
public enum ServerResourcePackPolicy
{
    Ask = 0,

    Always = 1,

    Never = 2,
}

public sealed class MinecraftServerEntry
{
    public const string DefaultName = "Minecraft Server";

    public string Name { get; set; } = DefaultName;

    public string Address { get; set; } = string.Empty;

    public string? IconBase64 { get; set; }

    public ServerResourcePackPolicy ResourcePolicy { get; set; } = ServerResourcePackPolicy.Ask;
}
