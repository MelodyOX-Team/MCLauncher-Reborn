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

    private const string VanillaMainClass = "net.minecraft.client.main.Main";

    private const string FabricMainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient";

    private static string CreateJar(
        TempDirectory temp,
        string versionJson = VersionJson,
        bool includeVersionJson = true,
        bool includeTitleScreen = true,
        bool titleScreenHasVersionType = false,
        bool includeSignature = false)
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

        if (includeSignature)
        {
            foreach (var name in new[] { "META-INF/BRAND.SF", "META-INF/BRAND.RSA", "META-INF/BRAND.DSA", "META-INF/BRAND.EC" })
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes("signature"));
            }
        }

        var asset = archive.CreateEntry("assets/icon.png");
        using (var stream = asset.Open())
        {
            stream.Write(Encoding.UTF8.GetBytes("png"));
        }

        return path;
    }

    private static VersionTypePatchService.VersionTypePatchResult Prepare(
        string jar,
        TempDirectory temp,
        string? brand = "忘却的旋律",
        string mainClass = VanillaMainClass,
        bool forceForLoader = false,
        string? configDirectory = null) =>
        VersionTypePatchService.TryPrepare(
            jar,
            "26.3",
            brand,
            configDirectory ?? temp.File("cfg"),
            mainClass,
            forceForLoader,
            new TestLog());

    [Fact]
    public void 新版客户端会生成带品牌的版本文件()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var result = Prepare(jar, temp);

        Assert.NotNull(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
        var json = File.ReadAllText(Path.Combine(result.ClasspathDirectory!, "version.json"));
        Assert.Contains("26.3 忘却的旋律", json, StringComparison.Ordinal);
        Assert.Contains("忘却的旋律", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u5fd8", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 品牌为空时回落到默认品牌()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var result = Prepare(jar, temp, brand: null);

        Assert.NotNull(result.ClasspathDirectory);
        var json = File.ReadAllText(Path.Combine(result.ClasspathDirectory!, "version.json"));
        Assert.Contains(LaunchArgumentBuilder.BrandVersionType, json, StringComparison.Ordinal);
    }

    [Fact]
    public void 旧版客户端不生成补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, titleScreenHasVersionType: true);

        var result = Prepare(jar, temp);

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
    }

    [Fact]
    public void 没有TitleScreen时按旧版处理()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, includeTitleScreen: false);

        var result = Prepare(jar, temp);

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
    }

    [Fact]
    public void release不生成补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var result = Prepare(jar, temp, brand: "release");

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
    }

    [Fact]
    public void 原名已包含品牌时不重复追加()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, """
        {"id":"26.3","name":"26.3 忘却的旋律","stable":true}
        """);

        var result = Prepare(jar, temp);

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
    }

    [Fact]
    public void 缺少version文件时不生成补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, includeVersionJson: false);

        var result = Prepare(jar, temp);

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
    }

    [Fact]
    public void 同一实例重复调用复用同一目录()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var first = Prepare(jar, temp, configDirectory: config);
        var second = Prepare(jar, temp, configDirectory: config);

        Assert.NotNull(first.ClasspathDirectory);
        Assert.Equal(first.ClasspathDirectory, second.ClasspathDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Single(Directory.GetDirectories(Path.Combine(config, "version-type-patch")));
    }

    [Fact]
    public void 修改品牌会生成新的补丁目录()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var first = Prepare(jar, temp, brand: "品牌甲", configDirectory: config);
        var second = Prepare(jar, temp, brand: "品牌乙", configDirectory: config);

        Assert.NotNull(first.ClasspathDirectory);
        Assert.NotNull(second.ClasspathDirectory);
        Assert.NotEqual(first.ClasspathDirectory, second.ClasspathDirectory, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void 补丁JSON保留除name外的其他字段()
    {
        var json = VersionTypePatchService.BuildPatchedJson(VersionJson, "忘却的旋律");

        Assert.NotNull(json);
        Assert.Contains("\"world_version\"", json, StringComparison.Ordinal);
        Assert.Contains("5023", json, StringComparison.Ordinal);
    }

    [Fact]
    public void 加载器实例默认不生成补丁也不复制jar()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var result = Prepare(jar, temp, mainClass: FabricMainClass, forceForLoader: false);

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
        Assert.False(Directory.Exists(Path.Combine(temp.File("cfg"), "version-type-patch", "client-jars")));
    }

    [Fact]
    public void 加载器实例勾选后生成临时客户端副本()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, includeSignature: true);
        var originalBytes = File.ReadAllBytes(jar);

        var result = Prepare(jar, temp, mainClass: FabricMainClass, forceForLoader: true);

        Assert.Null(result.ClasspathDirectory);
        Assert.NotNull(result.ReplacementClientJar);
        Assert.True(File.Exists(result.ReplacementClientJar));

        using var archive = ZipFile.OpenRead(result.ReplacementClientJar!);
        using var reader = new StreamReader(archive.GetEntry("version.json")!.Open(), Encoding.UTF8);
        var json = reader.ReadToEnd();
        Assert.Contains("26.3 忘却的旋律", json, StringComparison.Ordinal);

        Assert.Equal(originalBytes, File.ReadAllBytes(jar));
    }

    [Fact]
    public void 临时副本会移除签名文件()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp, includeSignature: true);

        var result = Prepare(jar, temp, mainClass: FabricMainClass, forceForLoader: true);

        Assert.NotNull(result.ReplacementClientJar);
        using var archive = ZipFile.OpenRead(result.ReplacementClientJar!);
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith(".SF", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith(".EC", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(archive.Entries, entry => entry.FullName == "assets/icon.png");
    }

    [Fact]
    public void 原版实例勾选强制显示仍使用目录补丁()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);

        var result = Prepare(jar, temp, mainClass: VanillaMainClass, forceForLoader: true);

        Assert.NotNull(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
    }

    [Fact]
    public void 临时副本重复使用同一文件()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var first = Prepare(jar, temp, mainClass: FabricMainClass, forceForLoader: true, configDirectory: config);
        var second = Prepare(jar, temp, mainClass: FabricMainClass, forceForLoader: true, configDirectory: config);

        Assert.NotNull(first.ReplacementClientJar);
        Assert.Equal(first.ReplacementClientJar, second.ReplacementClientJar, StringComparer.OrdinalIgnoreCase);
        Assert.Single(Directory.GetDirectories(Path.Combine(config, "version-type-patch", "client-jars")));
    }

    [Fact]
    public void 修改品牌会生成新的临时副本()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var first = Prepare(jar, temp, brand: "品牌甲", mainClass: FabricMainClass, forceForLoader: true, configDirectory: config);
        var second = Prepare(jar, temp, brand: "品牌乙", mainClass: FabricMainClass, forceForLoader: true, configDirectory: config);

        Assert.NotNull(first.ReplacementClientJar);
        Assert.NotNull(second.ReplacementClientJar);
        Assert.NotEqual(first.ReplacementClientJar, second.ReplacementClientJar, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void 清理会删除临时副本缓存()
    {
        using var temp = new TempDirectory();
        var jar = CreateJar(temp);
        var config = temp.File("cfg");

        var result = Prepare(jar, temp, mainClass: FabricMainClass, forceForLoader: true, configDirectory: config);
        Assert.NotNull(result.ReplacementClientJar);

        VersionTypePatchService.CleanupTransientCopies(config);

        Assert.False(Directory.Exists(Path.Combine(config, "version-type-patch", "client-jars")));
        Assert.False(File.Exists(result.ReplacementClientJar));
    }
}
