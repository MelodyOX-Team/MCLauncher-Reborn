using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

public sealed class LatestVersions
{
    [JsonPropertyName("release")]
    public string? Release { get; set; }

    [JsonPropertyName("snapshot")]
    public string? Snapshot { get; set; }
}

// version_manifest_v2.json 的条目里没有 size，只有 id/type/url/time/releaseTime/sha1/complianceLevel。
public sealed class VersionManifestEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    // 必须用清单里这个 url，不能自己拼。
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("time")]
    [JsonConverter(typeof(LenientDateTimeOffsetConverter))]
    public DateTimeOffset? Time { get; set; }

    [JsonPropertyName("releaseTime")]
    [JsonConverter(typeof(LenientDateTimeOffsetConverter))]
    public DateTimeOffset? ReleaseTime { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; } = -1;

    [JsonPropertyName("complianceLevel")]
    public int ComplianceLevel { get; set; }

    [JsonIgnore]
    public bool IsRelease => string.Equals(Type, "release", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSnapshot => string.Equals(Type, "snapshot", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsOld => Type is "old_beta" or "old_alpha" or "old_snapshot";

    [JsonIgnore]
    public bool IsAprilFools => KnownAprilFoolsIds.Contains(Id)
                                || Id.Contains("April Fools", StringComparison.OrdinalIgnoreCase)
                                || Id.Contains("aprilfools", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> KnownAprilFoolsIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "20w14infinite",
        "15w14a",
        "3D Shareware v1.34",
        "23w13a_or_b",
        "1.RV-Pre1",
        "3D_Shareware_v1.34",
    };

    public override string ToString() => $"{Id} ({Type})";
}

public sealed class VersionManifest
{
    [JsonPropertyName("latest")]
    public LatestVersions Latest { get; set; } = new();

    [JsonPropertyName("versions")]
    public List<VersionManifestEntry> Versions { get; set; } = new();
}
