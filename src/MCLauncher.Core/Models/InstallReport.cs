using MCLauncher.Core.Network;

namespace MCLauncher.Core.Models;

public sealed class InstallOptions
{
    public bool DownloadAssets { get; init; } = true;

    public bool ExtractNatives { get; init; } = true;

    public bool CreateLauncherProfiles { get; init; } = true;

    public int MaxParallel { get; init; } = 16;

    public bool VerifyExisting { get; init; } = true;

    public bool ForceRedownload { get; init; }

    public bool ReportAsCheck { get; init; }
}

public sealed class InstallProgress
{
    public required string Stage { get; init; }

    public int Completed { get; init; }

    public int Total { get; init; }

    public long DownloadedBytes { get; init; }

    public long TotalBytes { get; init; }

    public string? Current { get; init; }

    public IReadOnlyList<DownloadFileProgress> ActiveFiles { get; init; } = Array.Empty<DownloadFileProgress>();

    public double BytesPerSecond { get; init; }

    // 单文件大下载（Java 运行时）直接按字节给进度。
    public double? FractionOverride { get; init; }

    public double Fraction => FractionOverride
                              ?? (Total > 0 ? Math.Clamp((double)Completed / Total, 0d, 1d) : 0d);

    public override string ToString() => $"{Stage} {Completed}/{Total}";
}

public sealed class InstallReport
{
    public bool Success { get; init; }

    public int Downloaded { get; init; }

    public int Skipped { get; init; }

    public int Failed { get; init; }

    public long TotalBytes { get; init; }

    public IReadOnlyList<DownloadFailure> Failures { get; init; } = Array.Empty<DownloadFailure>();

    public IReadOnlyList<string> Missing { get; init; } = Array.Empty<string>();

    public static InstallReport Ok(int downloaded, int skipped, long totalBytes) => new()
    {
        Success = true,
        Downloaded = downloaded,
        Skipped = skipped,
        TotalBytes = totalBytes,
    };

    public static InstallReport FromBatch(DownloadBatchResult batch) => new()
    {
        Success = batch.Success,
        Downloaded = batch.Completed,
        Skipped = batch.Skipped,
        Failed = batch.Failed,
        Failures = batch.Failures,
    };
}
