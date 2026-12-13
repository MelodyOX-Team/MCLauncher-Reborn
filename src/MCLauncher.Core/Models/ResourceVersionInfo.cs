namespace MCLauncher.Core.Models;

public sealed class ResourceProjectSummary
{
    public required ResourceSource Source { get; init; }

    public string? ModrinthId { get; init; }

    public int CurseForgeId { get; init; }

    public string? Slug { get; init; }

    public required string Name { get; set; }

    public string Summary { get; set; } = string.Empty;

    public string? IconUrl { get; set; }

    public string? Author { get; set; }

    public IReadOnlyList<string> Categories { get; set; } = Array.Empty<string>();

    public long DownloadCount { get; set; }

    public string? WebsiteUrl { get; set; }

    public string DownloadText => DownloadCount switch
    {
        >= 100_000_000 => $"{DownloadCount / 100_000_000.0:0.#} 亿",
        >= 10_000 => $"{DownloadCount / 10_000.0:0.#} 万",
        _ => DownloadCount.ToString(),
    };
}

public enum ResourceDependencyKind
{
    Required,
    Optional,
}

public sealed class ResourceDependency
{
    public required ResourceSource Source { get; init; }

    public required ResourceDependencyKind Kind { get; init; }

    public string? ModrinthProjectId { get; init; }

    // 作者指定了具体版本时优先用它，没指定就按游戏版本和加载器挑
    public string? ModrinthVersionId { get; init; }

    public int CurseForgeProjectId { get; init; }

    public ResourceProjectSummary? Project { get; set; }
}

public sealed class ResourceVersionInfo
{
    public required ResourceSource Source { get; init; }

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string VersionType { get; init; } = "release";

    public DateTimeOffset PublishedAt { get; init; }

    // CurseForge 的 GameVersions 里会混进加载器名。
    public IReadOnlyList<string> GameVersions { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Loaders { get; init; } = Array.Empty<string>();

    public required ResourceFile File { get; init; }

    public IReadOnlyList<ResourceDependency> Dependencies { get; init; } = Array.Empty<ResourceDependency>();

    public bool IsRelease => string.Equals(VersionType, "release", StringComparison.OrdinalIgnoreCase);
}

public sealed class ResourceVersionGroup
{
    public required string GameVersion { get; init; }

    public required IReadOnlyList<ResourceVersionInfo> Versions { get; init; }
}

// 缺失的必需前置，File 已经按当前游戏的版本和加载器选好
public sealed class MissingDependencyInfo
{
    public required ResourceSource Source { get; init; }

    public string? ModrinthProjectId { get; init; }

    public int CurseForgeProjectId { get; init; }

    public required string Name { get; init; }

    public string? Summary { get; init; }

    public string? IconUrl { get; init; }

    public required ResourceFile File { get; init; }
}
