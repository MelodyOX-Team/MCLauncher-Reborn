using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// Mojang 自 26.1 起移除了主菜单的 --versionType 显示。
// 新版客户端仍从 classpath 根读取 version.json，所以把改过 name 的版本文件放进 classpath 最前面，
// 就能让主菜单显示「Minecraft 26.3 忘却的旋律」，且不用修改官方 jar。
// Fabric/Forge 等加载器会优先从游戏 jar 读取 version.json，目录补丁会被覆盖，
// 因此加载器实例只有在实例设置里勾选「强制显示版本类型」时，才生成一份私有的临时客户端副本参与启动。
public static class VersionTypePatchService
{
    private const string PatchFolderName = "version-type-patch";

    private const string ClientJarsFolderName = "client-jars";

    private const string TitleScreenEntry = "net/minecraft/client/gui/screens/TitleScreen.class";

    private const string VanillaMainClass = "net.minecraft.client.main.Main";

    private const string CopyMetaVersion = "v2";

    private static readonly byte[] VersionTypeMarker = "versionType"u8.ToArray();

    public readonly record struct VersionTypePatchResult(
        string? ClasspathDirectory,
        string? ReplacementClientJar);

    public static VersionTypePatchResult TryPrepare(
        string clientJarPath,
        string versionId,
        string? brand,
        string? configDirectory,
        string? mainClass,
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

        // release 在旧版是「不显示」的约定，新版同样不追加。
        if (string.Equals(effectiveBrand, "release", StringComparison.OrdinalIgnoreCase))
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

            using var archive = ZipFile.OpenRead(clientJarPath);
            var entry = archive.GetEntry("version.json");
            if (entry is null)
            {
                return default;
            }

            string original;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                original = reader.ReadToEnd();
            }

            var patched = BuildPatchedJson(original, effectiveBrand);
            if (patched is null)
            {
                return default;
            }

            if (IsLoaderMainClass(mainClass))
            {
                if (!forceForLoader)
                {
                    // 加载器会优先读游戏 jar，目录补丁无效；默认不改动任何 jar。
                    return default;
                }

                var replacement = PrepareClientJarCopy(
                    clientJarPath,
                    versionId,
                    effectiveBrand,
                    patched,
                    configDirectory,
                    log);

                return replacement is null ? default : new VersionTypePatchResult(null, replacement);
            }

            var directory = PrepareClasspathPatch(versionId, effectiveBrand, patched, configDirectory, log);
            return directory is null ? default : new VersionTypePatchResult(directory, null);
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

    // 游戏退出后清掉临时客户端副本；删除失败不影响下次启动，下次会复用或重建。
    public static void CleanupTransientCopies(string? configDirectory, ILogger? log = null)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
        {
            return;
        }

        var directory = Path.Combine(configDirectory, PatchFolderName, ClientJarsFolderName);
        if (!Directory.Exists(directory))
        {
            return;
        }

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

    // 加载器实例用临时副本：复制客户端 jar，替换 version.json 并去掉签名，避免 JarVerifier 校验失败。
    // 只写入启动器私有缓存，绝不改动实例目录里的原 jar。
    private static string? PrepareClientJarCopy(
        string clientJarPath,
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
            ComputeHash(versionId + "\n" + brand + "\n" + clientJarPath));

        var copyPath = Path.Combine(directory, "client.jar");
        var metaPath = Path.Combine(directory, "client.meta");
        var source = new FileInfo(clientJarPath);
        if (!source.Exists)
        {
            return null;
        }

        if (IsCopyReusable(copyPath, metaPath, source, brand))
        {
            return copyPath;
        }

        PathUtil.EnsureDirectory(directory);
        var tempPath = copyPath + ".tmp";

        try
        {
            using (var reader = ZipFile.OpenRead(clientJarPath))
            using (var writer = File.Create(tempPath))
            using (var target = new ZipArchive(writer, ZipArchiveMode.Create))
            {
                foreach (var entry in reader.Entries)
                {
                    var name = entry.FullName.Replace('\\', '/');
                    if (IsVersionJsonEntry(name) || IsSignatureEntry(name))
                    {
                        continue;
                    }

                    var copied = target.CreateEntry(name, CompressionLevel.Fastest);
                    if (name.EndsWith('/'))
                    {
                        continue;
                    }

                    using var input = entry.Open();
                    using var output = copied.Open();
                    input.CopyTo(output);
                }

                var versionEntry = target.CreateEntry("version.json", CompressionLevel.Optimal);
                using var versionStream = versionEntry.Open();
                var bytes = new UTF8Encoding(false).GetBytes(patchedJson);
                versionStream.Write(bytes);
            }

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
            log.Warn($"生成临时客户端副本失败：{clientJarPath}", ex);
            return null;
        }
    }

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
