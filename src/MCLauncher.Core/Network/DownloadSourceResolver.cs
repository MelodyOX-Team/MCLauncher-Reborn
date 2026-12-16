using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Network;

public enum DownloadSourcePreference
{
    Auto,
    Official,
    Mirror,
}

public sealed class DownloadSourceResolver
{
    public const string DefaultMirrorBase = "https://bmclapi2.bangbang93.com";

    public static readonly IReadOnlyList<string> DefaultAdditionalMirrorBases = new[]
    {
        "https://mirror.minguncle.cn",
        "https://mirror.hkmc.online",
    };

    public const string DefaultModMirrorBase = "https://mod.mcimirror.top";

    private static readonly string[] OfficialHosts =
    {
        "launchermeta.mojang.com",
        "launcher.mojang.com",
        "piston-meta.mojang.com",
        "piston-data.mojang.com",
        "resources.download.minecraft.net",
        "libraries.minecraft.net",
        "maven.minecraftforge.net",
        "maven.neoforged.net",
    };

    private readonly ILogger _log;

    public DownloadSourceResolver(ILogger log)
    {
        _log = log;
    }

    public string MirrorBase { get; set; } = DefaultMirrorBase;

    public IReadOnlyList<string> AdditionalMirrorBases { get; set; } = DefaultAdditionalMirrorBases;

    public string ModMirrorBase { get; set; } = DefaultModMirrorBase;

    public DownloadSourcePreference VersionListSource { get; set; } = DownloadSourcePreference.Auto;

    public DownloadSourcePreference FileSource { get; set; } = DownloadSourcePreference.Auto;

    private int _mirrorProbeState; // 0 = 未探测，1 = 可用，2 = 不可用

    public bool? MirrorReachable => Volatile.Read(ref _mirrorProbeState) switch
    {
        1 => true,
        2 => false,
        _ => null,
    };

    public void SetMirrorReachable(bool reachable) =>
        Volatile.Write(ref _mirrorProbeState, reachable ? 1 : 2);

    public IReadOnlyList<DownloadCandidate> Resolve(string url, DownloadUrlKind kind, string? versionId = null)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("下载地址为空", nameof(url));
        }

        var officialUrl = NormalizeOfficial(url);
        var official = new DownloadCandidate(officialUrl, "官方");

        if (kind == DownloadUrlKind.Custom)
        {
            return new[] { official };
        }

        var mirrors = BuildMirrors(officialUrl, kind, versionId);

        // Mod 平台镜像不稳，官方永远排第一。
        var officialFirst = kind == DownloadUrlKind.ModPlatform || !ShouldPreferMirror(kind);

        var result = new List<DownloadCandidate>(mirrors.Count + 1);
        if (officialFirst)
        {
            result.Add(official);
        }

        foreach (var mirror in mirrors)
        {
            if (!result.Any(c => string.Equals(c.Url, mirror.Url, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(mirror);
            }
        }

        if (!officialFirst)
        {
            result.Add(official);
        }

        return result;
    }

    private bool ShouldPreferMirror(DownloadUrlKind kind)
    {
        var preference = kind is DownloadUrlKind.Metadata or DownloadUrlKind.ModLoaderMetadata
            ? VersionListSource
            : FileSource;
        return preference switch
        {
            DownloadSourcePreference.Official => false,
            DownloadSourcePreference.Mirror => true,
            _ => MirrorReachable != false,
        };
    }

    public bool PreferMirrorForVersionList => ShouldPreferMirror(DownloadUrlKind.ModLoaderMetadata);

    public IReadOnlyList<(string Url, string Name)> GetMirrorBases() => EnumerateMirrorBases();

    private List<DownloadCandidate> BuildMirrors(string url, DownloadUrlKind kind, string? versionId)
    {
        var mirrors = new List<DownloadCandidate>();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return mirrors;
        }

        if (kind == DownloadUrlKind.ModPlatform)
        {
            AddModPlatformMirrors(mirrors, url);
            return mirrors;
        }

        if (kind == DownloadUrlKind.ModLoaderMetadata)
        {
            AddModLoaderMetadataMirrors(mirrors, uri);
            return mirrors;
        }

        var path = uri.AbsolutePath;

        // NeoForge 的 maven 地址带 /releases 或 /snapshots 仓库前缀，
        // BMCLAPI 的 /maven 只代理仓库根，映射前要把这一层去掉。
        if (uri.Host.Equals("maven.neoforged.net", StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWith("/releases/", StringComparison.OrdinalIgnoreCase))
            {
                path = path["/releases".Length..];
            }
            else if (path.StartsWith("/snapshots/", StringComparison.OrdinalIgnoreCase))
            {
                path = path["/snapshots".Length..];
            }
        }

        // Quilt 的库在 maven.quiltmc.org/repository/release/...，BMCLAPI 的 /maven 与 /libraries
        // 都不代理这个仓库，拼出来必然 404，只保留官方地址。
        var skipMavenMirrors =
            kind is DownloadUrlKind.Library or DownloadUrlKind.ModLoaderLibrary or DownloadUrlKind.ModLoaderInstaller
            && (uri.Host.Equals("maven.quiltmc.org", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/repository/", StringComparison.OrdinalIgnoreCase));

        var bases = EnumerateMirrorBases();

        for (var index = 0; index < bases.Count; index++)
        {
            var (baseUrl, name) = bases[index];
            var isPrimary = index == 0;

            switch (kind)
            {
                case DownloadUrlKind.Asset:
                    AddMirror(mirrors, baseUrl + "/assets" + path, name);
                    break;

                case DownloadUrlKind.Library:
                case DownloadUrlKind.ModLoaderLibrary:
                case DownloadUrlKind.ModLoaderInstaller:
                    if (skipMavenMirrors)
                    {
                        break;
                    }

                    AddMirror(mirrors, baseUrl + "/maven" + path, name + "(Maven)");

                    // 只有主镜像提供 /libraries 别名。
                    if (isPrimary)
                    {
                        AddMirror(mirrors, baseUrl + "/libraries" + path, name + "(Libraries)");
                    }

                    break;

                case DownloadUrlKind.Client:
                    // 只有主镜像有 versions/<id>/<id>.jar，第三方镜像走原始路径。
                    if (isPrimary && !string.IsNullOrWhiteSpace(versionId))
                    {
                        var safeId = Uri.EscapeDataString(versionId);
                        AddMirror(mirrors, $"{baseUrl}/versions/{safeId}/{safeId}.jar", name + "(版本)");
                    }

                    AddMirror(mirrors, baseUrl + path, name);
                    break;

                case DownloadUrlKind.Metadata:
                case DownloadUrlKind.AssetIndex:
                    AddMirror(mirrors, baseUrl + path, name);
                    break;
            }
        }

        return mirrors;
    }

    private List<(string Url, string Name)> EnumerateMirrorBases()
    {
        var bases = new List<(string Url, string Name)>();
        AddBase(bases, MirrorBase, "BMCLAPI");

        foreach (var extra in AdditionalMirrorBases)
        {
            AddBase(bases, extra, null);
        }

        return bases;
    }

    private static void AddBase(List<(string Url, string Name)> bases, string? url, string? name)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var normalized = url.Trim().TrimEnd('/');
        if (normalized.Length == 0
            || bases.Any(item => string.Equals(item.Url, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        bases.Add((normalized, name ?? MirrorDisplayName(normalized)));
    }

    private static void AddMirror(List<DownloadCandidate> mirrors, string url, string name)
    {
        if (!mirrors.Any(item => string.Equals(item.Url, url, StringComparison.OrdinalIgnoreCase)))
        {
            mirrors.Add(new DownloadCandidate(url, name));
        }
    }

    private static string MirrorDisplayName(string baseUrl)
    {
        var host = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri.Host : baseUrl;

        if (host.Contains("minguncle", StringComparison.OrdinalIgnoreCase))
        {
            return "MCMirror";
        }

        if (host.Contains("hkmc", StringComparison.OrdinalIgnoreCase))
        {
            return "MC光速";
        }

        return host;
    }

    private void AddModLoaderMetadataMirrors(List<DownloadCandidate> mirrors, Uri uri)
    {
        var host = uri.Host;
        var path = uri.AbsolutePath;

        foreach (var (baseUrl, name) in EnumerateMirrorBases())
        {
            if (host.Equals("meta.fabricmc.net", StringComparison.OrdinalIgnoreCase))
            {
                AddMirror(mirrors, baseUrl + "/fabric-meta" + path, name + "(Fabric Meta)");
                continue;
            }

            if (host.Equals("meta.quiltmc.org", StringComparison.OrdinalIgnoreCase))
            {
                // BMCLAPI 的 Quilt 列表从 2023 年起未更新（加载器停在 0.23.0、
                // 游戏列表没有 26.x），会让人装到读不了新版 class 文件的旧加载器，
                // 因此 Quilt 元数据只走官方。
                continue;
            }

            if (host.Equals("files.minecraftforge.net", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/promotions_slim.json", StringComparison.OrdinalIgnoreCase))
            {
                AddMirror(mirrors, baseUrl + "/forge/promos", name + "(Forge Promos)");
                continue;
            }

            if (host.Equals("maven.neoforged.net", StringComparison.OrdinalIgnoreCase)
                && path.StartsWith("/api/maven/versions/releases/", StringComparison.OrdinalIgnoreCase))
            {
                // 镜像的 NeoForge 元数据走 details 接口，返回的是 files 不是 versions。
                AddMirror(
                    mirrors,
                    baseUrl + "/neoforge/meta/api/maven/details/releases/" +
                    path["/api/maven/versions/releases/".Length..],
                    name + "(NeoForge Meta)");
            }
        }
    }

    private void AddModPlatformMirrors(List<DownloadCandidate> mirrors, string url)
    {
        // 允许调用方配置自定义 Mod 平台镜像，空白时回退默认地址。
        var baseUrl = string.IsNullOrWhiteSpace(ModMirrorBase)
            ? DefaultModMirrorBase
            : ModMirrorBase.Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
        {
            baseUrl = DefaultModMirrorBase;
        }

        // Modrinth / CurseForge 的国内镜像接口和 CDN 路径不一样，要分别重写。
        var replacements = new (string From, string To)[]
        {
            ("https://api.modrinth.com/", baseUrl + "/modrinth/"),
            ("https://staging-api.modrinth.com/", baseUrl + "/modrinth/"),
            ("https://cdn.modrinth.com/", baseUrl + "/"),
            ("https://api.curseforge.com/", baseUrl + "/curseforge/"),
            ("https://edge.forgecdn.net/", baseUrl + "/"),
            ("https://mediafilez.forgecdn.net/", baseUrl + "/"),
            ("https://media.forgecdn.net/", baseUrl + "/"),
        };

        foreach (var (from, to) in replacements)
        {
            if (url.StartsWith(from, StringComparison.OrdinalIgnoreCase))
            {
                mirrors.Add(new DownloadCandidate(to + url[from.Length..], "MCIMirror"));
            }
        }
    }

    private string NormalizeOfficial(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsOfficialHost(uri.Host))
        {
            return url;
        }

        var upgraded = "https://" + url["http://".Length..];
        _log.Trace($"下载地址已升级为 https：{upgraded}");
        return upgraded;
    }

    public static bool IsOfficialHost(string host) =>
        OfficialHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase)
                               || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
}
