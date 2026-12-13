using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// Mojang 自 26.1 起移除了主菜单的 --versionType 显示。
// 新版客户端仍从 classpath 根读取 version.json，所以把改过 name 的版本文件放进 classpath 最前面，
// 就能让主菜单显示「Minecraft 26.3 忘却的旋律」，且不用修改官方 jar。
// 加载器会从自己的游戏 jar 里读 version.json（Forge/NeoForge 的补丁客户端 jar、Fabric 的客户端副本），
// 目录补丁会被覆盖，因此加载器实例只有在实例设置里勾选「强制显示版本类型」时才会打补丁：
// Forge 把补丁副本换进 classpath，NeoForge 按库目录直接读 minecraft-client-patched，只能原地改写并保留原文件备份。
public static class VersionTypePatchService
{
    private const string PatchFolderName = "version-type-patch";

    private const string ClientJarsFolderName = "client-jars";

    private const string LoaderJarsFolderName = "loader-jars";

    private const string NeoForgePatchedJarGroup = "minecraft-client-patched";

    private const string TitleScreenEntry = "net/minecraft/client/gui/screens/TitleScreen.class";

    private const string MainClassEntry = "net/minecraft/client/main/Main.class";

    private const string VersionJsonEntry = "version.json";

    private const string ManifestEntry = "META-INF/MANIFEST.MF";

    private const string McpVersionClassEntry = "net/minecraftforge/versions/mcp/MCPVersion.class";

    private const string McpPackageSection = "net/minecraftforge/versions/mcp/";

    private const string VanillaMainClass = "net.minecraft.client.main.Main";

    private const string CopyMetaVersion = "v3";

    private static readonly byte[] VersionTypeMarker = "versionType"u8.ToArray();

    public readonly record struct VersionTypePatchResult(
        string? ClasspathDirectory,
        string? ReplacementClientJar,
        IReadOnlyList<LibraryReplacement>? LibraryReplacements);

    public static VersionTypePatchResult TryPrepare(
        string clientJarPath,
        GameVersionJson version,
        string librariesDirectory,
        string versionId,
        string? brand,
        string? configDirectory,
        bool forceForLoader,
        ILogger log)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
        {
            return default;
        }

        var effectiveBrand = string.IsNullOrWhiteSpace(brand)
            ? LaunchArgumentBuilder.BrandVersionType
            : brand.Trim();

        var releaseBrand = string.Equals(effectiveBrand, "release", StringComparison.OrdinalIgnoreCase);

        // NeoForge 26.3 起不再把补丁游戏 jar 放进 classpath，而是按 --fml.neoForgeVersion
        // 直接从 libraryDirectory 读取 minecraft-client-patched，只能原地改写这个 jar。
        var neoForgeJar = FindNeoForgeGameJar(version, librariesDirectory);
        if (neoForgeJar is not null && (releaseBrand || !forceForLoader))
        {
            RestoreLoaderJar(neoForgeJar, configDirectory, log);
        }

        // release 在旧版是「不显示」的约定，新版同样不追加。
        if (releaseBrand)
        {
            return default;
        }

        try
        {
            if (TitleScreenShowsVersionType(clientJarPath))
            {
                // 旧版主菜单本身会显示 --versionType，再改 version.json 会重复。
                return default;
            }

            if (neoForgeJar is not null)
            {
                if (forceForLoader)
                {
                    PatchLoaderJarInPlace(neoForgeJar, effectiveBrand, configDirectory, log);
                }

                return default;
            }

            if (IsLoaderMainClass(version.MainClass))
            {
                if (!forceForLoader)
                {
                    // 加载器会优先读游戏 jar，目录补丁无效；默认不改动任何 jar。
                    return default;
                }

                // 新版 Forge/NeoForge 把打过补丁的游戏类单独打成 jar，当作模块 minecraft 加载，
                // 主菜单只认这个 jar 里的 version.json，必须替换它本身。
                var gameJar = FindLoaderGameJar(version, librariesDirectory);
                if (gameJar is not null)
                {
                    var patchedGameJson = ReadPatchedVersionJson(gameJar, effectiveBrand);
                    if (patchedGameJson is not null)
                    {
                        var gameCopy = PrepareJarCopy(
                            gameJar, versionId, effectiveBrand, patchedGameJson, configDirectory, log);

                        if (gameCopy is not null)
                        {
                            var replacements = new List<LibraryReplacement>
                            {
                                new(gameJar, gameCopy),
                            };

                            // Forge 左下角的「Minecraft x.y」由 MCPVersion 读取 universal jar 的包清单属性，
                            // 与补丁客户端 jar 的 version.json 无关，需要同时替换清单补丁副本。
                            var mcpJar = FindMcpVersionJar(version, librariesDirectory);
                            if (mcpJar is not null)
                            {
                                var mcpCopy = PrepareManifestJarCopy(
                                    mcpJar, versionId, effectiveBrand, configDirectory, log);
                                if (mcpCopy is not null)
                                {
                                    replacements.Add(new LibraryReplacement(mcpJar, mcpCopy));
                                }
                            }

                            return new VersionTypePatchResult(null, null, replacements);
                        }
                    }
                }

                // 兜底：加载器直接从 classpath 末尾的客户端 jar 读取版本信息（Fabric / 旧版加载器）。
                var patchedClient = ReadPatchedVersionJson(clientJarPath, effectiveBrand);
                if (patchedClient is null)
                {
                    return default;
                }

                var replacement = PrepareJarCopy(
                    clientJarPath, versionId, effectiveBrand, patchedClient, configDirectory, log);

                return replacement is null
                    ? default
                    : new VersionTypePatchResult(null, replacement, null);
            }

            var patched = ReadPatchedVersionJson(clientJarPath, effectiveBrand);
            if (patched is null)
            {
                return default;
            }

            var directory = PrepareClasspathPatch(versionId, effectiveBrand, patched, configDirectory, log);
            return directory is null ? default : new VersionTypePatchResult(directory, null, null);
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or JsonException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            log.Warn("生成主菜单版本名补丁失败，本次启动仍使用 --versionType", ex);
            return default;
        }
    }

    // 游戏退出后只清掉本实例的临时客户端副本；多个实例共用游戏目录时互不影响。
    public static void CleanupTransientCopies(string? configDirectory, string? versionId, ILogger? log = null)
    {
        if (string.IsNullOrWhiteSpace(configDirectory) || string.IsNullOrWhiteSpace(versionId))
        {
            return;
        }

        var root = Path.Combine(configDirectory, PatchFolderName, ClientJarsFolderName);
        if (!Directory.Exists(root))
        {
            return;
        }

        var current = ComputeHash(versionId);
        var directory = Path.Combine(root, current);
        if (Directory.Exists(directory))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                log?.Info($"已清理临时客户端副本：{directory}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Warn("清理临时客户端副本失败", ex);
            }
        }

        CleanupLegacyFlatCopies(root, current, log);
    }

    // 旧版本把副本平铺在 client-jars/<hash>/，没有实例分组；新格式实例子目录内部至少有一个副本 hash 子目录。
    private static void CleanupLegacyFlatCopies(string root, string currentHash, ILogger? log)
    {
        try
        {
            foreach (var directory in Directory.GetDirectories(root))
            {
                if (string.Equals(Path.GetFileName(directory), currentHash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Directory.GetDirectories(directory).Length > 0)
                {
                    continue;
                }

                try
                {
                    Directory.Delete(directory, recursive: true);
                    log?.Info($"已清理旧格式临时客户端副本：{directory}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Warn($"清理旧格式临时客户端副本失败：{directory}", ex);
                }
            }

            if (!Directory.EnumerateFileSystemEntries(root).Any())
            {
                Directory.Delete(root);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn("清理旧格式临时客户端副本失败", ex);
        }
    }

    public static string? BuildPatchedJson(string json, string brand)
    {
        if (string.IsNullOrWhiteSpace(brand))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            var nameNode = node?["name"] as JsonValue;
            if (node is null || nameNode is null || !nameNode.TryGetValue<string>(out var name) ||
                string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            if (name.Contains(brand, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            node["name"] = name + " " + brand;
            return JsonUtil.Serialize(node);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadPatchedVersionJson(string jarPath, string brand)
    {
        using var archive = ZipFile.OpenRead(jarPath);
        var entry = archive.GetEntry(VersionJsonEntry);
        if (entry is null)
        {
            return null;
        }

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return BuildPatchedJson(reader.ReadToEnd(), brand);
    }

    // 新版 Forge 把游戏类打进独立的补丁客户端 jar，并当成模块 minecraft 加载，
    // 主菜单只认这个 jar 里的 version.json；找到它才能让品牌生效。
    private static string? FindLoaderGameJar(GameVersionJson version, string librariesDirectory)
    {
        foreach (var library in version.Libraries ?? new List<Library>())
        {
            if (!library.Applies() || library.IsNativeLibrary)
            {
                continue;
            }

            var artifactPath = library.ArtifactPath();
            if (artifactPath is null)
            {
                continue;
            }

            var path = LaunchArgumentBuilder.LibraryPath(librariesDirectory, artifactPath);
            if (File.Exists(path) && IsGameJar(path))
            {
                return path;
            }
        }

        return null;
    }

    // Forge 的 MCPVersion 只存在于 universal jar；左下角的 Minecraft 版本号来自
    // 该 jar 清单里 net/minecraftforge/versions/mcp/ 分段的 Specification-Version。
    private static string? FindMcpVersionJar(GameVersionJson version, string librariesDirectory)
    {
        foreach (var library in version.Libraries ?? new List<Library>())
        {
            if (!library.Applies() || library.IsNativeLibrary)
            {
                continue;
            }

            var artifactPath = library.ArtifactPath();
            if (artifactPath is null
                || !artifactPath.Contains("net/minecraftforge/forge", StringComparison.OrdinalIgnoreCase)
                || !artifactPath.EndsWith("-universal.jar", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = LaunchArgumentBuilder.LibraryPath(librariesDirectory, artifactPath);
            if (File.Exists(path) && HasEntry(path, McpVersionClassEntry))
            {
                return path;
            }
        }

        return null;
    }

    private static bool HasEntry(string jarPath, string entryName)
    {
        try
        {
            using var archive = ZipFile.OpenRead(jarPath);
            return archive.GetEntry(entryName) is not null;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // NeoForge 的 GameLocator 从库目录读取 net/neoforged/minecraft-client-patched/<版本>/。
    private static string? FindNeoForgeGameJar(GameVersionJson version, string librariesDirectory)
    {
        var mainClass = version.MainClass;
        if (string.IsNullOrWhiteSpace(mainClass)
            || !mainClass.Contains("neoforged", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var loaderVersion = FindGameArgumentValue(version, "--fml.neoForgeVersion");
        if (string.IsNullOrWhiteSpace(loaderVersion))
        {
            return null;
        }

        var path = Path.Combine(
            librariesDirectory,
            "net",
            "neoforged",
            NeoForgePatchedJarGroup,
            loaderVersion,
            $"{NeoForgePatchedJarGroup}-{loaderVersion}.jar");

        return File.Exists(path) && IsGameJar(path) ? path : null;
    }

    private static string? FindGameArgumentValue(GameVersionJson version, string name)
    {
        string? previous = null;
        foreach (var entry in version.Arguments?.Game ?? new List<ArgumentEntry>())
        {
            foreach (var value in entry.Values)
            {
                if (string.Equals(previous, name, StringComparison.Ordinal))
                {
                    return value;
                }

                previous = value;
            }
        }

        return null;
    }

    private static bool IsGameJar(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.GetEntry(MainClassEntry) is not null
                   && archive.GetEntry(VersionJsonEntry) is not null;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or UnauthorizedAccessException)
        {
            // 损坏或不可读的库跳过，让启动流程自己报错。
            return false;
        }
    }

    // 原版客户端用目录补丁：目录排在 classpath 最前，客户端从 classpath 根读到改过的 version.json。
    private static string? PrepareClasspathPatch(
        string versionId,
        string brand,
        string patchedJson,
        string configDirectory,
        ILogger log)
    {
        var directory = Path.Combine(configDirectory, PatchFolderName, ComputeHash(versionId + "\n" + brand));
        PathUtil.EnsureDirectory(directory);
        var path = Path.Combine(directory, "version.json");

        if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), patchedJson, StringComparison.Ordinal))
        {
            File.WriteAllText(path, patchedJson, new UTF8Encoding(false));
        }

        log.Info($"已生成主菜单版本名补丁：{path}");
        return directory;
    }

    // NeoForge 的补丁游戏 jar 只能原地修改；原 version.json 备份与 jar 放在同一目录，移动游戏目录时会一起移动。
    private static void PatchLoaderJarInPlace(
        string jarPath,
        string brand,
        string configDirectory,
        ILogger log)
    {
        var current = ReadVersionJson(jarPath);
        if (current is null)
        {
            return;
        }

        var sidecar = LoaderJarSidecarPath(configDirectory, jarPath);
        string original;
        if (File.Exists(sidecar))
        {
            original = File.ReadAllText(sidecar);
            if (!HasVersionName(original))
            {
                log.Warn($"加载器 jar 的原始版本文件备份无效，跳过原地修改：{sidecar}");
                return;
            }
        }
        else if (ContainsBrand(current, brand))
        {
            // 备份丢失但 jar 已被改过：不能把带品牌的当前值当原始值再次追加。
            var derived = TryDeriveOriginal(current, brand);
            if (derived is null)
            {
                log.Warn($"加载器 jar 的版本文件备份缺失且已包含品牌，跳过以免重复叠加：{jarPath}");
                return;
            }

            original = derived;
            SaveSidecar(sidecar, original);
        }
        else
        {
            original = current;
            SaveSidecar(sidecar, original);
        }

        if (ContainsBrand(current, brand))
        {
            // 已经改过，避免每次启动都重写几十 MB 的 jar。
            return;
        }

        var patched = BuildPatchedJson(original, brand);
        if (patched is not null && TryReplaceJarVersionJson(jarPath, patched, log))
        {
            log.Info($"已原地更新加载器游戏 jar 的版本名用于显示版本类型：{jarPath}");
        }
    }

    private static void RestoreLoaderJar(string jarPath, string configDirectory, ILogger log)
    {
        var sidecar = LoaderJarSidecarPath(configDirectory, jarPath);
        if (!File.Exists(sidecar))
        {
            return;
        }

        try
        {
            var original = File.ReadAllText(sidecar);
            if (!HasVersionName(original))
            {
                log.Warn($"加载器 jar 的原始版本文件备份无效，跳过恢复：{sidecar}");
                return;
            }

            if (VersionNameContains(original, LaunchArgumentBuilder.BrandVersionType))
            {
                // 备份本身已带品牌，说明被污染；写回会把品牌固化进 jar，保留 sidecar 供人工检查。
                log.Warn($"加载器 jar 的原始版本文件备份已包含品牌，跳过恢复：{sidecar}");
                return;
            }

            if (TryReplaceJarVersionJson(jarPath, original, log))
            {
                TryDelete(sidecar);
                log.Info($"已恢复加载器游戏 jar 的版本名：{jarPath}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn("恢复加载器游戏 jar 的版本名失败", ex);
        }
    }

    // 新位置与 jar 同目录；旧版本按 jar 绝对路径 hash 存在配置目录，新位置不存在时迁移过来。
    private static string LoaderJarSidecarPath(string configDirectory, string jarPath)
    {
        var path = jarPath + GameInstaller.PatchedJarSidecarSuffix;
        if (File.Exists(path))
        {
            return path;
        }

        var legacy = Path.Combine(
            configDirectory,
            PatchFolderName,
            LoaderJarsFolderName,
            ComputeHash(jarPath) + ".original.json");
        if (!File.Exists(legacy))
        {
            return path;
        }

        try
        {
            File.Move(legacy, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 迁移失败时继续使用旧位置，至少还能恢复。
            return legacy;
        }
    }

    private static void SaveSidecar(string sidecarPath, string original)
    {
        var directory = Path.GetDirectoryName(sidecarPath);
        if (!string.IsNullOrEmpty(directory))
        {
            PathUtil.EnsureDirectory(directory);
        }

        // 先写同目录临时文件再原子替换，避免中途崩溃留下截断的备份。
        var tempPath = sidecarPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, original, new UTF8Encoding(false));
            File.Move(tempPath, sidecarPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    // 备份丢失时只能剥离已知品牌；未知品牌不猜，避免误删版本名里的正常内容。
    private static string? TryDeriveOriginal(string currentJson, string brand)
    {
        try
        {
            var node = JsonNode.Parse(currentJson) as JsonObject;
            if (node?["name"] is not JsonValue nameValue
                || !nameValue.TryGetValue<string>(out var name)
                || string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            foreach (var known in new[] { brand, LaunchArgumentBuilder.BrandVersionType })
            {
                if (string.IsNullOrWhiteSpace(known))
                {
                    continue;
                }

                var suffix = " " + known;
                if (!name.EndsWith(suffix, StringComparison.Ordinal))
                {
                    continue;
                }

                node["name"] = name[..^suffix.Length];
                return JsonUtil.Serialize(node);
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasVersionName(string json)
    {
        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            return node?["name"] is JsonValue nameValue
                   && nameValue.TryGetValue<string>(out var name)
                   && !string.IsNullOrWhiteSpace(name);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool VersionNameContains(string json, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var node = JsonNode.Parse(json) as JsonObject;
            return node?["name"] is JsonValue nameValue
                   && nameValue.TryGetValue<string>(out var name)
                   && name.Contains(value, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ContainsBrand(string json, string brand) =>
        json.Contains(brand, StringComparison.OrdinalIgnoreCase);

    private static string? ReadVersionJson(string jarPath)
    {
        using var archive = ZipFile.OpenRead(jarPath);
        var entry = archive.GetEntry(VersionJsonEntry);
        if (entry is null)
        {
            return null;
        }

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static bool TryReplaceJarVersionJson(string jarPath, string versionJson, ILogger log)
    {
        var tempPath = jarPath + "." + Guid.NewGuid().ToString("N") + ".mclauncher-tmp";
        try
        {
            RewriteJarWithVersionJson(jarPath, tempPath, versionJson);
            File.Move(tempPath, jarPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            TryDelete(tempPath);
            log.Warn($"更新游戏 jar 的版本名失败：{jarPath}", ex);
            return false;
        }
    }

    // 新建 zip 并全量重写：Update 模式会把部分 STORED 条目写成带数据描述符的形式，
    // Java 的 JarInputStream 会直接拒绝；因此所有条目按 DEFLATE 重新写入。
    // 替换 version.json 并去掉签名文件，避免 JarVerifier 发现摘要对不上。
    private static void RewriteJarWithVersionJson(string sourceJarPath, string targetJarPath, string versionJson)
    {
        using var source = ZipFile.OpenRead(sourceJarPath);
        using var target = ZipFile.Open(targetJarPath, ZipArchiveMode.Create);

        var versionEntry = target.CreateEntry(VersionJsonEntry, CompressionLevel.Optimal);
        using (var versionStream = versionEntry.Open())
        {
            versionStream.Write(new UTF8Encoding(false).GetBytes(versionJson));
        }

        foreach (var item in source.Entries)
        {
            var name = NormalizeEntryName(item.FullName);
            if (IsVersionJsonEntry(name) || IsSignatureEntry(name))
            {
                continue;
            }

            // 普通条目用 Fastest，避免每次启动都把上百 MB 的客户端 jar 重新压一遍。
            var copy = target.CreateEntry(item.FullName, CompressionLevel.Fastest);
            using var input = item.Open();
            using var output = copy.Open();
            input.CopyTo(output);
        }
    }

    // 加载器实例用临时副本：复制游戏 jar，替换 version.json 并去掉签名，避免 JarVerifier 校验失败。
    // 只写入启动器私有缓存，绝不改动实例目录里的原 jar；游戏退出后会清理。
    private static string? PrepareJarCopy(
        string sourceJarPath,
        string versionId,
        string brand,
        string patchedJson,
        string configDirectory,
        ILogger log)
    {
        var directory = Path.Combine(
            configDirectory,
            PatchFolderName,
            ClientJarsFolderName,
            ComputeHash(versionId),
            ComputeHash(versionId + "\n" + brand + "\n" + sourceJarPath));

        var copyPath = Path.Combine(directory, Path.GetFileName(sourceJarPath));
        var metaPath = Path.Combine(directory, "client.meta");
        var source = new FileInfo(sourceJarPath);
        if (!source.Exists)
        {
            return null;
        }

        if (IsCopyReusable(copyPath, metaPath, source, brand))
        {
            return copyPath;
        }

        PathUtil.EnsureDirectory(directory);
        var tempPath = copyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            RewriteJarWithVersionJson(sourceJarPath, tempPath, patchedJson);
            File.Move(tempPath, copyPath, overwrite: true);
            File.WriteAllText(metaPath, BuildMeta(source, brand), new UTF8Encoding(false));
            log.Info($"已生成临时客户端副本用于显示版本类型：{copyPath}");
            return copyPath;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            TryDelete(tempPath);
            log.Warn($"生成临时客户端副本失败：{sourceJarPath}", ex);
            return null;
        }
    }

    // Forge 的 MCPVersion 在类加载时读取包清单属性，只给副本改清单即可，原 universal jar 不动。
    private static string? PrepareManifestJarCopy(
        string sourceJarPath,
        string versionId,
        string brand,
        string configDirectory,
        ILogger log)
    {
        var directory = Path.Combine(
            configDirectory,
            PatchFolderName,
            ClientJarsFolderName,
            ComputeHash(versionId),
            ComputeHash(versionId + "\n" + brand + "\nmanifest\n" + sourceJarPath));

        var copyPath = Path.Combine(directory, Path.GetFileName(sourceJarPath));
        var metaPath = Path.Combine(directory, "client.meta");
        var source = new FileInfo(sourceJarPath);
        if (!source.Exists)
        {
            return null;
        }

        if (IsCopyReusable(copyPath, metaPath, source, brand))
        {
            return copyPath;
        }

        PathUtil.EnsureDirectory(directory);
        var tempPath = copyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            if (!TryRewriteJarManifest(sourceJarPath, tempPath, brand, log))
            {
                TryDelete(tempPath);
                return null;
            }

            File.Move(tempPath, copyPath, overwrite: true);
            File.WriteAllText(metaPath, BuildMeta(source, brand), new UTF8Encoding(false));
            log.Info($"已生成临时加载器副本用于显示版本类型：{copyPath}");
            return copyPath;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            TryDelete(tempPath);
            log.Warn($"生成临时加载器副本失败：{sourceJarPath}", ex);
            return null;
        }
    }

    // .NET 的 Update 模式会重写整个 zip，并把部分 STORED 条目写成带数据描述符的形式，
    // Java 的 JarInputStream 会直接拒绝；因此新建 zip 并把所有条目按 DEFLATE 重新写入。
    private static bool TryRewriteJarManifest(
        string sourceJarPath,
        string targetJarPath,
        string brand,
        ILogger log)
    {
        try
        {
            using var source = ZipFile.OpenRead(sourceJarPath);
            var entry = source.GetEntry(ManifestEntry);
            if (entry is null)
            {
                return false;
            }

            string manifest;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                manifest = reader.ReadToEnd();
            }

            var patched = BuildPatchedManifest(manifest, brand);
            if (patched is null)
            {
                return false;
            }

            using (var target = ZipFile.Open(targetJarPath, ZipArchiveMode.Create))
            {
                var manifestEntry = target.CreateEntry(ManifestEntry, CompressionLevel.Optimal);
                using (var stream = manifestEntry.Open())
                {
                    stream.Write(new UTF8Encoding(false).GetBytes(patched));
                }

                // universal jar 自带 FORGE.SF / FORGE.RSA，清单改动后签名失效，跳过签名文件。
                foreach (var item in source.Entries)
                {
                    var name = NormalizeEntryName(item.FullName);
                    if (string.Equals(name, ManifestEntry, StringComparison.OrdinalIgnoreCase)
                        || IsSignatureEntry(name))
                    {
                        continue;
                    }

                    var copy = target.CreateEntry(item.FullName, CompressionLevel.Optimal);
                    using var input = item.Open();
                    using var output = copy.Open();
                    input.CopyTo(output);
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            log.Warn($"更新加载器 jar 的清单失败：{sourceJarPath}", ex);
            return false;
        }
    }

    // 只改 MCP 包分段的 Specification-Version；主段和其他包保持原样，避免影响模块名与依赖解析。
    private static string? BuildPatchedManifest(string manifest, string brand)
    {
        if (string.IsNullOrWhiteSpace(brand))
        {
            return null;
        }

        var lines = manifest.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        var sectionIndex = lines.FindIndex(line =>
            string.Equals(line.Trim(), "Name: " + McpPackageSection, StringComparison.Ordinal));
        if (sectionIndex < 0)
        {
            return null;
        }

        var sectionEnd = lines.FindIndex(
            sectionIndex + 1,
            line => line.Length == 0 || line.StartsWith("Name: ", StringComparison.Ordinal));
        if (sectionEnd < 0)
        {
            sectionEnd = lines.Count;
        }

        for (var index = sectionIndex + 1; index < sectionEnd; index++)
        {
            const string prefix = "Specification-Version:";
            if (!lines[index].StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var value = lines[index][prefix.Length..].Trim();
            if (value.Length == 0 || value.Contains(brand, StringComparison.Ordinal))
            {
                return null;
            }

            lines[index] = prefix + " " + value + " " + brand;
            return string.Join("\r\n", lines);
        }

        return null;
    }

    private static string NormalizeEntryName(string entryName) => entryName.Replace('\\', '/');

    private static bool IsCopyReusable(string copyPath, string metaPath, FileInfo source, string brand)
    {
        if (!File.Exists(copyPath) || !File.Exists(metaPath))
        {
            return false;
        }

        try
        {
            return string.Equals(File.ReadAllText(metaPath), BuildMeta(source, brand), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string BuildMeta(FileInfo source, string brand) =>
        string.Join('|', CopyMetaVersion, source.LastWriteTimeUtc.Ticks, source.Length, ComputeHash(brand));

    // Mojang 客户端 jar 带签名；替换 version.json 后摘要对不上会抛 SecurityException，
    // 去掉 META-INF 下的签名文件即可让 JarVerifier 跳过校验（MANIFEST 里的摘要不会单独触发校验）。
    private static bool IsSignatureEntry(string entryName)
    {
        if (!entryName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(entryName);
        return string.Equals(extension, ".SF", StringComparison.OrdinalIgnoreCase)
               || string.Equals(extension, ".RSA", StringComparison.OrdinalIgnoreCase)
               || string.Equals(extension, ".DSA", StringComparison.OrdinalIgnoreCase)
               || string.Equals(extension, ".EC", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVersionJsonEntry(string entryName) =>
        string.Equals(entryName, "version.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoaderMainClass(string? mainClass)
    {
        if (string.IsNullOrWhiteSpace(mainClass))
        {
            return false;
        }

        return !string.Equals(mainClass.Trim(), VanillaMainClass, StringComparison.OrdinalIgnoreCase);
    }

    // 新版 TitleScreen 不再引用 versionType；旧版客户端直接没有该路径或仍引用它。
    private static bool TitleScreenShowsVersionType(string clientJarPath)
    {
        using var archive = ZipFile.OpenRead(clientJarPath);
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(
                e.FullName.Replace('\\', '/'),
                TitleScreenEntry,
                StringComparison.OrdinalIgnoreCase));

        if (entry is null)
        {
            return true;
        }

        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);

        return memory.GetBuffer().AsSpan(0, (int)memory.Length).IndexOf(VersionTypeMarker) >= 0;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string ComputeHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }
}
