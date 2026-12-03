using System.Text.Json;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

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

    private string? FindKey(string versionId) =>
        Overrides.Keys.FirstOrDefault(key =>
            string.Equals(key, versionId, StringComparison.OrdinalIgnoreCase));

    public InstanceConfig Load(string gameDirectory, string versionId)
    {
        var key = FindKey(versionId);
        return key is null ? new InstanceConfig() : Overrides[key];
    }

    public void Save(string gameDirectory, string versionId, InstanceConfig config)
    {
        var key = FindKey(versionId);

        if (config.IsEmpty)
        {
            if (key is not null)
            {
                Overrides.Remove(key);
                _config.Save();
            }

            return;
        }

        Overrides[key ?? versionId] = config;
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

        RemoveOverride(versionId);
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

        RemoveOverride(versionId);
        return true;
    }

    private void RemoveOverride(string versionId)
    {
        var key = FindKey(versionId);
        if (key is null)
        {
            return;
        }

        Overrides.Remove(key);
        _config.Save();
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

        var oldKey = FindKey(instanceId);
        if (oldKey is not null)
        {
            var overrides = Overrides[oldKey];
            Overrides.Remove(oldKey);
            Overrides[newId] = overrides;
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
        if (string.IsNullOrWhiteSpace(baseVersionId)
            || string.Equals(baseVersionId, versionId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var version = _repository.TryLoad(gameDirectory, versionId);
        if (version is null)
        {
            return false;
        }

        var baseVersion = _repository.TryLoad(gameDirectory, baseVersionId);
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
}
