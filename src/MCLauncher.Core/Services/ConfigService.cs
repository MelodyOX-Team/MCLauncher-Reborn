using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Secrets;

namespace MCLauncher.Core.Services;

// 凭据覆盖顺序：配置文件 > 环境变量 > LocalSecrets > null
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
        _log.Info($"已加载设置：{path}");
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
        if (!string.IsNullOrWhiteSpace(Settings.CurseForgeApiKey))
        {
            return Settings.CurseForgeApiKey!.Trim();
        }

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
