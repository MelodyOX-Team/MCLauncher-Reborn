using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

// spec 存在是处理器式安装器（客户端 jar 补丁靠 processors 里的外部程序）；没有 spec 但有 install + versionInfo 的是老式安装器。
public sealed class ForgeInstallProfile
{
    [JsonPropertyName("spec")]
    public int? Spec { get; set; }

    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("minecraft")]
    public string? Minecraft { get; set; }

    [JsonPropertyName("json")]
    public string? Json { get; set; }

    [JsonPropertyName("libraries")]
    public List<Library>? Libraries { get; set; }

    [JsonPropertyName("processors")]
    public List<ForgeProcessor>? Processors { get; set; }

    [JsonPropertyName("data")]
    public Dictionary<string, ForgeDataEntry>? Data { get; set; }

    [JsonPropertyName("install")]
    public ForgeLegacyInstall? Install { get; set; }

    [JsonPropertyName("versionInfo")]
    public GameVersionJson? VersionInfo { get; set; }

    // 1.12.2 的安装器也写 spec: 0，但 processors 为空、靠内嵌 maven，所以看列表而不是 spec。
    public bool UsesProcessors => Processors is { Count: > 0 };

    public string? ResolveMinecraftVersion() =>
        Minecraft ?? Install?.Minecraft;
}

public sealed class ForgeProcessor
{
    [JsonPropertyName("sides")]
    public List<string>? Sides { get; set; }

    [JsonPropertyName("jar")]
    public string? Jar { get; set; }

    [JsonPropertyName("classpath")]
    public List<string>? Classpath { get; set; }

    // 元素可以是字面量、{变量} 或 [Maven 坐标]。
    [JsonPropertyName("args")]
    public List<string>? Args { get; set; }

    [JsonPropertyName("outputs")]
    public Dictionary<string, string>? Outputs { get; set; }

    public bool AppliesToClient =>
        Sides is null || Sides.Exists(side => string.Equals(side, "client", StringComparison.OrdinalIgnoreCase));
}

public sealed class ForgeDataEntry
{
    [JsonPropertyName("client")]
    public string? Client { get; set; }

    [JsonPropertyName("server")]
    public string? Server { get; set; }
}

public sealed class ForgeLegacyInstall
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("filePath")]
    public string? FilePath { get; set; }

    [JsonPropertyName("minecraft")]
    public string? Minecraft { get; set; }
}
