namespace MCLauncher.Core.Network;

public sealed class DownloadCandidate
{
    public DownloadCandidate(string url, string sourceName)
    {
        Url = url;
        SourceName = sourceName;
    }

    public string Url { get; }

    public string SourceName { get; }

    public override string ToString() => $"{SourceName} {Url}";
}
