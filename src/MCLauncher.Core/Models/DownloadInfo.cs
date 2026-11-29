using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

public class DownloadInfo
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; } = -1;

    [JsonIgnore]
    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
}
