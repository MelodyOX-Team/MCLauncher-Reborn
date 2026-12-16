using System.Text.Json;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class LibraryCleanupResult
{
    public int ScannedFiles { get; init; }

    public int DeletedFiles { get; init; }

    public long DeletedBytes { get; init; }

    public IReadOnlyList<string> FailedFiles { get; init; } = Array.Empty<string>();

    public int KeptFiles => Math.Max(0, ScannedFiles - DeletedFiles - FailedFiles.Count);
}

public sealed class InstanceService
{
    private readonly VersionRepository _repository;
    private readonly ConfigService _config;
    private readonly VersionManifestService _manifests;
    private readonly ILogger _log;

    public InstanceService(
        VersionRepository repository,
        ConfigService config,
        VersionManifestService manifests,
        ILogger log)
    {
        _repository = repository;
        _config = config;
        _manifests = manifests;
        _log = log;
    }

    private Dictionary<string, InstanceConfig> Overrides => _config.Settings.InstanceOverrides;

    // 覆盖项键带规范化后的游戏目录，避免不同游戏目录的同名实例串用配置
    private static string NormalizeGameDirectory(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return string.Empty;
        }

        var trimmed = gameDirectory!.Trim();
        try
        {
            return Path.GetFullPath(trimmed)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static string BuildOverrideKey(string gameDirectory, string versionId) =>
        NormalizeGameDirectory(gameDirectory) + "|" + versionId;

    private string? FindScopedKey(string gameDirectory, string versionId)
    {
        var prefix = NormalizeGameDirectory(gameDirectory) + "|";
        return Overrides.Keys.FirstOrDefault(key =>
            key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && string.Equals(key[prefix.Length..], versionId, StringComparison.OrdinalIgnoreCase));
    }

    // 旧版本只按 versionId 存覆盖项，读取时作为回退，写入后再迁移到带目录的新键
    private string? FindLegacyKey(string versionId) =>
        Overrides.Keys.FirstOrDefault(key =>
            string.Equals(key, versionId, StringComparison.OrdinalIgnoreCase));

    private string? FindKey(string gameDirectory, string versionId) =>
        FindScopedKey(gameDirectory, versionId) ?? FindLegacyKey(versionId);

    public InstanceConfig Load(string gameDirectory, string versionId)
    {
        var key = FindKey(gameDirectory, versionId);
        return key is null ? new InstanceConfig() : Overrides[key];
    }

    public void Save(string gameDirectory, string versionId, InstanceConfig config)
    {
        var scopedKey = FindScopedKey(gameDirectory, versionId);
        var legacyKey = FindLegacyKey(versionId);

        if (config.IsEmpty)
        {
            var removed = false;
            if (scopedKey is not null && Overrides.Remove(scopedKey))
            {
                removed = true;
            }

            if (legacyKey is not null && Overrides.Remove(legacyKey))
            {
                removed = true;
            }

            if (removed)
            {
                _config.Save();
            }

            return;
        }

        // 把旧的共享键迁移到当前游戏目录的新键
        if (legacyKey is not null)
        {
            Overrides.Remove(legacyKey);
        }

        Overrides[scopedKey ?? BuildOverrideKey(gameDirectory, versionId)] = config;
        _config.Save();
    }

    public bool IsIsolated(string gameDirectory, string versionId, bool globalDefault) =>
        Load(gameDirectory, versionId).Isolated ?? globalDefault;

    public void SetIsolation(string gameDirectory, string versionId, bool? isolated)
    {
        var config = Load(gameDirectory, versionId);
        config.Isolated = isolated;
        Save(gameDirectory, versionId, config);
        _log.Info($"实例 {versionId} 的版本隔离设为：{(isolated is null ? "跟随全局" : isolated.Value ? "开" : "关")}");
    }

    public string GetGameDirectory(string gameDirectory, string versionId, bool globalDefault)
    {
        var directory = IsIsolated(gameDirectory, versionId, globalDefault)
            ? VersionRepository.VersionDirectory(gameDirectory, versionId)
            : gameDirectory;

        PathUtil.EnsureDirectory(directory);
        return directory;
    }

    public bool Delete(string gameDirectory, string versionId)
    {
        // 先删目录，成功后再清覆盖项：删除失败时保留配置，避免实例还在但设置已被抹掉
        if (!_repository.Delete(gameDirectory, versionId))
        {
            return false;
        }

        RemoveOverride(gameDirectory, versionId);
        return true;
    }

    public async Task<bool> DeleteAsync(
        string gameDirectory,
        string versionId,
        IProgress<InstallProgress>? progress = null)
    {
        var deleted = await _repository.DeleteAsync(gameDirectory, versionId, progress).ConfigureAwait(false);
        if (!deleted)
        {
            return false;
        }

        RemoveOverride(gameDirectory, versionId);
        return true;
    }

    private void RemoveOverride(string gameDirectory, string versionId)
    {
        var removed = false;
        var scopedKey = FindScopedKey(gameDirectory, versionId);
        if (scopedKey is not null && Overrides.Remove(scopedKey))
        {
            removed = true;
        }

        // 同时清理旧版共享键，避免删除后仍回退读到旧配置
        var legacyKey = FindLegacyKey(versionId);
        if (legacyKey is not null && Overrides.Remove(legacyKey))
        {
            removed = true;
        }

        if (removed)
        {
            _config.Save();
        }
    }

    // 从别处导入的实例没有 inheritsFrom，只能看 jar 里的 version.json
    public string? ReadJarGameVersion(string gameDirectory, string jarId)
    {
        var jarPath = VersionRepository.VersionJarPath(gameDirectory, jarId);
        if (!File.Exists(jarPath))
        {
            return null;
        }

        try
        {
            var text = ArchiveUtil.ReadTextEntry(jarPath, "version.json");
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            using var document = JsonDocument.Parse(text);
            var id = document.RootElement.TryGetProperty("id", out var value) ? value.GetString() : null;
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
        }
        catch (Exception ex)
        {
            _log.Warn($"读取客户端 jar 的游戏版本失败：{jarPath}", ex);
            return null;
        }
    }

    // 只当基底、自己不带的原版不算独立实例
    public IReadOnlyList<string> ListVisibleInstanceIds(string gameDirectory)
    {
        var ids = _repository.ListInstalledIds(gameDirectory);
        if (ids.Count == 0)
        {
            return ids;
        }

        var inherited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var version = _repository.TryLoad(gameDirectory, id);
            if (!string.IsNullOrWhiteSpace(version?.InheritsFrom))
            {
                inherited.Add(version!.InheritsFrom!);
            }
        }

        var result = new List<string>(ids.Count);
        foreach (var id in ids)
        {
            if (inherited.Contains(id))
            {
                continue;
            }

            result.Add(id);
        }

        return result;
    }

    public string CreateUniqueInstanceId(string gameDirectory, string? desiredName, string fallbackName)
    {
        var name = SanitizeInstanceName(desiredName, fallbackName);

        var candidate = name;
        var suffix = 2;
        while (Directory.Exists(VersionRepository.VersionDirectory(gameDirectory, candidate)))
        {
            candidate = $"{name} ({suffix++})";
        }

        return candidate;
    }

    public string RenameInstance(string gameDirectory, string instanceId, string desiredName)
    {
        if (string.IsNullOrWhiteSpace(desiredName))
        {
            return instanceId;
        }

        var name = SanitizeInstanceName(desiredName, instanceId);
        if (string.Equals(name, instanceId, StringComparison.OrdinalIgnoreCase))
        {
            return instanceId;
        }

        var newId = name;
        var suffix = 2;
        while (Directory.Exists(VersionRepository.VersionDirectory(gameDirectory, newId)))
        {
            newId = $"{name} ({suffix++})";
        }

        _repository.Rename(gameDirectory, instanceId, newId);

        var version = _repository.TryLoad(gameDirectory, newId)
                      ?? throw new InvalidOperationException($"重命名后的版本 {newId} 不存在");

        if (string.Equals(version.Jar, instanceId, StringComparison.OrdinalIgnoreCase))
        {
            version.Jar = newId;
            _repository.Save(gameDirectory, version);
        }

        var oldKey = FindKey(gameDirectory, instanceId);
        if (oldKey is not null)
        {
            var overrides = Overrides[oldKey];
            Overrides.Remove(oldKey);

            // 旧版共享键也要清掉，避免改名后仍能回退读到旧配置
            var legacyKey = FindLegacyKey(instanceId);
            if (legacyKey is not null)
            {
                Overrides.Remove(legacyKey);
            }

            var targetKey = FindScopedKey(gameDirectory, newId)
                            ?? BuildOverrideKey(gameDirectory, newId);
            Overrides[targetKey] = overrides;
            _config.Save();
        }

        _log.Info($"实例已重命名：{instanceId} → {newId}");
        return newId;
    }

    private static string SanitizeInstanceName(string? desiredName, string fallbackName)
    {
        var name = string.IsNullOrWhiteSpace(desiredName) ? fallbackName : desiredName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);

        foreach (var ch in name)
        {
            builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        name = builder.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            name = fallbackName;
        }

        return name;
    }

    public async Task<bool> RemoveLoaderAsync(
        string gameDirectory,
        string versionId,
        string? baseVersionId,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseVersionId))
        {
            return false;
        }

        var version = _repository.TryLoad(gameDirectory, versionId);
        if (version is null)
        {
            return false;
        }

        // 实例名与原版版本相同（例如把 Forge 装进名为 26.3 的实例）时，
        // 本地 26.3.json 已经是加载器版本，不能再当作原版基底，直接从版本清单还原。
        var baseVersion = string.Equals(baseVersionId, versionId, StringComparison.OrdinalIgnoreCase)
            ? null
            : _repository.TryLoad(gameDirectory, baseVersionId);
        if (baseVersion is not null)
        {
            _repository.Save(gameDirectory, new GameVersionJson
            {
                Id = versionId,
                InheritsFrom = baseVersionId,
                Jar = baseVersionId,
                Type = version.Type ?? "release",
                // 卸载后仍需知道真实原版版本，否则引擎管理会把实例名当成 MC 版本
                ClientVersion = baseVersionId,
            });
        }
        else
        {
            progress?.Report(new InstallProgress
            {
                Stage = $"正在获取原版 {baseVersionId} 的版本信息",
                Completed = 0,
                Total = 1,
            });

            var entry = await _manifests.FindAsync(baseVersionId, ct).ConfigureAwait(false);
            if (entry is null)
            {
                _log.Warn($"版本清单里找不到原版 {baseVersionId}，无法还原实例 {versionId}");
                return false;
            }

            var vanilla = await _manifests.GetVersionJsonAsync(entry, ct).ConfigureAwait(false);
            vanilla.Id = versionId;
            vanilla.InheritsFrom = null;
            vanilla.Jar = versionId;
            if (string.IsNullOrWhiteSpace(vanilla.ClientVersion))
            {
                vanilla.ClientVersion = baseVersionId;
            }

            _repository.Save(gameDirectory, vanilla);
        }

        _log.Info($"已卸载实例 {versionId} 的加载器，恢复为原版 {baseVersionId}");
        return true;
    }

    // 清理 libraries 下没有任何已安装实例引用的 jar。
    // 只处理 .jar，保留 .cache / .txt 等加载器工具文件；任一版本 JSON 损坏时直接中止，避免误删。
    public LibraryCleanupResult CleanupUnusedLibraries(string gameDirectory)
    {
        var librariesRoot = GameInstaller.LibrariesDirectory(gameDirectory);
        if (!Directory.Exists(librariesRoot))
        {
            return new LibraryCleanupResult();
        }

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var versionId in _repository.ListInstalledIds(gameDirectory))
        {
            var version = _repository.TryLoad(gameDirectory, versionId)
                          ?? throw new InvalidDataException(
                              $"实例 {versionId} 的版本 JSON 损坏，已取消清理");

            foreach (var library in version.Libraries ?? new List<Library>())
            {
                AddLibraryPaths(referenced, gameDirectory, library);
            }
        }

        var scanned = 0;
        var deleted = 0;
        long deletedBytes = 0;
        var failures = new List<string>();
        var enumerateOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
        };

        foreach (var path in Directory.EnumerateFiles(librariesRoot, "*.jar", enumerateOptions))
        {
            scanned++;
            var fullPath = Path.GetFullPath(path);
            if (referenced.Contains(fullPath))
            {
                continue;
            }

            try
            {
                var length = new FileInfo(fullPath).Length;
                File.Delete(fullPath);
                deleted++;
                deletedBytes += length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(fullPath);
                _log.Warn($"删除未使用库失败：{fullPath}", ex);
            }
        }

        DeleteEmptyDirectories(librariesRoot);
        _log.Info($"清理未使用库完成：扫描 {scanned} 个，删除 {deleted} 个（{deletedBytes} 字节），无法删除 {failures.Count} 个");
        return new LibraryCleanupResult
        {
            ScannedFiles = scanned,
            DeletedFiles = deleted,
            DeletedBytes = deletedBytes,
            FailedFiles = failures,
        };
    }

    // 按 Maven 路径把所有可能被引用的制品都记为「使用中」，宁可多留也不误删。
    private static void AddLibraryPaths(HashSet<string> paths, string gameDirectory, Library library)
    {
        Add(library.Downloads?.Artifact?.Path);
        Add(library.ArtifactPath());

        if (library.Downloads?.Classifiers is { Count: > 0 } classifiers)
        {
            foreach (var (classifier, info) in classifiers)
            {
                Add(info?.Path);
                Add(library.ArtifactPath(classifier));
            }
        }

        if (library.Natives is { Count: > 0 } natives)
        {
            foreach (var classifier in natives.Values)
            {
                if (string.IsNullOrWhiteSpace(classifier))
                {
                    continue;
                }

                Add(library.ArtifactPath(classifier.Replace("${arch}", GameEnvironment.ArchitectureBits)));
            }
        }

        void Add(string? artifactPath)
        {
            if (string.IsNullOrWhiteSpace(artifactPath))
            {
                return;
            }

            try
            {
                paths.Add(GameInstaller.LibraryFilePath(gameDirectory, artifactPath));
            }
            catch (Exception ex) when (ex is InvalidDataException
                                           or ArgumentException
                                           or NotSupportedException)
            {
                // 远端元数据里的异常路径无法对应本地文件，忽略即可
            }
        }
    }

    private static void DeleteEmptyDirectories(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
        };

        foreach (var directory in Directory
                     .EnumerateDirectories(root, "*", options)
                     .OrderByDescending(path => path.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目录被占用就留着，不影响清理结果
            }
        }
    }
}
