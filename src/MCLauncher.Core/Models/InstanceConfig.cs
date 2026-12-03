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
        && VersionType is null;
}
