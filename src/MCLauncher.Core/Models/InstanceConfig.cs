using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

public sealed class InstanceConfig
{
    [JsonPropertyName("isolated")]
    public bool? Isolated { get; set; }

    [JsonPropertyName("maxMemoryMb")]
    public int? MaxMemoryMb { get; set; }

    [JsonPropertyName("minMemoryMb")]
    public int? MinMemoryMb { get; set; }

    [JsonPropertyName("javaPath")]
    public string? JavaPath { get; set; }

    [JsonPropertyName("extraJvmArgs")]
    public string? ExtraJvmArgs { get; set; }

    [JsonPropertyName("extraGameArgs")]
    public string? ExtraGameArgs { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("windowMode")]
    public GameWindowMode? WindowMode { get; set; }

    [JsonPropertyName("versionType")]
    public string? VersionType { get; set; }

    // 实例列表显示的自定义图标；留空时按实例加载器使用内置 logo。
    [JsonPropertyName("iconPath")]
    public string? IconPath { get; set; }

    // Fabric/Forge 等加载器实例默认不显示版本类型（加载器会优先读自己的游戏 jar）。
    // 勾选后允许启动器生成临时客户端副本，仅用于显示品牌，不改动实例 jar。
    [JsonPropertyName("forceVersionTypeDisplay")]
    public bool? ForceVersionTypeDisplay { get; set; }

    [JsonIgnore]
    public bool IsEmpty =>
        Isolated is null
        && MaxMemoryMb is null
        && MinMemoryMb is null
        && JavaPath is null
        && ExtraJvmArgs is null
        && ExtraGameArgs is null
        && Width is null
        && Height is null
        && WindowMode is null
        && VersionType is null
        && IconPath is null
        && ForceVersionTypeDisplay is null;
}
