using System.Diagnostics;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

// 主类换成 -version 交给真实 java，非法选项会让退出码非 0，又不用真起游戏
[Trait("Category", "Live")]
public sealed class GameLaunchLiveTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(12);

    [JavaFact]
    public async Task 真实版本的JVM参数能被java接受且classpath全部存在()
    {
        using var temp = new TempDirectory();
        using var stack = LiveTestStack.Create(Path.Combine(temp.Path, ".cache"));
        using var cts = new CancellationTokenSource(Timeout);

        // 与 JavaFact 使用同一套探测范围，并按原逻辑只接受 Java 8+，避免旧版 Java 假失败
        var javaPath = JavaServiceTests.FindRealJava(minimumMajor: 8, ct: cts.Token)
                       ?? throw new InvalidOperationException("JavaFact 已通过，但本机没有探测到 Java 8 及以上版本的可用 Java");

        const string versionId = "1.13.2";
        var version = await stack.FetchVersionAsync(versionId, cts.Token);
        var report = await stack.Installer.InstallVersionAsync(
            temp.Path,
            version,
            new InstallOptions { DownloadAssets = false, MaxParallel = 16 },
            null,
            cts.Token);

        Assert.True(report.Success, GameInstallerLiveTests.Describe(report));

        var account = Account.CreateOffline("Tester");
        var command = stack.ArgumentBuilder.Build(stack.CreateLaunchContext(
            temp.Path,
            versionId,
            account,
            new LaunchOptions { MaxMemoryMb = 1024, MinMemoryMb = 256 },
            javaPath));

        foreach (var argument in command.ToArgumentList())
        {
            Assert.DoesNotContain("${", argument);
        }

        var classpathEntries = command.Classpath.Split(Path.PathSeparator);
        Assert.True(classpathEntries.Length > 5, $"classpath 项太少：{classpathEntries.Length}");
        foreach (var entry in classpathEntries)
        {
            Assert.True(File.Exists(entry), $"classpath 项不存在：{entry}");
        }

        var startInfo = new ProcessStartInfo(javaPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in command.JvmArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add("-version");

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        var stdout = await process!.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = await process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token);

        var combined = stdout + Environment.NewLine + stderr;

        Assert.DoesNotContain("Unrecognized option", combined);
        Assert.DoesNotContain("Could not create the Java Virtual Machine", combined);
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("version", combined, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task 真实版本的游戏参数含全部必需项且资产目录解析正确()
    {
        using var temp = new TempDirectory();
        using var stack = LiveTestStack.Create(Path.Combine(temp.Path, ".cache"));
        using var cts = new CancellationTokenSource(Timeout);

        const string versionId = "1.13.2";
        var version = await stack.FetchVersionAsync(versionId, cts.Token);
        var report = await stack.Installer.InstallVersionAsync(
            temp.Path,
            version,
            new InstallOptions { DownloadAssets = false, MaxParallel = 16 },
            null,
            cts.Token);
        Assert.True(report.Success, GameInstallerLiveTests.Describe(report));

        Assert.True(File.Exists(VersionRepository.VersionJsonPath(temp.Path, versionId)), "版本 JSON 缺失");
        Assert.True(File.Exists(VersionRepository.VersionJarPath(temp.Path, versionId)), "客户端 jar 缺失");
        Assert.NotEmpty(Directory.GetFiles(
            GameInstaller.LibrariesDirectory(temp.Path), "*.jar", SearchOption.AllDirectories));

        var options = new LaunchOptions { Width = 1280, Height = 720 };
        var context = stack.CreateLaunchContext(
            temp.Path,
            versionId,
            Account.CreateOffline("Tester"),
            options,
            "java");

        var command = stack.ArgumentBuilder.Build(context);
        var game = command.GameArguments;

        Assert.Contains("--username", game);
        Assert.Contains("--accessToken", game);
        Assert.Contains("--uuid", game);
        Assert.Contains("--assetIndex", game);
        Assert.Equal("1280", game[IndexOf(game, "--width") + 1]);
        Assert.Equal("720", game[IndexOf(game, "--height") + 1]);

        Assert.Equal("net.minecraft.client.main.Main", command.MainClass);
        Assert.Equal(GameInstaller.AssetsDirectory(temp.Path), context.AssetsRoot);
        Assert.Equal(GameInstaller.LibrariesDirectory(temp.Path), context.LibrariesDirectory);
        Assert.True(context.NativesDirectory.Contains("natives-", StringComparison.OrdinalIgnoreCase));
    }

    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

// 未安装版本在读取本地存储后就会立即报错，不会访问网络，放在非 Live 类里让 CI 也能执行
public sealed class GameLaunchOfflineTests
{
    [Fact]
    public async Task 未安装的版本启动时给出明确错误()
    {
        using var temp = new TempDirectory();
        using var stack = LiveTestStack.Create(Path.Combine(temp.Path, ".cache"));

        var request = new GameLaunchRequest
        {
            GameRoot = temp.Path,
            VersionId = "未安装的版本",
            Account = Account.CreateOffline("Tester"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stack.LaunchService.LaunchAsync(request, new MCLauncher.Core.Logging.LaunchLogBuffer()));
    }
}
