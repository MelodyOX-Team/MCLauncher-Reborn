using System.Text.Json.Serialization;
using MCLauncher.Core.Models;

namespace MCLauncher.Core.Models;

public sealed class VersionDownloads
{
    [JsonPropertyName("client")]
    public DownloadInfo? Client { get; set; }

    [JsonPropertyName("server")]
    public DownloadInfo? Server { get; set; }

    [JsonPropertyName("client_mappings")]
    public DownloadInfo? ClientMappings { get; set; }

    [JsonPropertyName("server_mappings")]
    public DownloadInfo? ServerMappings { get; set; }
}

public sealed class AssetIndexInfo : DownloadInfo
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("totalSize")]
    public long TotalSize { get; set; }
}

public sealed class JavaVersionRequirement
{
    [JsonPropertyName("component")]
    public string? Component { get; set; }

    [JsonPropertyName("majorVersion")]
    public int MajorVersion { get; set; }

    public const int DefaultMajorVersion = 8;

    public int EffectiveMajorVersion => MajorVersion > 0 ? MajorVersion : DefaultMajorVersion;
}

public sealed class LoggingFileInfo
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

public sealed class LoggingClientConfig
{
    [JsonPropertyName("argument")]
    public string? Argument { get; set; }

    [JsonPropertyName("file")]
    public LoggingFileInfo? File { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }
}

public sealed class LoggingConfig
{
    [JsonPropertyName("client")]
    public LoggingClientConfig? Client { get; set; }
}

public sealed class GameVersionJson
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("inheritsFrom")]
    public string? InheritsFrom { get; set; }

    // Fabric/Quilt 的版本 JSON 有时直接塞原版版本号；优先级高于 libraries 坐标解析。
    [JsonPropertyName("clientVersion")]
    public string? ClientVersion { get; set; }

    [JsonPropertyName("jar")]
    public string? Jar { get; set; }

    [JsonPropertyName("mainClass")]
    public string? MainClass { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("releaseTime")]
    [JsonConverter(typeof(LenientDateTimeOffsetConverter))]
    public DateTimeOffset? ReleaseTime { get; set; }

    [JsonPropertyName("time")]
    [JsonConverter(typeof(LenientDateTimeOffsetConverter))]
    public DateTimeOffset? Time { get; set; }

    [JsonPropertyName("minecraftArguments")]
    public string? MinecraftArguments { get; set; }

    [JsonPropertyName("arguments")]
    public ArgumentsBlock? Arguments { get; set; }

    [JsonPropertyName("assetIndex")]
    public AssetIndexInfo? AssetIndex { get; set; }

    [JsonPropertyName("assets")]
    public string? Assets { get; set; }

    [JsonPropertyName("javaVersion")]
    public JavaVersionRequirement? JavaVersion { get; set; }

    [JsonPropertyName("libraries")]
    public List<Library>? Libraries { get; set; }

    [JsonPropertyName("downloads")]
    public VersionDownloads? Downloads { get; set; }

    [JsonPropertyName("logging")]
    public LoggingConfig? Logging { get; set; }

    [JsonPropertyName("complianceLevel")]
    public int ComplianceLevel { get; set; }

    [JsonPropertyName("minimumLauncherVersion")]
    public int MinimumLauncherVersion { get; set; }

    [JsonIgnore]
    public bool UsesLegacyArguments =>
        (Arguments is null
            || ((Arguments.Game?.Count ?? 0) == 0 && (Arguments.Jvm?.Count ?? 0) == 0))
        && !string.IsNullOrWhiteSpace(MinecraftArguments);

    [JsonIgnore]
    public int RequiredJavaMajor => JavaVersion?.EffectiveMajorVersion ?? JavaVersionRequirement.DefaultMajorVersion;

    [JsonIgnore]
    public string DefaultLegacyArguments =>
        "${auth_player_name} ${version_type} ${game_directory} ${assets_root} ${assets_index_name} "
        + "${auth_uuid} ${auth_access_token} ${user_type} ${version_name}";

    public override string ToString() => Id ?? "(未命名版本)";
}
