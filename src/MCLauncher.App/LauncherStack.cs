using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using MCLauncher.Core.Connect;
using MCLauncher.Core.Logging;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Services.Auth;
using MCLauncher.Core.Utils;

namespace MCLauncher.App;

public sealed class InstalledVersionInfo
{
    public required string Id { get; init; }

    public string? BaseVersionId { get; init; }

    public string? Type { get; init; }

    public string LoaderName { get; init; } = "原版";

    public string? LoaderVersion { get; init; }

    public string? LoaderText { get; init; }

    public string GameDirectory { get; init; } = string.Empty;

    public string Display => Id;

    // 实例图标：自定义图片优先，否则按加载器取内置 logo；由首页在选择列表里填充。
    public ImageSource? Icon { get; set; }

    public string VersionText => BaseVersionId ?? Id;

    public string Subtitle => string.IsNullOrWhiteSpace(LoaderText)
        ? VersionText
        : $"{VersionText}，{LoaderText}";

    public bool HasLoader => !string.IsNullOrWhiteSpace(LoaderText);

    public override string ToString() => Display;
}

public sealed class GameCrashedEventArgs : EventArgs
{
    public required CrashReport Report { get; init; }

    public required string InstanceId { get; init; }

    public required string InstanceName { get; init; }

    public string InstanceDirectory { get; init; } = string.Empty;
}

public sealed class LauncherStack : IDisposable
{
    public required Core.Abstractions.ILogger Log { get; init; }

    public required ConfigService Config { get; init; }

    public required AccountService Accounts { get; init; }

    public required HttpDownloader Downloader { get; init; }

    public required DownloadSourceResolver Resolver { get; init; }

    public required DownloadBatch Batch { get; init; }

    public required VersionRepository Repository { get; init; }

    public required VersionManifestService Manifests { get; init; }

    public required GameInstaller Installer { get; init; }

    public required JavaService Java { get; init; }

    public required ZuluJavaService ZuluJava { get; init; }

    public required LaunchArgumentBuilder ArgumentBuilder { get; init; }

    public required GameLauncher Launcher { get; init; }

    public required GameLaunchService LaunchService { get; init; }

    public required InstanceService Instances { get; init; }

    public required ModLoaderService ModLoaders { get; init; }

    public required MicrosoftAuthService MicrosoftAuth { get; init; }

    public required AccountHealthService AccountHealth { get; init; }

    public required AuthlibAuthService AuthlibAuth { get; init; }

    public required AuthlibInjectorService AuthlibInjector { get; init; }

    public required MinecraftProfileService Profiles { get; init; }

    public required ModpackImporter Modpacks { get; init; }

    public required ResourceRepository Resources { get; init; }

    public required ServerListService ServerList { get; init; }

    public required CurseForgeService CurseForge { get; init; }

    public required ModrinthService Modrinth { get; init; }

    public required McmodService Mcmod { get; init; }

    public required ResourceDownloadService ResourceDownloads { get; init; }

    public required ResourceUpdateService ResourceUpdates { get; init; }

    public required ResourceDependencyService ResourceDependencies { get; init; }

    public required GameUpdateService GameUpdates { get; init; }

    public required DirectConnectService DirectConnect { get; init; }

    public required FrpService Frp { get; init; }

    public required SakuraFrpApi SakuraFrp { get; init; }

    public required TerracottaService Terracotta { get; init; }

    public LaunchLogBuffer LaunchLog { get; } = new();

    public event EventHandler? Changed;

    public event EventHandler<GameCrashedEventArgs>? GameCrashed;

    public string GameRoot =>
        Config.Settings.SelectedGameFolder
        ?? Config.EnsureDefaultGameFolder(AppContext.BaseDirectory);

    public static LauncherStack Create(ConfigService config, Core.Abstractions.ILogger log)
    {
        var downloader = new HttpDownloader(log);
        var resolver = new DownloadSourceResolver(log)
        {
            VersionListSource = config.Settings.VersionListSource,
            FileSource = config.Settings.FileSource,
            MirrorBase = string.IsNullOrWhiteSpace(config.Settings.MirrorBase)
                ? DownloadSourceResolver.DefaultMirrorBase
                : config.Settings.MirrorBase!,
        };

        // 自动选源要按镜像连通性决定候选顺序，后台探测，不阻塞启动。
        if (config.Settings.VersionListSource == DownloadSourcePreference.Auto
            || config.Settings.FileSource == DownloadSourcePreference.Auto)
        {
            _ = ProbeMirrorAsync(downloader, resolver, log);
        }

        var batch = new DownloadBatch(downloader, log);
        var repository = new VersionRepository(new VersionResolver(log), log);
        var manifests = new VersionManifestService(downloader, resolver, log, Path.Combine(config.ConfigDirectory, "cache"));
        var installer = new GameInstaller(downloader, resolver, batch, repository, log);
        var javaRoot = Path.Combine(config.ConfigDirectory, "java");
        var java = new JavaService(log, javaRoot);
        var zuluJava = new ZuluJavaService(downloader, batch, java, log, javaRoot);
        var forgeInstaller = new ForgeInstallerService(
            downloader, resolver, installer, java, log, zuluJava,
            () => config.Settings.EffectiveDownloadThreads);
        var argumentBuilder = new LaunchArgumentBuilder(log);
        var launcher = new GameLauncher(log);
        var authlibAuth = new AuthlibAuthService(downloader, log);
        var authlibInjector = new AuthlibInjectorService(downloader, log);
        var accounts = new AccountService(config, log);
        var msAuth = new MicrosoftAuthService(downloader, config, log);
        var profiles = new MinecraftProfileService(downloader, log);
        var resources = new ResourceRepository(log);
        var modpacks = new ModpackImporter(downloader, resolver, resources, log);
        var curseForge = new CurseForgeService(
            downloader, resolver, config.ResolveCurseForgeApiKey(), log);
        var modrinth = new ModrinthService(downloader, resolver, log);
        var mcmod = new McmodService(log);
        var instances = new InstanceService(repository, config, manifests, log);
        var modLoaders = new ModLoaderService(downloader, resolver, repository, installer, forgeInstaller, log);
        // 单个文件下载时用设置里的线程数，多余连接交给分片并行下载
        var resourceDownloads = new ResourceDownloadService(
            downloader, resolver, log, () => config.Settings.EffectiveDownloadThreads);
        var resourceUpdates = new ResourceUpdateService(curseForge, modrinth, log);
        var resourceDependencies = new ResourceDependencyService(resources, modrinth, curseForge, log);
        var gameUpdates = new GameUpdateService(
            installer, modLoaders, repository, manifests, resources,
            resourceUpdates, resourceDependencies, resourceDownloads, log);

        return new LauncherStack
        {
            Log = log,
            Config = config,
            Accounts = accounts,
            Downloader = downloader,
            Resolver = resolver,
            Batch = batch,
            Repository = repository,
            Manifests = manifests,
            Installer = installer,
            Java = java,
            ZuluJava = zuluJava,
            ArgumentBuilder = argumentBuilder,
            Launcher = launcher,
            LaunchService = new GameLaunchService(
                repository, installer, java, argumentBuilder, launcher, authlibAuth, authlibInjector, log),
            Instances = instances,
            ModLoaders = modLoaders,
            MicrosoftAuth = msAuth,
            AccountHealth = new AccountHealthService(accounts, msAuth, authlibAuth, config, log),
            AuthlibAuth = authlibAuth,
            AuthlibInjector = authlibInjector,
            Profiles = profiles,
            Modpacks = modpacks,
            Resources = resources,
            ServerList = new ServerListService(log),
            CurseForge = curseForge,
            Modrinth = modrinth,
            Mcmod = mcmod,
            ResourceDownloads = resourceDownloads,
            ResourceUpdates = resourceUpdates,
            ResourceDependencies = resourceDependencies,
            GameUpdates = gameUpdates,
            DirectConnect = new DirectConnectService(log),
            Frp = new FrpService(log, config.ConfigDirectory, downloader),
            SakuraFrp = new SakuraFrpApi(downloader, log),
            Terracotta = new TerracottaService(log, config.ConfigDirectory),
        };
    }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public void NotifyGameCrashed(GameCrashedEventArgs args) => GameCrashed?.Invoke(this, args);

    public static string OfficialGameFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    public IReadOnlyList<string> GameFolders => Config.Settings.GameFolders;

    public static string NormalizeGameFolder(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (ArgumentException)
        {
            return path.Trim();
        }
    }

    public static bool IsSameGameFolder(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(NormalizeGameFolder(a!), NormalizeGameFolder(b!), StringComparison.OrdinalIgnoreCase);

    public bool SelectGameFolder(string path)
    {
        var normalized = NormalizeGameFolder(path);
        if (!Directory.Exists(normalized))
        {
            return false;
        }

        if (!Config.Settings.GameFolders.Any(folder => IsSameGameFolder(folder, normalized)))
        {
            Config.Settings.GameFolders.Add(normalized);
        }

        Config.Settings.SelectedGameFolder = normalized;
        Config.Save();
        RaiseChanged();
        return true;
    }

    public bool AddGameFolder(string path)
    {
        var normalized = NormalizeGameFolder(path);
        if (!Directory.Exists(normalized))
        {
            return false;
        }

        if (Config.Settings.GameFolders.Any(folder => IsSameGameFolder(folder, normalized)))
        {
            return false;
        }

        Config.Settings.GameFolders.Add(normalized);
        Config.Save();
        RaiseChanged();
        return true;
    }

    public bool RemoveGameFolder(string path)
    {
        if (Config.Settings.GameFolders.Count <= 1)
        {
            return false;
        }

        var existing = Config.Settings.GameFolders
            .FirstOrDefault(folder => IsSameGameFolder(folder, path));

        if (existing is null)
        {
            return false;
        }

        Config.Settings.GameFolders.Remove(existing);

        if (IsSameGameFolder(Config.Settings.SelectedGameFolder, existing))
        {
            Config.Settings.SelectedGameFolder = Config.Settings.GameFolders[0];
        }

        Config.Save();
        RaiseChanged();
        return true;
    }

    public IReadOnlyList<InstalledVersionInfo> GetInstalledVersions()
    {
        var result = new List<InstalledVersionInfo>();
        var gameRoot = GameRoot;

        foreach (var id in Instances.ListVisibleInstanceIds(gameRoot))
        {
            var leaf = Repository.TryLoad(gameRoot, id);
            if (leaf is null)
            {
                continue;
            }

            GameVersionJson merged;
            try
            {
                merged = Repository.Resolve(gameRoot, id);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException)
            {
                // 单个实例坏了别让整个列表加载失败。
                Log.Warn($"解析实例 {id} 的版本文件失败，已退化为只读取 leaf", ex);
                merged = leaf;
            }

            var baseVersionId = ResolveBaseVersionId(merged, leaf.Id ?? id, leaf.InheritsFrom);
            var (loaderName, loaderVersion, loaderText) = DetectLoaderDetails(merged, leaf.Id ?? id);

            result.Add(new InstalledVersionInfo
            {
                Id = id,
                BaseVersionId = baseVersionId,
                Type = merged.Type,
                LoaderName = loaderName,
                LoaderVersion = loaderVersion,
                LoaderText = loaderText,
                GameDirectory = gameRoot,
            });
        }

        result.Sort((a, b) =>
        {
            var byBase = string.Compare(a.BaseVersionId ?? a.Id, b.BaseVersionId ?? b.Id, StringComparison.OrdinalIgnoreCase);
            if (byBase != 0)
            {
                return byBase;
            }

            return string.Compare(b.Id, a.Id, StringComparison.OrdinalIgnoreCase);
        });

        return result;
    }

    private string? ResolveBaseVersionId(GameVersionJson merged, string leafId, string? parentId)
    {
        var args = FlattenGameArgs(merged);
        var fmlMc = TryGetFlagArg(args, "--fml.mcVersion");
        if (!string.IsNullOrWhiteSpace(fmlMc))
        {
            return fmlMc.Trim();
        }

        if (!string.IsNullOrWhiteSpace(merged.ClientVersion))
        {
            return merged.ClientVersion!.Trim();
        }

        var hasLoader = HasLoaderMarker(args, merged.Libraries);
        if (!hasLoader)
        {
            // 早期自建原版实例只把 id 改成实例名、没有 clientVersion，先把实例名当版本号就会去拉
            // 不存在的版本（例如 loader/Eternal/...）。优先从客户端 jar 内的 version.json 还原真实版本。
            if (!string.IsNullOrWhiteSpace(leafId))
            {
                var vanilla = Instances.ReadJarGameVersion(GameRoot, leafId);
                if (!string.IsNullOrWhiteSpace(vanilla))
                {
                    return vanilla;
                }
            }

            if (!string.IsNullOrWhiteSpace(merged.Id))
            {
                return merged.Id!.Trim();
            }
        }

        foreach (var library in merged.Libraries ?? new List<Library>())
        {
            var parts = (library.Name ?? string.Empty).Split(':');
            if (parts.Length < 3) continue;
            var (group, artifact, version) = (parts[0], parts[1], parts[2]);
            if (string.IsNullOrWhiteSpace(version)) continue;
            version = version.Trim();

            if (group == "net.fabricmc" && artifact == "intermediary")
            {
                return version;
            }

            if (group == "org.quiltmc" && artifact == "hashed")
            {
                return version;
            }

            if (group == "net.neoforged" && artifact == "neoforge")
            {
                var neoBase = TryResolveNeoForgeBaseVersion(version);
                if (!string.IsNullOrWhiteSpace(neoBase))
                {
                    return neoBase;
                }
            }

            if (group == "net.minecraftforge" && (artifact == "forge" || artifact == "fmlloader"))
            {
                var forgeBase = TryResolveForgeBaseVersion(version);
                if (!string.IsNullOrWhiteSpace(forgeBase))
                {
                    return forgeBase;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(leafId))
        {
            var vanilla = Instances.ReadJarGameVersion(GameRoot, leafId);
            if (!string.IsNullOrWhiteSpace(vanilla))
            {
                return vanilla;
            }
        }

        // 库坐标看不出原版版本时（例如 1.20.1 的 NeoForge 47.x），用继承的父版本兜底。
        if (!string.IsNullOrWhiteSpace(parentId))
        {
            return parentId.Trim();
        }

        return null;
    }

    // Forge 坐标的版本形如 1.20.4-49.0.30 / 26.3-66.1.9，连字符前是 Minecraft 版本，后面才是加载器版本。
    private static string? TryResolveForgeBaseVersion(string version)
    {
        var dash = version.IndexOf('-', StringComparison.Ordinal);
        if (dash <= 0)
        {
            return null;
        }

        var mcVersion = version[..dash].Trim();
        return IsLikelyMinecraftVersion(mcVersion) ? mcVersion : null;
    }

    // NeoForge 坐标版本通常不带连字符：1.20 时代 20.4.237 → 1.20.4（21.0.167 → 1.21）；
    // 年份版本（26.x）起前缀直接是 Minecraft 版本，如 26.3.0.119 → 26.3；
    // 旧版 1.20.1 的 47.1.x 光看版本号无法还原，返回 null 交给 jar / 父版本兜底。
    private static string? TryResolveNeoForgeBaseVersion(string version)
    {
        var dash = version.IndexOf('-', StringComparison.Ordinal);
        if (dash > 0)
        {
            var prefix = version[..dash].Trim();
            // 少数坐标直接写成 <MC 版本>-<加载器版本>，连字符前就是原版版本。
            if (prefix.StartsWith("1.", StringComparison.Ordinal) && IsLikelyMinecraftVersion(prefix))
            {
                return prefix;
            }
        }

        var core = dash > 0 ? version[..dash].Trim() : version;
        var parts = core.Split('.');
        if (parts.Length < 2
            || !int.TryParse(parts[0], out var major)
            || !int.TryParse(parts[1], out var minor))
        {
            return null;
        }

        // 1.20.1 的 NeoForge 沿用 Forge 的 47.x 版本号，不能按年份版本规则推断。
        if (major == 47)
        {
            return null;
        }

        if (major is >= 20 and <= 21)
        {
            return minor > 0 ? $"1.{major}.{minor}" : $"1.{major}";
        }

        if (major >= 22)
        {
            return $"{major}.{minor}";
        }

        return null;
    }

    private static bool IsLikelyMinecraftVersion(string value) =>
        McVersionUtil.IsPlainRelease(value)
        || McVersionUtil.IsSnapshot(value)
        || McVersionUtil.IsOldAlphaBeta(value);

    private static bool HasLoaderMarker(IReadOnlyList<string> args, List<Library>? libraries)
    {
        foreach (var a in args)
        {
            if (a == "--fml.forgeVersion" || a == "--fml.neoForgeVersion" || a == "--fml.mcVersion")
            {
                return true;
            }
        }

        if (libraries is null) return false;

        foreach (var library in libraries)
        {
            var name = library.Name ?? string.Empty;
            var lower = name.ToLowerInvariant();

            if (lower.Contains("fabric-loader")
                || lower.Contains("quilt-loader")
                || lower.Contains("neoforged")
                || lower.Contains("minecraftforge")
                || lower.Contains("cleanroommc")
                || lower.Contains("liteloader")
                || (lower.Contains("optifine") && !lower.Contains("launchwrapper"))
                || lower.Contains("cpw.mods"))
            {
                return true;
            }
        }

        return false;
    }

    private static (string Name, string? Version, string? Text) DetectLoaderDetails(
        GameVersionJson merged, string leafId)
    {
        var args = FlattenGameArgs(merged);

        // NeoForge 里也含 minecraftforge 坐标，要先于 Forge 判断。
        var neoForgeArg = TryGetFlagArg(args, "--fml.neoForgeVersion");
        if (!string.IsNullOrWhiteSpace(neoForgeArg))
        {
            return ("NeoForge", neoForgeArg.Trim(), Describe("NeoForge", neoForgeArg.Trim()));
        }

        var forgeArg = TryGetFlagArg(args, "--fml.forgeVersion");
        if (!string.IsNullOrWhiteSpace(forgeArg))
        {
            return ("Forge", forgeArg.Trim(), Describe("Forge", forgeArg.Trim()));
        }

        foreach (var library in merged.Libraries ?? new List<Library>())
        {
            var parts = (library.Name ?? string.Empty).Split(':');
            if (parts.Length < 3) continue;
            var (group, artifact, version) = (parts[0], parts[1], parts[2]);
            version = version.Trim();

            if ((group == "net.neoforged" && artifact == "neoforge")
                || (group == "net.neoforged.fancymodloader" && (artifact == "loader" || artifact == "core")))
            {
                return ("NeoForge", version, Describe("NeoForge", version));
            }

            if ((group == "net.minecraftforge" && (artifact == "forge" || artifact == "fmlloader"))
                || (group == "cpw.mods" && artifact == "forge"))
            {
                return ("Forge", version, Describe("Forge", version));
            }

            if (group == "net.fabricmc" && artifact == "fabric-loader")
            {
                return ("Fabric", version, Describe("Fabric", version));
            }

            if (group == "org.quiltmc" && artifact == "quilt-loader")
            {
                return ("Quilt", version, Describe("Quilt", version));
            }

            if (group == "com.cleanroommc" && artifact == "cleanroom")
            {
                return ("Cleanroom", version, Describe("Cleanroom", version));
            }

            if (group == "com.mumfrey" && artifact == "liteloader")
            {
                return ("LiteLoader", version, Describe("LiteLoader", version));
            }

            if ((group == "net.optifine" || group == "optifine")
                && !artifact.Contains("launchwrapper", StringComparison.OrdinalIgnoreCase))
            {
                return ("OptiFine", version, Describe("OptiFine", version));
            }
        }

        var mainClass = (merged.MainClass ?? string.Empty).ToLowerInvariant();
        if (mainClass.Contains("neoforged")) return ("NeoForge", null, "NeoForge");
        if (mainClass.Contains("minecraftforge")) return ("Forge", null, "Forge");
        if (mainClass.Contains("fabricmc")) return ("Fabric", null, "Fabric");
        if (mainClass.Contains("quiltmc")) return ("Quilt", null, "Quilt");

        var kind = DetectLoader(leafId);
        if (kind == "原版")
        {
            return ("原版", null, null);
        }

        var guessed = GuessLoaderVersionFromId(leafId, kind);
        return (kind, guessed, Describe(kind, guessed));
    }

    private static List<string> FlattenGameArgs(GameVersionJson json)
    {
        var args = new List<string>();

        if (json.Arguments?.Game is { Count: > 0 })
        {
            foreach (var entry in json.Arguments.Game)
            {
                if (!entry.Applies()) continue;
                args.AddRange(entry.Values.Where(v => !string.IsNullOrWhiteSpace(v)));
            }
        }

        if (!string.IsNullOrWhiteSpace(json.MinecraftArguments))
        {
            var legacy = SplitShellLike(json.MinecraftArguments);
            args.AddRange(legacy);
        }

        return args;
    }

    private static string? TryGetFlagArg(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (string.Equals(a, flag, StringComparison.Ordinal))
            {
                if (i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                {
                    return args[i + 1];
                }

                continue;
            }

            if (a.StartsWith(flag + "=", StringComparison.Ordinal))
            {
                return a[(flag.Length + 1)..];
            }
        }

        return null;
    }

    private static IEnumerable<string> SplitShellLike(string input)
    {
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in input)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    public static string DetectLoader(string versionId)
    {
        var id = versionId.ToLowerInvariant();

        // 顺序不能反：neoforge-21.1.0 里也含 "forge-"。
        if (id.Contains("neoforge")) return "NeoForge";
        if (id.Contains("-forge") || id.Contains("forge-")) return "Forge";
        if (id.Contains("quilt")) return "Quilt";
        if (id.Contains("fabric")) return "Fabric";
        if (id.Contains("optifine")) return "OptiFine";
        if (id.Contains("liteloader")) return "LiteLoader";

        return "原版";
    }

    private static string Describe(string kind, string? version) =>
        string.IsNullOrWhiteSpace(version) ? kind : $"{kind} {version}";

    private static string? GuessLoaderVersionFromId(string versionId, string kind)
    {
        var id = versionId;
        return kind switch
        {
            "Fabric" => SliceBetween(id, "fabric-loader-", "-"),
            "Quilt" => SliceBetween(id, "quilt-loader-", "-"),
            "NeoForge" => SliceAfter(id, "neoforge-"),
            "Forge" => SliceAfter(id, "-forge-"),
            "OptiFine" => SliceAfter(id, "optifine-"),
            _ => null,
        };
    }

    private static string? SliceAfter(string text, string marker)
    {
        var index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return index < 0 ? null : text[(index + marker.Length)..];
    }

    private static string? SliceBetween(string text, string marker, string terminator)
    {
        var after = SliceAfter(text, marker);
        if (after is null) return null;
        var end = after.IndexOf(terminator, StringComparison.Ordinal);
        return end < 0 ? after : after[..end];
    }

    public string GetInstanceDirectory(string versionId, bool isolated) =>
        isolated ? VersionRepository.VersionDirectory(GameRoot, versionId) : GameRoot;

    public bool IsIsolated(string versionId) =>
        Instances.IsIsolated(GameRoot, versionId, Config.Settings.DefaultIsolation);

    public async Task<InstallReport> InstallVersionAsync(
        string versionId,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var entry = await Manifests.FindAsync(versionId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"版本清单里找不到 {versionId}");

        var version = await Manifests.GetVersionJsonAsync(entry, ct).ConfigureAwait(false);
        version.Id = entry.Id;

        var report = await Installer
            .InstallVersionAsync(GameRoot, version, BuildInstallOptions(), progress, ct)
            .ConfigureAwait(false);

        RaiseChanged();
        return report;
    }

    public async Task<InstallReport> CompleteVersionAsync(
        string versionId,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var report = await Installer
            .EnsureCompleteAsync(GameRoot, versionId, BuildInstallOptions(), progress, ct)
            .ConfigureAwait(false);

        RaiseChanged();
        return report;
    }

    public async Task<GameVersionJson> GetBaseVersionJsonAsync(
        string versionId,
        CancellationToken ct = default)
    {
        var installed = Repository.TryLoad(GameRoot, versionId);
        if (installed is { InheritsFrom: null })
        {
            installed.Id = versionId;
            return installed;
        }

        var entry = await Manifests.FindAsync(versionId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"版本清单里找不到原版 {versionId}");

        var version = await Manifests.GetVersionJsonAsync(entry, ct).ConfigureAwait(false);
        version.Id = versionId;
        version.InheritsFrom = null;
        return version;
    }

    // 基底被删掉后加载器实例要自愈，而不是报「找不到被继承的版本」。
    public async Task<IReadOnlyList<string>> EnsureInheritanceChainAsync(
        string versionId,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        var missing = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inheritedFrom = Repository.TryLoad(GameRoot, versionId)?.InheritsFrom;

        while (!string.IsNullOrWhiteSpace(inheritedFrom) && visited.Add(inheritedFrom))
        {
            var parent = Repository.TryLoad(GameRoot, inheritedFrom);
            if (parent is null)
            {
                missing.Add(inheritedFrom);
                break;
            }

            inheritedFrom = parent.InheritsFrom;
        }

        for (var i = missing.Count - 1; i >= 0; i--)
        {
            var baseId = missing[i];
            var report = await InstallVersionAsync(baseId, progress, ct).ConfigureAwait(false);
            if (!report.Success)
            {
                throw new InvalidOperationException(
                    $"基底版本 {baseId} 补装失败：{report.Failed} 个文件未能下载");
            }
        }

        return missing;
    }

    public InstallOptions BuildInstallOptions() => new()
    {
        DownloadAssets = true,
        ExtractNatives = true,
        CreateLauncherProfiles = true,
        MaxParallel = Config.Settings.EffectiveDownloadThreads,
        VerifyExisting = true,
    };

    private static async Task ProbeMirrorAsync(
        HttpDownloader downloader,
        DownloadSourceResolver resolver,
        Core.Abstractions.ILogger log)
    {
        // 只做 HEAD 探测，不去下载 280KB 的版本清单，
        // 否则镜像稍慢就会把探测拖到超时、误判成不可用并锁死官方源。
        var probeUrl = resolver.MirrorBase + "/mc/game/version_manifest_v2.json";

        try
        {
            var anyTimedOut = false;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                // 每次尝试单独计时：共享 CTS 会让第一次超时把第二次一起取消掉。
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));

                try
                {
                    if (await downloader.ProbeAsync(probeUrl, cts.Token).ConfigureAwait(false))
                    {
                        resolver.SetMirrorReachable(true);
                        log.Info("镜像源探测成功，自动模式优先使用镜像");
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    // 单次超时只记录，继续下一次尝试；任一次超时都要保留，最终日志以它为准。
                    anyTimedOut = true;
                }

                if (attempt == 1)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }

            resolver.SetMirrorReachable(false);
            if (anyTimedOut)
            {
                log.Warn("镜像源探测超时，自动模式改用官方源");
            }
            else
            {
                log.Warn("镜像源探测失败，自动模式改用官方源");
            }
        }
        catch (Exception ex)
        {
            resolver.SetMirrorReachable(false);
            log.Warn("镜像源探测失败，自动模式改用官方源", ex);
        }
    }

    public void Dispose()
    {
        Terracotta.Dispose();
        Frp.Dispose();
        DirectConnect.Dispose();
        Downloader.Dispose();
    }
}
