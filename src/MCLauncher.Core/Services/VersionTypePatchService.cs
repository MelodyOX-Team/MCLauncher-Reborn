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
public static class VersionTypePatchService
{
    private const string PatchFolderName = "version-type-patch";

    private const string TitleScreenEntry = "net/minecraft/client/gui/screens/TitleScreen.class";

    private static readonly byte[] VersionTypeMarker = "versionType"u8.ToArray();

    public static string? TryPrepare(
        string clientJarPath,
        string versionId,
        string? brand,
        string? configDirectory,
        ILogger log)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
        {
            return null;
        }

        var effectiveBrand = string.IsNullOrWhiteSpace(brand)
            ? LaunchArgumentBuilder.BrandVersionType
            : brand.Trim();

        // release 在旧版是「不显示」的约定，新版同样不追加。
        if (string.Equals(effectiveBrand, "release", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            if (TitleScreenShowsVersionType(clientJarPath))
            {
                // 旧版主菜单本身会显示 --versionType，再改 version.json 会重复。
                return null;
            }

            using var archive = ZipFile.OpenRead(clientJarPath);
            var entry = archive.GetEntry("version.json");
            if (entry is null)
            {
                return null;
            }

            string original;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                original = reader.ReadToEnd();
            }

            var patched = BuildPatchedJson(original, effectiveBrand);
            if (patched is null)
            {
                return null;
            }

            var directory = Path.Combine(configDirectory, PatchFolderName, ComputeHash(versionId + "\n" + effectiveBrand));
            PathUtil.EnsureDirectory(directory);
            var path = Path.Combine(directory, "version.json");

            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), patched, StringComparison.Ordinal))
            {
                File.WriteAllText(path, patched, new UTF8Encoding(false));
            }

            log.Info($"已生成主菜单版本名补丁：{path}");
            return directory;
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidDataException
                                       or JsonException
                                       or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            log.Warn("生成主菜单版本名补丁失败，本次启动仍使用 --versionType", ex);
            return null;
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

    private static string ComputeHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }
}
