using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;

namespace MCLauncher.Core.Services;

// libraries 子在前、父在后（classpath 顺序决定同名类优先级）；arguments 父在前、子在后（子才能覆盖默认值）
public sealed class VersionResolver
{
    private readonly ILogger _log;

    public VersionResolver(ILogger log)
    {
        _log = log;
    }

    public IReadOnlyList<GameVersionJson> BuildChain(
        GameVersionJson leaf,
        Func<string, GameVersionJson?> parentLookup)
    {
        var chain = new List<GameVersionJson>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var current = leaf;
        while (current is not null)
        {
            var id = current.Id ?? "(未命名)";
            if (!visited.Add(id))
            {
                throw new InvalidDataException($"版本继承出现循环引用：{string.Join(" → ", visited)} → {id}");
            }

            chain.Add(current);

            if (string.IsNullOrWhiteSpace(current.InheritsFrom))
            {
                break;
            }

            var parent = parentLookup(current.InheritsFrom!);
            if (parent is null)
            {
                throw new InvalidDataException($"找不到被继承的版本：{current.InheritsFrom}（由 {id} 继承）");
            }

            current = parent;
        }

        return chain;
    }

    public GameVersionJson Resolve(GameVersionJson leaf, Func<string, GameVersionJson?> parentLookup)
    {
        var chain = BuildChain(leaf, parentLookup);
        if (chain.Count == 1)
        {
            return leaf;
        }

        _log.Trace($"合并继承链：{string.Join(" → ", chain.Select(v => v.Id))}");

        var merged = chain[^1];
        for (var i = chain.Count - 2; i >= 0; i--)
        {
            merged = Merge(merged, chain[i]);
        }

        merged.InheritsFrom = null;
        return merged;
    }

    public static GameVersionJson Merge(GameVersionJson parent, GameVersionJson child) => new()
    {
        Id = child.Id ?? parent.Id,
        InheritsFrom = null,
        ClientVersion = child.ClientVersion ?? parent.ClientVersion,
        Jar = child.Jar ?? parent.Jar,
        MainClass = child.MainClass ?? parent.MainClass,
        Type = child.Type ?? parent.Type,
        ReleaseTime = child.ReleaseTime ?? parent.ReleaseTime,
        Time = child.Time ?? parent.Time,
        MinecraftArguments = child.MinecraftArguments ?? parent.MinecraftArguments,
        Arguments = MergeArguments(parent.Arguments, child.Arguments),
        AssetIndex = child.AssetIndex ?? parent.AssetIndex,
        Assets = child.Assets ?? parent.Assets,
        JavaVersion = child.JavaVersion ?? parent.JavaVersion,
        Downloads = MergeDownloads(parent.Downloads, child.Downloads),
        Logging = child.Logging ?? parent.Logging,
        ComplianceLevel = child.ComplianceLevel != 0 ? child.ComplianceLevel : parent.ComplianceLevel,
        MinimumLauncherVersion = child.MinimumLauncherVersion != 0
            ? child.MinimumLauncherVersion
            : parent.MinimumLauncherVersion,
        Libraries = MergeLibraries(parent.Libraries, child.Libraries),
    };

    private static ArgumentsBlock? MergeArguments(ArgumentsBlock? parent, ArgumentsBlock? child)
    {
        if (parent is null)
        {
            return child;
        }

        if (child is null)
        {
            return parent;
        }

        var result = new ArgumentsBlock();
        result.Game.AddRange(parent.Game);
        result.Game.AddRange(child.Game);
        result.Jvm.AddRange(parent.Jvm);
        result.Jvm.AddRange(child.Jvm);
        return result;
    }

    private static List<Library>? MergeLibraries(List<Library>? parent, List<Library>? child)
    {
        if (child is null || child.Count == 0)
        {
            return parent;
        }

        if (parent is null || parent.Count == 0)
        {
            return child;
        }

        var result = new List<Library>(child.Count + parent.Count);
        var byKey = new Dictionary<string, Library>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in child)
        {
            if (byKey.TryAdd(library.DedupKey(), library))
            {
                result.Add(library);
            }
        }

        foreach (var library in parent)
        {
            // 同名时子条目优先，但父条目的 downloads/url/classifiers 可能更完整，要按字段补全，
            // 不能整条丢弃父条目，否则继承版本会丢下载地址。
            if (byKey.TryGetValue(library.DedupKey(), out var existing))
            {
                MergeLibraryFields(existing, library);
                continue;
            }

            byKey[library.DedupKey()] = library;
            result.Add(library);
        }

        return result;
    }

    private static void MergeLibraryFields(Library target, Library fallback)
    {
        target.Url ??= fallback.Url;
        target.Natives ??= fallback.Natives;
        target.Extract ??= fallback.Extract;
        target.Rules ??= fallback.Rules;

        if (target.Downloads is null)
        {
            target.Downloads = fallback.Downloads;
            return;
        }

        if (fallback.Downloads is null)
        {
            return;
        }

        target.Downloads.Artifact ??= fallback.Downloads.Artifact;

        if (target.Downloads.Classifiers is null || target.Downloads.Classifiers.Count == 0)
        {
            target.Downloads.Classifiers = fallback.Downloads.Classifiers;
        }
        else if (fallback.Downloads.Classifiers is not null)
        {
            foreach (var (key, value) in fallback.Downloads.Classifiers)
            {
                target.Downloads.Classifiers.TryAdd(key, value);
            }
        }
    }

    private static VersionDownloads? MergeDownloads(VersionDownloads? parent, VersionDownloads? child)
    {
        if (parent is null)
        {
            return child;
        }

        if (child is null)
        {
            return parent;
        }

        return new VersionDownloads
        {
            Client = child.Client ?? parent.Client,
            Server = child.Server ?? parent.Server,
            ClientMappings = child.ClientMappings ?? parent.ClientMappings,
            ServerMappings = child.ServerMappings ?? parent.ServerMappings,
        };
    }
}
