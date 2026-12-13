using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

public enum ResourceKind
{
    Mod,
    ResourcePack,
    ShaderPack,
    World,
    Schematic,
    Datapack,
    Modpack,
}

// 模组声明的运行环境，读不到时为 Unknown
public enum ResourceEnvironment
{
    Unknown,
    Client,
    Server,
    Both,
}

public sealed class LocalResource
{
    public required ResourceKind Kind { get; init; }

    public required string FilePath { get; set; }

    public required string FileName { get; set; }

    public long SizeBytes { get; set; }

    public DateTimeOffset ModifiedAt { get; set; }

    public bool Enabled { get; set; } = true;

    public string DisplayName { get; set; } = string.Empty;

    // jar 元数据里的模组 ID（fabric.mod.json 的 id / quilt.mod.json 的 id / mods.toml 的 modId）
    public string? ModId { get; set; }

    public string? Version { get; set; }

    public string? Description { get; set; }

    public string? GameVersion { get; set; }

    public string? Loader { get; set; }

    public ResourceEnvironment Environment { get; set; } = ResourceEnvironment.Unknown;

    [JsonIgnore]
    public byte[]? IconBytes { get; set; }

    [JsonIgnore]
    public string SizeText => SizeBytes switch
    {
        >= 1024L * 1024 * 1024 => $"{SizeBytes / (1024.0 * 1024 * 1024):0.00} GB",
        >= 1024 * 1024 => $"{SizeBytes / (1024.0 * 1024):0.0} MB",
        >= 1024 => $"{SizeBytes / 1024.0:0.0} KB",
        _ => $"{SizeBytes} B",
    };

    [JsonIgnore]
    public string ModifyText => ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? FileName : DisplayName!;

    public override string ToString() => $"{Kind}: {Title}";
}

// 本地文件在资源站匹配到的项目信息，当前用于本地列表的分类筛选
public sealed class LocalResourceMetadata
{
    public required ResourceSource Source { get; init; }

    public string? ModrinthProjectId { get; init; }

    public int CurseForgeProjectId { get; init; }

    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();
}
