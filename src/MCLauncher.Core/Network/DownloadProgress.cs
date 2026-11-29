namespace MCLauncher.Core.Network;

public readonly record struct DownloadProgress(long BytesReceived, long TotalBytes)
{
    public double? Fraction => TotalBytes > 0 ? (double)BytesReceived / TotalBytes : null;

    public static DownloadProgress Unknown(long bytesReceived) => new(bytesReceived, -1);
}

public readonly record struct DownloadFileProgress(string Name, long BytesReceived, long TotalBytes)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)BytesReceived / TotalBytes, 0d, 1d) : 0d;
}

public sealed class DownloadBatchProgress
{
    public int Total { get; init; }

    public int Completed { get; init; }

    public int Failed { get; init; }

    public int Skipped { get; init; }

    public long TotalBytes { get; init; }

    public long DownloadedBytes { get; init; }

    public string? Current { get; init; }

    public IReadOnlyList<DownloadFileProgress> ActiveFiles { get; init; } = Array.Empty<DownloadFileProgress>();

    public double BytesPerSecond { get; init; }

    public double Fraction => Total > 0 ? (double)(Completed + Skipped) / Total : 0d;
}
