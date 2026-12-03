using System.IO.Compression;
using System.Text;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

public sealed class VersionTypePatchServiceTests
{
    private const string VersionJson = """
    {"id":"26.3","name":"26.3","world_version":5023,"protocol_version":777,"stable":true}
    """;

    private const string TitleScreenPath = "net/minecraft/client/gui/screens/TitleScreen.class";

    private static string CreateJar(
        TempDirectory temp,
        string versionJson = VersionJson,
        bool includeVersionJson = true,
        bool includeTitleScreen = true,
        bool titleScreenHasVersionType = false)
    {
        var path = temp.File("client.jar");

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);

        if (includeVersionJson)
        {
            var entry = archive.CreateEntry("version.json");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(versionJson);
        }

        if (includeTitleScreen)
        {
            var entry = archive.CreateEntry(TitleScreenPath);
            using var stream = entry.Open();
            var bytes = titleScreenHasVersionType
                ? Encoding.UTF8.GetBytes("\u0000versionType\u0000getVersionType")
                : Encoding.UTF8.GetBytes("\u0000menu.modded\u0000");
            stream.Write(bytes);
        }

        return path;
    }

    [Fact]
    public void 新版客户端会生成带品牌的版本文件()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "26.3", "忘却的旋律", temp.File("cfg"), new TestLog());

        Assert.NotNull(directory);
        var json = File.ReadAllText(Path.Combine(directory!, "version.json"));
        Assert.Contains("26.3 忘却的旋律", json, StringComparison.Ordinal);
        Assert.Contains("忘却的旋律", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u5fd8", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 品牌为空时回落到默认品牌()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "26.3", null, temp.File("cfg"), new TestLog());

        Assert.NotNull(directory);
        var json = File.ReadAllText(Path.Combine(directory!, "version.json"));
        Assert.Contains(LaunchArgumentBuilder.BrandVersionType, json, StringComparison.Ordinal);
    }

    [Fact]
    public void 旧版客户端不生成补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, titleScreenHasVersionType: true);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "1.20.4", "忘却的旋律", temp.File("cfg"), new TestLog());

        Assert.Null(directory);
    }

    [Fact]
    public void 没有TitleScreen时按旧版处理()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, includeTitleScreen: false);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "1.7.10", "忘却的旋律", temp.File("cfg"), new TestLog());

        Assert.Null(directory);
    }

    [Fact]
    public void release不生成补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "26.3", "release", temp.File("cfg"), new TestLog());

        Assert.Null(directory);
    }

    [Fact]
    public void 原名已包含品牌时不重复追加()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, """
        {"id":"26.3","name":"26.3 忘却的旋律","stable":true}
        """);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "26.3", "忘却的旋律", temp.File("cfg"), new TestLog());

        Assert.Null(directory);
    }

    [Fact]
    public void 缺少version文件时不生成补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, includeVersionJson: false);

        var directory = VersionTypePatchService.TryPrepare(
            jar, "26.3", "忘却的旋律", temp.File("cfg"), new TestLog());

        Assert.Null(directory);
    }

    [Fact]
    public void 同一实例重复调用复用同一目录()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var first = VersionTypePatchService.TryPrepare(jar, "26.3", "忘却的旋律", config, new TestLog());
        var second = VersionTypePatchService.TryPrepare(jar, "26.3", "忘却的旋律", config, new TestLog());

        Assert.NotNull(first);
        Assert.Equal(first, second, StringComparer.OrdinalIgnoreCase);
        Assert.Single(Directory.GetDirectories(Path.Combine(config, "version-type-patch")));
    }

    [Fact]
    public void 修改品牌会生成新的补丁目录()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var first = VersionTypePatchService.TryPrepare(jar, "26.3", "品牌甲", config, new TestLog());
        var second = VersionTypePatchService.TryPrepare(jar, "26.3", "品牌乙", config, new TestLog());

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void 补丁JSON保留除name外的其他字段()
    {
        var json = VersionTypePatchService.BuildPatchedJson(VersionJson, "忘却的旋律");

        Assert.NotNull(json);
        Assert.Contains("\"world_version\"", json, StringComparison.Ordinal);
        Assert.Contains("5023", json, StringComparison.Ordinal);
    }
}
