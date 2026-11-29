namespace MCLauncher.Core.Models;

public sealed class AuthServerEntry
{
    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public static AuthServerEntry LittleSkin() => new()
    {
        Name = "LittleSkin",
        Url = "https://littleskin.cn/api/yggdrasil",
    };
}
