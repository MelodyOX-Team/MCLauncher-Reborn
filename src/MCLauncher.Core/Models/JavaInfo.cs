using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

// java.version 有 4 段、3 段和 1.8.0_292 这几种写法，这里统一成主/次/补丁 + 主版本号。
public sealed class JavaInfo
{
    public required string Path { get; init; }

    public required string RawVersion { get; init; }

    public int MajorVersion { get; init; }

    public int MinorVersion { get; init; }

    public int PatchVersion { get; init; }

    public int BuildVersion { get; init; }

    [JsonPropertyName("vendor")]
    public string? Vendor { get; init; }

    public string? JavaHome { get; init; }

    public string? Architecture { get; init; }

    public bool Is64Bit { get; init; }

    public string? VersionDate { get; init; }

    public (int Major, int Minor, int Patch, int Build) SortKey =>
        (MajorVersion, MinorVersion, PatchVersion, BuildVersion);

    public bool CanRun(int requiredMajor) => MajorVersion >= requiredMajor;

    public override string ToString() => $"Java {RawVersion} ({(Is64Bit ? "64" : "32")}位) @ {Path}";
}
