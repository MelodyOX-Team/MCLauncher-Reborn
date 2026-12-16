using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// 禁用靠把文件名后缀改成 .disabled，游戏只认扩展名
public sealed class ResourceRepository
{
    public const string DisabledSuffix = ".disabled";

    private readonly ILogger _log;

    public ResourceRepository(ILogger log)
    {
        _log = log;
    }

    public static string DirectoryName(ResourceKind kind) => kind switch
    {
        ResourceKind.Mod => "mods",
        ResourceKind.ResourcePack => "resourcepacks",
        ResourceKind.ShaderPack => "shaderpacks",
        ResourceKind.World => "saves",
        ResourceKind.Schematic => "schematics",
        ResourceKind.Modpack => "modpacks",
        _ => "datapacks",
    };

    public static string DisplayName(ResourceKind kind) => kind switch
    {
        ResourceKind.Mod => "Mod",
        ResourceKind.ResourcePack => "资源包",
        ResourceKind.ShaderPack => "光影包",
        ResourceKind.World => "世界存档",
        ResourceKind.Schematic => "原理图",
        ResourceKind.Modpack => "整合包",
        _ => "数据包",
    };

    public static string GetDirectory(string instanceDirectory, ResourceKind kind) =>
        Path.Combine(instanceDirectory, DirectoryName(kind));

    public static bool IsDirectoryKind(ResourceKind kind) =>
        kind is ResourceKind.World or ResourceKind.ResourcePack or ResourceKind.ShaderPack or ResourceKind.Datapack;

    public IReadOnlyList<LocalResource> Scan(string instanceDirectory, ResourceKind kind)
    {
        var directory = GetDirectory(instanceDirectory, kind);
        if (!Directory.Exists(directory))
        {
            return Array.Empty<LocalResource>();
        }

        var result = new List<LocalResource>();

        // 单项读失败就跳过，整类失败让异常往上抛
        void Add(string itemPath, bool isDirectory)
        {
            var resource = Build(kind, itemPath, isDirectory);
            if (resource is not null)
            {
                result.Add(resource);
            }
        }

        if (IsDirectoryKind(kind))
        {
            foreach (var dir in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.') || name.Equals("debug", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Add(dir, isDirectory: true);
            }
        }

        var patterns = kind switch
        {
            ResourceKind.Mod => new[] { "*.jar" },
            // 原理图有 Litematica / WorldEdit / Sponge / 原版结构几种格式
            ResourceKind.Schematic => new[] { "*.litematic", "*.schematic", "*.schem", "*.nbt" },
            _ => new[] { "*.zip" },
        };

        foreach (var pattern in patterns)
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern))
            {
                Add(file, isDirectory: false);
            }
        }

        if (kind == ResourceKind.ResourcePack || kind == ResourceKind.Datapack)
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.mcpack"))
            {
                Add(file, isDirectory: false);
            }
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*" + DisabledSuffix))
        {
            if (!file.EndsWith(".jar" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".zip" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".mcpack" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".litematic" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".schematic" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".schem" + DisabledSuffix, StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".nbt" + DisabledSuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Add(file, isDirectory: false);
        }

        foreach (var dir in Directory.EnumerateDirectories(directory, "*" + DisabledSuffix))
        {
            Add(dir, isDirectory: true);
        }

        result.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public IReadOnlyList<LocalResource> ScanAll(string instanceDirectory)
    {
        var result = new List<LocalResource>();
        foreach (var kind in Enum.GetValues<ResourceKind>())
        {
            result.AddRange(Scan(instanceDirectory, kind));
        }

        return result;
    }

    public bool SetEnabled(LocalResource resource, bool enabled)
    {
        if (resource.Kind == ResourceKind.World)
        {
            return false;
        }

        var path = resource.FilePath;

        // 路径没带后缀时直接截断会削掉正常文件名
        if (enabled && !path.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var target = enabled
            ? path[..^DisabledSuffix.Length]
            : path + DisabledSuffix;

        if (File.Exists(target) || Directory.Exists(target))
        {
            return false;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Move(path, target);
            }
            else
            {
                File.Move(path, target);
            }

            resource.FilePath = target;
            resource.FileName = Path.GetFileName(target);
            resource.Enabled = enabled;
            _log.Info($"{(enabled ? "启用" : "禁用")} {DisplayName(resource.Kind)}：{resource.FileName}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"切换启用状态失败：{path}", ex);
            return false;
        }
    }

    public bool Delete(LocalResource resource)
    {
        try
        {
            if (Directory.Exists(resource.FilePath))
            {
                Directory.Delete(resource.FilePath, recursive: true);
            }
            else if (File.Exists(resource.FilePath))
            {
                File.Delete(resource.FilePath);
            }
            else
            {
                return false;
            }

            _log.Info($"已删除 {DisplayName(resource.Kind)}：{resource.FileName}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"删除资源失败：{resource.FilePath}", ex);
            return false;
        }
    }

    public string? BackupWorld(LocalResource world, string backupsDirectory)
    {
        if (world.Kind != ResourceKind.World || !Directory.Exists(world.FilePath))
        {
            return null;
        }

        try
        {
            PathUtil.EnsureDirectory(backupsDirectory);

            var baseName = SanitizeFileName(world.Title);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var target = Path.Combine(backupsDirectory, $"{baseName}_{stamp}.zip");

            var suffix = 2;
            while (File.Exists(target))
            {
                target = Path.Combine(backupsDirectory, $"{baseName}_{stamp}_{suffix++}.zip");
            }

            ZipFile.CreateFromDirectory(world.FilePath, target, CompressionLevel.Optimal, includeBaseDirectory: false);
            _log.Info($"已备份存档 {world.Title} → {target}");
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"备份存档失败：{world.FilePath}", ex);
            return null;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);

        foreach (var ch in name)
        {
            builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        var cleaned = builder.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "world" : cleaned;
    }

    public bool Import(string instanceDirectory, ResourceKind kind, string sourcePath, string? newFileName = null)
    {
        try
        {
            var directory = GetDirectory(instanceDirectory, kind);
            PathUtil.EnsureDirectory(directory);
            var name = newFileName ?? Path.GetFileName(sourcePath);

            if (Directory.Exists(sourcePath))
            {
                var target = Path.Combine(directory, name);
                CopyDirectory(sourcePath, target);
                _log.Info($"已导入 {DisplayName(kind)} 目录：{name}");
                return true;
            }

            if (!File.Exists(sourcePath))
            {
                return false;
            }

            var fileTarget = Path.Combine(directory, name);

            // 同名文件可能以 .disabled 形式存在（已禁用），直接覆盖会留下两份同名资源。
            var disabledTarget = fileTarget + DisabledSuffix;
            if (File.Exists(disabledTarget))
            {
                try
                {
                    File.Delete(disabledTarget);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"导入覆盖时删除禁用副本失败：{disabledTarget}", ex);
                }
            }

            File.Copy(sourcePath, fileTarget, overwrite: true);
            _log.Info($"已导入 {DisplayName(kind)}：{name}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"导入资源失败：{sourcePath}", ex);
            return false;
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        PathUtil.EnsureDirectory(target);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            PathUtil.EnsureParentDirectory(destination);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private LocalResource? Build(ResourceKind kind, string path, bool isDirectory)
    {
        string name;
        DateTime modifiedAt;
        long sizeBytes;

        try
        {
            var info = new DirectoryInfo(path);
            name = isDirectory ? info.Name : Path.GetFileName(path);
            modifiedAt = isDirectory ? info.LastWriteTimeUtc : new FileInfo(path).LastWriteTimeUtc;

            // 文件可能刚被删或独占，跳过这一项别中断扫描
            sizeBytes = isDirectory ? EstimateSize(path) : new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"读取资源信息失败，已跳过：{path}", ex);
            return null;
        }

        var resource = new LocalResource
        {
            Kind = kind,
            FilePath = path,
            FileName = name,
            Enabled = !name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase),
            ModifiedAt = modifiedAt,
            SizeBytes = sizeBytes,
        };

        var effective = name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)
            ? name[..^DisabledSuffix.Length]
            : name;

        resource.DisplayName = Path.GetFileNameWithoutExtension(effective);

        try
        {
            switch (kind)
            {
                case ResourceKind.Mod:
                    ReadModMetadata(resource, path);
                    break;
                case ResourceKind.ResourcePack:
                case ResourceKind.Datapack:
                case ResourceKind.ShaderPack:
                    ReadPackMetadata(resource, path);
                    break;
                case ResourceKind.World:
                    ReadWorldMetadata(resource, path);
                    break;
                case ResourceKind.Schematic:
                    ReadSchematicMetadata(resource, path);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _log.Trace($"读取 {kind} 元数据失败（用文件名兜底）：{name}");
        }

        return resource;
    }

    // 每次列表刷新都递归统计存档体积会明显卡顿；目录修改时间没变就复用上次结果。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Stamp, long Size)>
        SizeCache = new(StringComparer.OrdinalIgnoreCase);

    private static long EstimateSize(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            var stamp = info.LastWriteTimeUtc;
            if (SizeCache.TryGetValue(directory, out var cached) && cached.Stamp == stamp)
            {
                return cached.Size;
            }

            var size = info
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);

            SizeCache[directory] = (stamp, size);
            return size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void ReadModMetadata(LocalResource resource, string path)
    {
        if (!File.Exists(path) || !ArchiveUtil.LooksLikeZip(path))
        {
            return;
        }

        // 元数据和图标共用一个 ZipArchive，别反复打开压缩包
        using var archive = ZipFile.OpenRead(path);

        var json = ReadTextEntry(archive, "fabric.mod.json");
        if (json is not null)
        {
            var mod = JsonUtil.Deserialize<FabricModMetadata>(json);
            if (mod is not null)
            {
                resource.DisplayName = mod.Name ?? mod.Id ?? resource.DisplayName;
                resource.ModId = mod.Id;
                resource.Version = mod.Version;
                resource.Description = mod.Description;
                resource.Loader = "Fabric";
                resource.Environment = ParseEnvironment(mod.Environment);
                resource.IconBytes = ReadArchiveIcon(
                    archive,
                    ReadIconPath(mod.Icon),
                    mod.Id is null ? null : $"assets/{mod.Id}/icon.png",
                    "icon.png",
                    "logo.png");
                return;
            }
        }

        var quiltJson = ReadTextEntry(archive, "quilt.mod.json");
        if (quiltJson is not null)
        {
            var quilt = JsonUtil.Deserialize<QuiltModMetadata>(quiltJson);
            if (quilt?.Loader is { } quiltLoader)
            {
                resource.DisplayName = quiltLoader.Metadata?.Name ?? quiltLoader.Id ?? resource.DisplayName;
                resource.ModId = quiltLoader.Id;
                resource.Version = quiltLoader.Version;
                resource.Description = quiltLoader.Metadata?.Description;
                resource.Loader = "Quilt";
                resource.Environment = ParseEnvironment(quilt.Minecraft?.Environment);
                resource.IconBytes = ReadArchiveIcon(
                    archive,
                    ReadIconPath(quiltLoader.Metadata?.Icon ?? default),
                    quiltLoader.Id is null ? null : $"assets/{quiltLoader.Id}/icon.png",
                    "icon.png",
                    "logo.png");
                return;
            }
        }

        var toml = ReadTextEntry(archive, "META-INF/mods.toml");
        var loader = "Forge";

        if (toml is null)
        {
            toml = ReadTextEntry(archive, "META-INF/neoforge.mods.toml");
            loader = "NeoForge";
        }

        if (toml is null)
        {
            resource.IconBytes = ReadArchiveIcon(archive, "icon.png", "logo.png");
            return;
        }

        string? logoFile = null;

        foreach (var line in toml.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("displayName", StringComparison.OrdinalIgnoreCase))
            {
                resource.DisplayName = ExtractTomlValue(trimmed) ?? resource.DisplayName;
            }
            else if (trimmed.StartsWith("version", StringComparison.OrdinalIgnoreCase) && resource.Version is null)
            {
                resource.Version = ExtractTomlValue(trimmed);
            }
            else if (trimmed.StartsWith("description", StringComparison.OrdinalIgnoreCase))
            {
                resource.Description = ExtractTomlValue(trimmed);
            }
            else if (trimmed.StartsWith("logoFile", StringComparison.OrdinalIgnoreCase))
            {
                logoFile = ExtractTomlValue(trimmed);
            }
            else if (resource.ModId is null && trimmed.StartsWith("modId", StringComparison.OrdinalIgnoreCase))
            {
                // [[mods]] 里第一个 modId 是 jar 自己的 ID，后面 [[dependencies]] 的 modId 是别人的
                resource.ModId = ExtractTomlValue(trimmed);
            }
        }

        resource.Loader = loader;
        resource.IconBytes = ReadArchiveIcon(archive, logoFile, "icon.png", "logo.png");
    }

    // Fabric / Quilt 都认 client / server / *，服务端还多一种 dedicated_server
    private static ResourceEnvironment ParseEnvironment(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "client" => ResourceEnvironment.Client,
            "server" or "dedicated_server" => ResourceEnvironment.Server,
            _ => ResourceEnvironment.Both,
        };

    private const int MaxIconBytes = 2 * 1024 * 1024;

    private const int MaxTextBytes = 4 * 1024 * 1024;

    // entry.Length 来自压缩包中央目录、可以伪造，真正读取时按实际解压字节数限流。
    private static bool TryCopyWithLimit(Stream source, Stream destination, int limit)
    {
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                return true;
            }

            total += read;
            if (total > limit)
            {
                return false;
            }

            destination.Write(buffer, 0, read);
        }
    }

    private static byte[]? ReadArchiveIcon(ZipArchive archive, params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var entry = FindEntry(archive, candidate);
            if (entry is null)
            {
                continue;
            }

            // 超过 2MB 的图标不读进内存
            if (entry.Length > MaxIconBytes)
            {
                continue;
            }

            try
            {
                using var stream = entry.Open();
                using var memory = new MemoryStream((int)Math.Clamp(entry.Length, 0L, MaxIconBytes));
                if (!TryCopyWithLimit(stream, memory, MaxIconBytes))
                {
                    continue;
                }

                var bytes = memory.ToArray();
                if (IsUsableIcon(bytes))
                {
                    return bytes;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    private static string? ReadTextEntry(ZipArchive archive, string entryName)
    {
        var entry = FindEntry(archive, entryName);
        if (entry is null)
        {
            return null;
        }

        // 元数据文本正常只有几 KB，超过上限按读不到处理
        if (entry.Length > MaxTextBytes)
        {
            return null;
        }

        using var stream = entry.Open();
        using var memory = new MemoryStream((int)Math.Clamp(entry.Length, 0L, MaxTextBytes));
        if (!TryCopyWithLimit(stream, memory, MaxTextBytes))
        {
            return null;
        }

        memory.Position = 0;
        using var reader = new StreamReader(memory, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string entryName)
    {
        var normalized = entryName.Trim().TrimStart('/').Replace('\\', '/');
        return archive.Entries.FirstOrDefault(entry =>
            string.Equals(entry.FullName.Replace('\\', '/').TrimStart('/'), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[]? ReadFileIcon(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            if (new FileInfo(path).Length > MaxIconBytes)
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            return IsUsableIcon(bytes) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsUsableIcon(byte[]? bytes) => bytes is { Length: > 0 and <= MaxIconBytes };

    private static string? ReadIconPath(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    private static string? ExtractTomlValue(string line)
    {
        var separator = line.IndexOf('=');
        if (separator < 0)
        {
            return null;
        }

        var value = line[(separator + 1)..].Trim().Trim('"', '\'', ',');
        return value.Length == 0 ? null : value;
    }

    private static void ReadPackMetadata(LocalResource resource, string path)
    {
        if (Directory.Exists(path))
        {
            var file = Path.Combine(path, "pack.mcmeta");
            if (File.Exists(file))
            {
                ApplyPackMeta(resource, File.ReadAllText(file));
            }

            // 资源包 / 光影包的封面都叫 pack.png
            resource.IconBytes = ReadFileIcon(Path.Combine(path, "pack.png"));
            return;
        }

        if (!ArchiveUtil.LooksLikeZip(path))
        {
            return;
        }

        using var archive = ZipFile.OpenRead(path);

        var json = ReadTextEntry(archive, "pack.mcmeta")
                   ?? ReadTextEntry(archive, "pack/pack.mcmeta");
        if (json is not null)
        {
            ApplyPackMeta(resource, json);
        }

        resource.IconBytes = ReadArchiveIcon(archive, "pack.png");
    }

    private static void ApplyPackMeta(LocalResource resource, string json)
    {
        var pack = JsonUtil.Deserialize<PackMcMeta>(json);
        resource.Description = ReadPackDescription(pack);
        resource.Version = pack?.Pack?.PackFormat.ToString();
    }

    // description 可能是字符串，也可能是 { "translate": ... }
    private static string? ReadPackDescription(PackMcMeta? pack)
    {
        var description = pack?.Pack?.Description;
        if (description is not { } element)
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Object when element.TryGetProperty("translate", out var translate) => translate.GetString(),
            _ => null,
        };
    }

    private static void ReadWorldMetadata(LocalResource resource, string path)
    {
        var levelDat = Path.Combine(path, "level.dat");
        if (NbtReader.TryReadLevelDat(levelDat, out var levelName, out var versionName))
        {
            if (!string.IsNullOrWhiteSpace(levelName))
            {
                resource.DisplayName = levelName!;
            }

            resource.GameVersion = versionName;
        }

        resource.IconBytes = ReadFileIcon(Path.Combine(path, "icon.png"));
    }

    private static void ReadSchematicMetadata(LocalResource resource, string path)
    {
        if (!File.Exists(path) || !path.EndsWith(".litematic", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // .litematic 也是 gzip NBT，但没有 level.dat 那套键，读不到就用文件名
        if (NbtReader.TryReadLevelDat(path, out var name, out var version))
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                resource.DisplayName = name!;
            }

            resource.GameVersion = version;
        }
    }

    private sealed class FabricModMetadata
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("icon")]
        public JsonElement Icon { get; set; }

        [JsonPropertyName("environment")]
        public string? Environment { get; set; }
    }

    private sealed class QuiltModMetadata
    {
        [JsonPropertyName("quilt_loader")]
        public QuiltLoader? Loader { get; set; }

        [JsonPropertyName("minecraft")]
        public QuiltMinecraft? Minecraft { get; set; }
    }

    private sealed class QuiltMinecraft
    {
        [JsonPropertyName("environment")]
        public string? Environment { get; set; }
    }

    private sealed class QuiltLoader
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("metadata")]
        public QuiltMetadata? Metadata { get; set; }
    }

    private sealed class QuiltMetadata
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("icon")]
        public JsonElement Icon { get; set; }
    }

    private sealed class PackMcMeta
    {
        [JsonPropertyName("pack")]
        public PackSection? Pack { get; set; }
    }

    private sealed class PackSection
    {
        [JsonPropertyName("pack_format")]
        public int PackFormat { get; set; }

        [JsonPropertyName("description")]
        public JsonElement Description { get; set; }
    }
}
