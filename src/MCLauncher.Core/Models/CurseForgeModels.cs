namespace MCLauncher.Core.Models;

public enum CurseForgeSort
{
    Popularity = 2,

    LastUpdated = 3,

    Name = 4,

    TotalDownloads = 6,
}

public sealed class CurseForgeProject
{
    public required int Id { get; init; }

    public int ClassId { get; init; }

    public required string Name { get; init; }

    public string Slug { get; init; } = string.Empty;

    public string Summary { get; init; } = string.Empty;

    public long DownloadCount { get; init; }

    public string? LogoUrl { get; init; }

    public string? Author { get; init; }

    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    // 列表徽标只显示前几个，本地筛选需要完整分类
    public IReadOnlyList<string> AllCategories { get; init; } = Array.Empty<string>();

    public string? WebsiteUrl { get; init; }

    public IReadOnlyList<CurseForgeFileIndex> LatestFiles { get; init; } = Array.Empty<CurseForgeFileIndex>();

    public string DownloadText => DownloadCount switch
    {
        >= 100_000_000 => $"{DownloadCount / 100_000_000.0:0.#} 亿",
        >= 10_000 => $"{DownloadCount / 10_000.0:0.#} 万",
        _ => DownloadCount.ToString(),
    };
}

public sealed class CurseForgeFileIndex
{
    public int FileId { get; init; }

    public string FileName { get; init; } = string.Empty;

    public string GameVersion { get; init; } = string.Empty;

    public int ModLoader { get; init; }

    public int ReleaseType { get; init; }
}

public sealed class CurseForgeFile
{
    public required int Id { get; init; }

    public int ModId { get; init; }

    public string DisplayName { get; init; } = string.Empty;

    public required string FileName { get; init; }

    public string? DownloadUrl { get; init; }

    public long FileLength { get; init; } = -1;

    // 1=Release，2=Beta，3=Alpha。
    public int ReleaseType { get; init; }

    public DateTimeOffset FileDate { get; init; }

    public IReadOnlyList<string> GameVersions { get; init; } = Array.Empty<string>();

    public IReadOnlyList<CurseForgeFileDependency> Dependencies { get; init; } =
        Array.Empty<CurseForgeFileDependency>();

    public string? Sha1 { get; init; }

    public bool IsRelease => ReleaseType == 1;
}

// RelationType：2 可选、3 必需，其余类型界面不展示。
public sealed class CurseForgeFileDependency
{
    public int ModId { get; init; }

    public int RelationType { get; init; }
}

public sealed class CurseForgeCategory
{
    public required int Id { get; init; }

    public required string Name { get; init; }

    public string Slug { get; init; } = string.Empty;

    public int ClassId { get; init; }

    public int? ParentCategoryId { get; init; }
}

public sealed class CurseForgeSearchPage
{
    public IReadOnlyList<CurseForgeProject> Projects { get; init; } = Array.Empty<CurseForgeProject>();

    public int TotalCount { get; init; }

    public int PageIndex { get; init; }

    public int PageSize { get; init; }

    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling(TotalCount / (double)PageSize) : 0;
}

public sealed class CurseForgeFingerprintMatch
{
    public uint Fingerprint { get; init; }

    public required int ProjectId { get; init; }

    public required CurseForgeFile File { get; init; }

    public IReadOnlyList<CurseForgeFile> LatestFiles { get; init; } = Array.Empty<CurseForgeFile>();
}

public sealed class ResourceUpdateInfo
{
    public required LocalResource Resource { get; init; }

    public required ResourceFile File { get; init; }

    public ResourceSource Source { get; init; } = ResourceSource.CurseForge;

    public string? CurrentVersionText { get; init; }

    public string LatestVersionText => string.IsNullOrWhiteSpace(File.DisplayName) ? File.FileName : File.DisplayName;
}
