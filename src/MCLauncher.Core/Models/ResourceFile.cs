namespace MCLauncher.Core.Models;

public sealed class ResourceFile
{
    public required string FileName { get; init; }

    public string? DisplayName { get; init; }

    public string? DownloadUrl { get; init; }

    public string? Sha1 { get; init; }

    public long FileLength { get; init; } = -1;

    public static ResourceFile FromCurseForge(CurseForgeFile file) => new()
    {
        FileName = file.FileName,
        DisplayName = file.DisplayName,
        DownloadUrl = file.DownloadUrl,
        Sha1 = file.Sha1,
        FileLength = file.FileLength,
    };

    public static ResourceFile FromModrinth(ModrinthVersionFile file, string? displayName = null) => new()
    {
        FileName = file.FileName,
        DisplayName = displayName,
        DownloadUrl = file.DownloadUrl,
        Sha1 = file.Sha1,
        FileLength = file.Size,
    };
}
