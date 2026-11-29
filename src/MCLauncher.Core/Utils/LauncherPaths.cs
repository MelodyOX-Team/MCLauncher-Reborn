using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Utils;

public static class LauncherPaths
{
    public const string ConfigFolderName = "mclcfg";

    public const string LegacyConfigFolderName = ".fmmcl";

    // 旧目录改名失败（比如日志被另一个实例占着）就继续用旧目录，别把配置丢了。
    public static string EnsureConfigDirectory(string baseDirectory, ILogger? log = null)
    {
        var current = Path.Combine(baseDirectory, ConfigFolderName);
        var legacy = Path.Combine(baseDirectory, LegacyConfigFolderName);

        if (Directory.Exists(current) || !Directory.Exists(legacy))
        {
            return current;
        }

        try
        {
            Directory.Move(legacy, current);
            log?.Info($"配置目录已迁移：{LegacyConfigFolderName} → {ConfigFolderName}");
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"配置目录迁移失败，继续使用旧目录：{legacy}", ex);
            return legacy;
        }
    }
}
