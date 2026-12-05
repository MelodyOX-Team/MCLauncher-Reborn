using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Secrets;

namespace MCLauncher.Core.Services;

// 凭据覆盖顺序：MsClientId 为配置文件 > 环境变量 > LocalSecrets；CurseForge Key 为环境变量 > LocalSecrets。
public sealed class ConfigService
{
    private const string SettingsFileName = "settings.json";

    private readonly IConfigStore _store;
    private readonly ILogger _log;
    private readonly bool _includeBuiltInSecrets;

    public ConfigService(IConfigStore store, ILogger log, bool includeBuiltInSecrets = true)
    {
        _store = store;
        _log = log;
        _includeBuiltInSecrets = includeBuiltInSecrets;
    }

    public AppSettings Settings { get; private set; } = new();

    public bool IsFirstRun { get; private set; }

    public string ConfigDirectory => _store.ConfigDirectory;

    public string LogDirectory => Path.Combine(_store.ConfigDirectory, "logs");

    public void Load()
    {
        var path = Path.Combine(_store.ConfigDirectory, SettingsFileName);
        IsFirstRun = !File.Exists(path);

        Settings = _store.Load(SettingsFileName, () => new AppSettings());
        NormalizeSettings();
        _log.Info($"已加载设置：{path}");
    }

    // 旧配置或手改过的 JSON 可能把集合写成 null，后续 LINQ 会直接 NRE。
    private void NormalizeSettings()
    {
        Settings.GameFolders ??= new List<string>();
        Settings.DetectedJavas ??= new List<DetectedJava>();
        Settings.AuthServers ??= new List<AuthServerEntry>();
        Settings.InstanceOverrides ??= new Dictionary<string, InstanceConfig>();
        Settings.GameFolders.RemoveAll(string.IsNullOrWhiteSpace);

        // 旧版默认品牌是「忘却的旋律」，升级后换成带 Launched by 的新默认；
        // 只有仍是旧默认值时才迁移，用户自定义过的保持原样。
        // 迁移只做一次：已迁移过的配置即使再填回旧默认也不改写。
        if (!Settings.VersionTypeMigrated)
        {
            if (string.Equals(Settings.VersionType, "忘却的旋律", StringComparison.Ordinal))
            {
                Settings.VersionType = LaunchArgumentBuilder.BrandVersionType;
            }

            Settings.VersionTypeMigrated = true;
        }
    }

    public bool Save()
    {
        return _store.Save(SettingsFileName, Settings);
    }

    public string? ResolveMsClientId()
    {
        if (!string.IsNullOrWhiteSpace(Settings.MsClientId))
        {
            return Settings.MsClientId!.Trim();
        }

        var fromEnv = Environment.GetEnvironmentVariable("MCLR_MS_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv.Trim();
        }

        return _includeBuiltInSecrets && !string.IsNullOrWhiteSpace(LocalSecrets.MsClientId)
            ? LocalSecrets.MsClientId.Trim()
            : null;
    }

    public string? ResolveCurseForgeApiKey()
    {
        var fromEnv = Environment.GetEnvironmentVariable("MCLR_CURSEFORGE_API_KEY");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv.Trim();
        }

        return _includeBuiltInSecrets && !string.IsNullOrWhiteSpace(LocalSecrets.CurseForgeApiKey)
            ? LocalSecrets.CurseForgeApiKey.Trim()
            : null;
    }

    public void EnsureKnownGameFolders(string launcherDirectory)
    {
        EnsureDefaultGameFolder(launcherDirectory);

        var official = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

        if (!Directory.Exists(official) ||
            Settings.GameFolders.Any(folder => SameFolder(folder, official)))
        {
            return;
        }

        Settings.GameFolders.Add(Path.GetFullPath(official).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static bool SameFolder(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    public string EnsureDefaultGameFolder(string launcherDirectory)
    {
        var candidate = Path.Combine(launcherDirectory, ".minecraft");
        if (!Settings.GameFolders.Any(p => string.Equals(
                Path.GetFullPath(p).TrimEnd('\\'),
                Path.GetFullPath(candidate).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase)))
        {
            Settings.GameFolders.Add(candidate);
        }

        Settings.SelectedGameFolder ??= candidate;

        try
        {
            if (!Directory.Exists(candidate))
            {
                Directory.CreateDirectory(candidate);
                _log.Info($"已创建默认游戏目录：{candidate}");
            }

            if (!Directory.Exists(Settings.SelectedGameFolder))
            {
                Directory.CreateDirectory(Settings.SelectedGameFolder);
                _log.Info($"已创建游戏目录：{Settings.SelectedGameFolder}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException)
        {
            _log.Warn($"创建游戏目录失败：{Settings.SelectedGameFolder}", ex);
        }

        return Settings.SelectedGameFolder;
    }
}
