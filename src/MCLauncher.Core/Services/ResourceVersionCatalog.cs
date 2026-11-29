using MCLauncher.Core.Models;

namespace MCLauncher.Core.Services;

// CurseForge 的 gameVersions 把加载器名和版本号混在一起，分组前要先剔掉
public static class ResourceVersionCatalog
{
    private static readonly HashSet<string> LoaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "forge", "neoforge", "fabric", "quilt", "liteloader", "rift", "cauldron",
    };

    public static bool IsLoaderName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && LoaderNames.Contains(value.Trim());

    public static bool IsGameVersionName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        return !IsLoaderName(text)
               && !text.StartsWith("Java ", StringComparison.OrdinalIgnoreCase)
               && text.Any(char.IsDigit);
    }

    public static bool IsCompatible(
        ResourceVersionInfo version,
        ResourceKind kind,
        string? gameVersion,
        string? loaderName)
    {
        if (!string.IsNullOrWhiteSpace(gameVersion)
            && !version.GameVersions.Any(value =>
                string.Equals(value.Trim(), gameVersion.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (kind != ResourceKind.Mod)
        {
            return true;
        }

        var loader = ModrinthService.NormalizeLoader(loaderName);
        if (loader is null)
        {
            return true;
        }

        var tags = version.Loaders.Count > 0 ? version.Loaders : version.GameVersions;
        var known = tags.Where(IsLoaderName).ToList();

        // 没标加载器的通常是不依赖加载器的通用文件，放行
        return known.Count == 0
               || known.Any(value =>
                   string.Equals(value.Trim(), loader, StringComparison.OrdinalIgnoreCase));
    }

    public static ResourceVersionInfo? PickRecommended(
        IReadOnlyList<ResourceVersionInfo> versions,
        ResourceKind kind,
        string? gameVersion,
        string? loaderName)
    {
        var candidates = versions
            .Where(version => IsCompatible(version, kind, gameVersion, loaderName))
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        var loader = kind == ResourceKind.Mod ? ModrinthService.NormalizeLoader(loaderName) : null;
        if (loader is not null)
        {
            var withLoader = candidates
                .Where(version => version.Loaders.Any(value =>
                    string.Equals(value.Trim(), loader, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (withLoader.Count > 0)
            {
                candidates = withLoader;
            }
        }

        var ordered = candidates.OrderByDescending(version => version.PublishedAt).ToList();
        return ordered.FirstOrDefault(version => version.IsRelease)
               ?? ordered.FirstOrDefault(version =>
                   string.Equals(version.VersionType, "beta", StringComparison.OrdinalIgnoreCase))
               ?? ordered[0];
    }

    public static IReadOnlyList<ResourceVersionGroup> GroupByGameVersion(
        IReadOnlyList<ResourceVersionInfo> versions)
    {
        var map = new Dictionary<string, List<ResourceVersionInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var version in versions)
        {
            foreach (var gameVersion in version.GameVersions
                         .Where(IsGameVersionName)
                         .Select(value => value.Trim())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!map.TryGetValue(gameVersion, out var list))
                {
                    list = new List<ResourceVersionInfo>();
                    map[gameVersion] = list;
                }

                list.Add(version);
            }
        }

        return map
            .Select(pair => new ResourceVersionGroup
            {
                GameVersion = pair.Key,
                Versions = pair.Value
                    .OrderByDescending(version => version.PublishedAt)
                    .ToList(),
            })
            .OrderByDescending(group => group.Versions[0].PublishedAt)
            .ToList();
    }
}
