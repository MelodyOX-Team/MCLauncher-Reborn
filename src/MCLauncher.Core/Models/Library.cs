using System.Text.Json.Serialization;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Models;

public sealed class LibraryDownloads
{
    [JsonPropertyName("artifact")]
    public DownloadInfo? Artifact { get; set; }

    [JsonPropertyName("classifiers")]
    public Dictionary<string, DownloadInfo>? Classifiers { get; set; }
}

public sealed class ExtractRule
{
    [JsonPropertyName("exclude")]
    public List<string>? Exclude { get; set; }
}

public sealed class Library
{
    private static readonly string[] NativeDescriptors = BuildNativeDescriptors();

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("downloads")]
    public LibraryDownloads? Downloads { get; set; }

    [JsonPropertyName("natives")]
    public Dictionary<string, string>? Natives { get; set; }

    [JsonPropertyName("extract")]
    public ExtractRule? Extract { get; set; }

    [JsonPropertyName("rules")]
    public List<CompatibilityRule>? Rules { get; set; }

    public const string DefaultRepository = "https://libraries.minecraft.net/";

    public bool Applies(IReadOnlyDictionary<string, bool>? features = null) =>
        RuleEvaluator.AppliesToCurrentEnvironment(Rules, features);

    public bool IsNativeLibrary =>
        Natives is { Count: > 0 } || Downloads?.Classifiers is { Count: > 0 };

    public string? ResolveNativeClassifier()
    {
        if (Natives is { Count: > 0 })
        {
            foreach (var descriptor in NativeDescriptors)
            {
                if (Natives.TryGetValue(descriptor, out var classifier) && !string.IsNullOrWhiteSpace(classifier))
                {
                    return classifier.Replace("${arch}", GameEnvironment.ArchitectureBits);
                }
            }
        }

        if (Downloads?.Classifiers is { Count: > 0 } classifiers)
        {
            foreach (var descriptor in NativeDescriptors)
            {
                if (classifiers.ContainsKey(descriptor))
                {
                    return descriptor;
                }
            }
        }

        return null;
    }

    public string? ArtifactPath(string? classifier = null)
    {
        var parsed = ParseCoordinates(Name);
        if (parsed is null)
        {
            return null;
        }

        var (group, artifact, version, inlineClassifier) = parsed.Value;
        var effectiveClassifier = classifier ?? inlineClassifier;

        var file = $"{artifact}-{version}";
        if (!string.IsNullOrWhiteSpace(effectiveClassifier))
        {
            file += "-" + effectiveClassifier;
        }

        return $"{group.Replace('.', '/')}/{artifact}/{version}/{file}.jar";
    }

    public DownloadInfo? GetDownloadInfo(string? classifier = null)
    {
        if (classifier is not null)
        {
            return Downloads?.Classifiers is { } classifiers && classifiers.TryGetValue(classifier, out var info)
                ? info
                : null;
        }

        return Downloads?.Artifact;
    }

    public string? ResolveDownloadUrl(string? classifier = null, string fallbackRepository = DefaultRepository)
    {
        var info = GetDownloadInfo(classifier);
        if (info?.Url is { Length: > 0 } explicitUrl)
        {
            return explicitUrl;
        }

        var path = ArtifactPath(classifier);
        if (path is null)
        {
            return null;
        }

        var repository = string.IsNullOrWhiteSpace(Url) ? fallbackRepository : Url!;
        return repository.TrimEnd('/') + "/" + path;
    }

    public IReadOnlyList<string> ExtractExclusions =>
        Extract?.Exclude is { Count: > 0 } exclusions ? exclusions : new[] { "META-INF/" };

    public string DedupKey()
    {
        var kind = IsNativeLibrary ? "n" : "a";
        if (!string.IsNullOrWhiteSpace(Name))
        {
            return $"{Name}#{kind}";
        }

        // 无名库也要有稳定键，否则每次生成新 Guid，重复条目永远无法去重。
        var artifact = Downloads?.Artifact;
        var identity = artifact?.Path ?? artifact?.Url ?? Url ?? "(unnamed)";
        return $"{identity}#{kind}";
    }

    public override string ToString() => Name ?? "(未命名)";

    private static (string Group, string Artifact, string Version, string? Classifier)? ParseCoordinates(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var coordinate = name!;

        // 极少数条目带 @jar / @zip 后缀。
        var atIndex = coordinate.IndexOf('@');
        if (atIndex >= 0)
        {
            coordinate = coordinate[..atIndex];
        }

        var parts = coordinate.Split(':');
        if (parts.Length < 3)
        {
            return null;
        }

        return (
            parts[0],
            parts[1],
            parts[2],
            parts.Length > 3 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : null);
    }

    private static string[] BuildNativeDescriptors()
    {
        // key 顺序必须从具体到泛：先架构名，再位数，最后平台名。
        // 反过来的话 arm64 会先命中 natives-windows（x64 二进制），游戏直接崩。
        var keys = new[] { GameEnvironment.Architecture, GameEnvironment.ArchitectureBits, string.Empty };
        var variants = new[] { string.Empty, "native", "natives" };

        var result = new List<string>(keys.Length * variants.Length);
        foreach (var key in keys)
        {
            foreach (var variant in variants)
            {
                var name = string.IsNullOrEmpty(variant)
                    ? GameEnvironment.OsName
                    : $"{variant}-{GameEnvironment.OsName}";

                if (!string.IsNullOrEmpty(key))
                {
                    name += "-" + key;
                }

                result.Add(name);
            }
        }

        return result.ToArray();
    }
}
