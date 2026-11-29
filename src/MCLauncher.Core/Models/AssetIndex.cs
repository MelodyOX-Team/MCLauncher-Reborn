using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

public sealed class AssetObject
{
    [JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonIgnore]
    public string RelativePath => Hash.Length >= 2 ? $"{Hash[..2]}/{Hash}" : Hash;
}

// virtual / map_to_resources 在索引文件里，不在版本 JSON 的 assetIndex 里面；
// 1.7.10 的索引两者都没有，legacy.json 有 virtual、pre-1.6.json 有 map_to_resources。漏了远古版本贴图全丢。
public sealed class AssetIndex
{
    [JsonPropertyName("objects")]
    public Dictionary<string, AssetObject> Objects { get; set; } = new();

    [JsonPropertyName("virtual")]
    public bool Virtual { get; set; }

    [JsonPropertyName("map_to_resources")]
    public bool MapToResources { get; set; }
}
