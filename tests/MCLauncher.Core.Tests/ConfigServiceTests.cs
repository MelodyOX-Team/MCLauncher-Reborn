using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public class ConfigServiceTests
{
    private static ConfigService CreateService(string root, out TestLog log)
    {
        log = new TestLog();
        var config = new ConfigService(
            new JsonConfigStore(Path.Combine(root, "config"), log),
            log,
            includeBuiltInSecrets: false);
        config.Load();
        return config;
    }

    private static void Cleanup(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void 首次运行会创建默认的minecraft目录()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcl-config-" + Guid.NewGuid().ToString("N"));
        var launcherDirectory = Path.Combine(root, "launcher");
        Directory.CreateDirectory(launcherDirectory);

        try
        {
            var config = CreateService(root, out var log);

            var selected = config.EnsureDefaultGameFolder(launcherDirectory);

            Assert.Equal(Path.Combine(launcherDirectory, ".minecraft"), selected);
            Assert.True(Directory.Exists(Path.Combine(launcherDirectory, ".minecraft")));
            Assert.Contains(log.Lines, line => line.Contains("已创建默认游戏目录"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void 选中的自定义目录不存在时也会被创建()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcl-config-" + Guid.NewGuid().ToString("N"));
        var launcherDirectory = Path.Combine(root, "launcher");
        var custom = Path.Combine(root, "custom-game");
        Directory.CreateDirectory(launcherDirectory);

        try
        {
            var config = CreateService(root, out _);
            config.Settings.SelectedGameFolder = custom;

            var selected = config.EnsureDefaultGameFolder(launcherDirectory);

            Assert.Equal(custom, selected);
            Assert.True(Directory.Exists(custom));
            Assert.True(Directory.Exists(Path.Combine(launcherDirectory, ".minecraft")));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void 首次加载会标记为首次运行保存后不再是首次()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcl-config-" + Guid.NewGuid().ToString("N"));

        try
        {
            var first = CreateService(root, out _);
            Assert.True(first.IsFirstRun);

            first.Save();

            var second = CreateService(root, out _);
            Assert.False(second.IsFirstRun);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void 旧默认版本类型只迁移一次之后手填旧默认保持不变()
    {
        using var temp = new TempDirectory();
        var configDir = Path.Combine(temp.Path, "config");
        Directory.CreateDirectory(configDir);

        // 模拟旧配置：没有 VersionTypeMigrated 字段，版本类型仍是旧默认值
        JsonUtil.SerializeToFile(
            Path.Combine(configDir, "settings.json"),
            new { VersionType = "忘却的旋律" });

        var first = CreateService(temp.Path, out _);
        Assert.Equal(LaunchArgumentBuilder.BrandVersionType, first.Settings.VersionType);
        Assert.True(first.Settings.VersionTypeMigrated);
        first.Save();

        // 迁移完成后用户主动填回旧默认值，再次加载不应被改写
        first.Settings.VersionType = "忘却的旋律";
        first.Save();

        var second = CreateService(temp.Path, out _);
        Assert.Equal("忘却的旋律", second.Settings.VersionType);
        Assert.True(second.Settings.VersionTypeMigrated);
    }
}
