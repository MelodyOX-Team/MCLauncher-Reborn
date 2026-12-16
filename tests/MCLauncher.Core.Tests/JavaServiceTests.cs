using MCLauncher.Core.Models;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

public sealed class JavaServiceTests
{
    // 1.8.0_292 归一为 8.0.292.0，update 号落在补丁位，8u292 才会排在 8u202 之前
    [Theory]
    [InlineData("1.8.0_292", 8, 0, 292, 0)]
    [InlineData("17.0.1", 17, 0, 1, 0)]
    [InlineData("11.0.20", 11, 0, 20, 0)]
    [InlineData("9", 9, 0, 0, 0)]
    [InlineData("21.0.2", 21, 0, 2, 0)]
    [InlineData("25.0.4.1", 25, 0, 4, 1)]
    [InlineData("1.7.0_80", 7, 0, 80, 0)]
    public void 版本号归一为四段(string version, int major, int minor, int patch, int build)
    {
        var (m, n, p, b) = JavaService.NormalizeVersion(version);
        Assert.Equal((major, minor, patch, build), (m, n, p, b));
    }

    [Fact]
    public void 空版本串不崩溃()
    {
        Assert.Equal((0, 0, 0, 0), JavaService.NormalizeVersion(null));
        Assert.Equal((0, 0, 0, 0), JavaService.NormalizeVersion(""));
        Assert.Equal((0, 0, 0, 0), JavaService.NormalizeVersion("不是数字"));
    }

    [JavaFact]
    public void 探测真实Java()
    {
        var java = FindRealJava();
        Assert.NotNull(java);

        var service = new JavaService(new TestLog());
        var info = service.Probe(java);

        Assert.NotNull(info);
        Assert.True(info!.Is64Bit, "本机 Java 应为 64 位");
        Assert.True(info.MajorVersion >= 8, $"版本号解析异常：{info.RawVersion}");
        Assert.Equal(java, info.Path);
    }

    [Fact]
    public void 探测不存在的路径返回空()
    {
        using var temp = new TempDirectory();
        var service = new JavaService(new TestLog());
        Assert.Null(service.Probe(temp.File("not-a-java.exe")));
    }

    [Fact]
    public void 探测一个非Java的可执行文件不会挂()
    {
        using var temp = new TempDirectory();
        var fake = temp.File("fake-java.exe");
        File.WriteAllText(fake, "这不是可执行程序");

        var service = new JavaService(new TestLog());
        Assert.Null(service.Probe(fake));
    }

    [Fact]
    public void 枚举候选路径不会抛异常且包含JAVA_HOME()
    {
        var service = new JavaService(new TestLog());
        var candidates = service.EnumerateCandidates();

        Assert.NotNull(candidates);

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var expected = Path.Combine(javaHome!, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
            Assert.Contains(candidates, c => string.Equals(c, expected, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void 扫描出的运行时按版本降序且跳过32位()
    {
        var service = new JavaService(new TestLog());
        var detected = service.Detect();

        foreach (var java in detected)
        {
            Assert.True(java.Is64Bit);
        }

        for (var i = 1; i < detected.Count; i++)
        {
            Assert.True(detected[i - 1].SortKey.CompareTo(detected[i].SortKey) >= 0, "结果应按版本降序");
        }

        Assert.Same(detected, service.Detect());
    }

    [Fact]
    public void 按目标主版本挑最合适的Java()
    {
        var service = new JavaService(new TestLog());
        var pool = new[]
        {
            Fake("8", 8, 0, 292),
            Fake("11", 11, 0, 20),
            Fake("17", 17, 0, 9),
            Fake("17.0.1", 17, 0, 1),
            Fake("21", 21, 0, 2),
        };

        Assert.Equal("17", service.SelectBest(17, pool)!.RawVersion);
        Assert.Equal("11", service.SelectBest(9, pool)!.RawVersion);
        Assert.Null(service.SelectBest(25, pool));
        Assert.Equal("8", service.SelectBest(7, pool)!.RawVersion);

        Assert.Null(service.SelectBest(17, Array.Empty<JavaInfo>()));
    }

    [Fact]
    public void Java8只接受主版本完全匹配()
    {
        var service = new JavaService(new TestLog());

        // 只有 11/17/21 时不拿新版跑旧版 Forge，交给上层下 Java 8
        var newerOnly = new[]
        {
            Fake("11", 11, 0, 20),
            Fake("17", 17, 0, 9),
            Fake("21", 21, 0, 2),
        };
        Assert.Null(service.SelectBest(8, newerOnly));

        var pool = new[]
        {
            Fake("8.0.202", 8, 0, 202),
            Fake("8.0.292", 8, 0, 292),
            Fake("11", 11, 0, 20),
        };
        Assert.Equal("8.0.292", service.SelectBest(8, pool)!.RawVersion);
    }

    [Fact]
    public void 能否运行的判定()
    {
        var java = Fake("17", 17, 0, 0);
        Assert.True(java.CanRun(8));
        Assert.True(java.CanRun(17));
        Assert.False(java.CanRun(21));
    }

    private static JavaInfo Fake(string raw, int major, int minor, int patch) => new()
    {
        Path = $"C:/fake/{raw}/bin/java.exe",
        RawVersion = raw,
        MajorVersion = major,
        MinorVersion = minor,
        PatchVersion = patch,
        Is64Bit = true,
    };

    // 默认参数保持 JavaFact 等既有调用点兼容；minimumMajor 用来排除旧版 Java（如 Live 用例要求 Java 8+）
    internal static string? FindRealJava(int minimumMajor = 0, CancellationToken ct = default)
    {
        var service = new JavaService(new TestLog());
        foreach (var candidate in service.EnumerateCandidates())
        {
            ct.ThrowIfCancellationRequested();

            var info = service.Probe(candidate, ct);
            // Probe 内部会把取消当作探测失败返回 null，这里补一次检查，避免把取消当成“没有 Java”。
            ct.ThrowIfCancellationRequested();
            if (info is not null && info.MajorVersion >= minimumMajor)
            {
                return candidate;
            }
        }

        ct.ThrowIfCancellationRequested();
        return null;
    }
}
