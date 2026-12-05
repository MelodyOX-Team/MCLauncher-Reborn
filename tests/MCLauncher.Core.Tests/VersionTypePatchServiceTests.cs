using System.IO.Compression;
using System.Text;
using MCLauncher.Core.Models;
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

    private const string NeoForgeMainClass = "net.neoforged.fml.startup.Client";

    private static string CreateJar(
        TempDirectory temp,
        string versionJson = VersionJson,
        bool includeVersionJson = true,
        bool includeTitleScreen = true,
        bool titleScreenHasVersionType = false,
        bool includeSignature = false,
        bool includeMainClass = false,
        string? path = null,
        string? manifest = null,
        bool includeMcpVersionClass = false)
    {
        path ??= temp.File("client.jar");
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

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

        if (includeMainClass)
        {
            var entry = archive.CreateEntry("net/minecraft/client/main/Main.class");
            using var stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes("\u0000main\u0000"));
        }

        if (includeMcpVersionClass)
        {
            var entry = archive.CreateEntry("net/minecraftforge/versions/mcp/MCPVersion.class");
            using var stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes("\u0000mcp\u0000"));
        }

        if (manifest is not null)
        {
            var entry = archive.CreateEntry("META-INF/MANIFEST.MF");
            using var stream = entry.Open();
            stream.Write(Encoding.UTF8.GetBytes(manifest));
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
        string? configDirectory = null,
        List<Library>? libraries = null,
        string? neoForgeVersion = null)
    {
        var version = new GameVersionJson { MainClass = mainClass, Libraries = libraries };
        if (neoForgeVersion is not null)
        {
            version.Arguments = new ArgumentsBlock
            {
                Game = new List<ArgumentEntry>
                {
                    new() { Values = { "--fml.neoForgeVersion", neoForgeVersion } },
                    new() { Values = { "--fml.mcVersion", "26.3" } },
                },
            };
        }

        return VersionTypePatchService.TryPrepare(
            jar,
            version,
            temp.File("libs"),
            "26.3",
            brand,
            configDirectory ?? temp.File("cfg"),
            forceForLoader,
            new TestLog());
    }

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
    public void 加载器自带游戏jar时同时替换游戏jar与MCP清单()
    {
        using var temp = new TempDirectory();
        var clientJar = CreateJar(temp);
        var gameJar = CreateJar(
            temp,
            includeMainClass: true,
            path: temp.File(Path.Combine(
                "libs", "net", "minecraftforge", "forge", "26.3-66.1.9",
                "forge-26.3-66.1.9-client.jar")));
        var universalJar = CreateJar(
            temp,
            includeVersionJson: false,
            includeTitleScreen: false,
            includeSignature: true,
            includeMcpVersionClass: true,
            manifest: """
            Manifest-Version: 1.0
            Automatic-Module-Name: net.minecraftforge.forge

            Name: net/minecraftforge/versions/mcp/
            Specification-Title: Minecraft
            Specification-Version: 26.3
            Implementation-Version: 20260918.230105

            """,
            path: temp.File(Path.Combine(
                "libs", "net", "minecraftforge", "forge", "26.3-66.1.9",
                "forge-26.3-66.1.9-universal.jar")));

        var libraries = new List<Library>
        {
            new() { Name = "net.minecraftforge:forge:26.3-66.1.9:client" },
            new() { Name = "net.minecraftforge:forge:26.3-66.1.9:universal" },
        };

        var result = Prepare(
            clientJar, temp,
            mainClass: "net.minecraftforge.bootstrap.ForgeBootstrap",
            forceForLoader: true,
            libraries: libraries);

        Assert.Null(result.ClasspathDirectory);
        Assert.Null(result.ReplacementClientJar);
        Assert.NotNull(result.LibraryReplacements);
        Assert.Equal(2, result.LibraryReplacements!.Count);

        var gameReplacement = Assert.Single(
            result.LibraryReplacements!,
            item => string.Equals(item.OriginalPath, gameJar, StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(gameJar, gameReplacement.ReplacementPath, StringComparer.OrdinalIgnoreCase);

        using (var archive = ZipFile.OpenRead(gameReplacement.ReplacementPath))
        using (var reader = new StreamReader(archive.GetEntry("version.json")!.Open(), Encoding.UTF8))
        {
            Assert.Contains("26.3 忘却的旋律", reader.ReadToEnd(), StringComparison.Ordinal);
        }

        var mcpReplacement = Assert.Single(
            result.LibraryReplacements!,
            item => string.Equals(item.OriginalPath, universalJar, StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(universalJar, mcpReplacement.ReplacementPath, StringComparer.OrdinalIgnoreCase);

        using (var archive = ZipFile.OpenRead(mcpReplacement.ReplacementPath))
        {
            using var reader = new StreamReader(archive.GetEntry("META-INF/MANIFEST.MF")!.Open(), Encoding.UTF8);
            Assert.Contains("Specification-Version: 26.3 忘却的旋律", reader.ReadToEnd(), StringComparison.Ordinal);
            Assert.DoesNotContain(archive.Entries, item => item.FullName.EndsWith(".SF", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(archive.Entries, item => item.FullName.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase));
        }

        // 原 universal jar 必须保持原样
        using (var archive = ZipFile.OpenRead(universalJar))
        {
            using var reader = new StreamReader(archive.GetEntry("META-INF/MANIFEST.MF")!.Open(), Encoding.UTF8);
            Assert.DoesNotContain("忘却的旋律", reader.ReadToEnd(), StringComparison.Ordinal);
            Assert.Contains(archive.Entries, item => item.FullName.EndsWith(".SF", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void NeoForge原地修改补丁游戏jar并可在关闭强制后恢复()
    {
        using var temp = new TempDirectory();
        var clientJar = CreateJar(temp);
        var gameJar = CreateJar(
            temp,
            includeMainClass: true,
            path: temp.File(Path.Combine(
                "libs", "net", "neoforged", "minecraft-client-patched", "26.3.0.119",
                "minecraft-client-patched-26.3.0.119.jar")));

        var patched = Prepare(
            clientJar, temp, mainClass: NeoForgeMainClass, forceForLoader: true,
            neoForgeVersion: "26.3.0.119");

        Assert.Null(patched.ClasspathDirectory);
        Assert.Null(patched.ReplacementClientJar);
        Assert.Null(patched.LibraryReplacements);

        using (var archive = ZipFile.OpenRead(gameJar))
        using (var reader = new StreamReader(archive.GetEntry("version.json")!.Open(), Encoding.UTF8))
        {
            Assert.Contains("26.3 忘却的旋律", reader.ReadToEnd(), StringComparison.Ordinal);
        }

        var restored = Prepare(
            clientJar, temp, mainClass: NeoForgeMainClass, forceForLoader: false,
            neoForgeVersion: "26.3.0.119");

        Assert.Null(restored.ClasspathDirectory);
        using (var archive = ZipFile.OpenRead(gameJar))
        using (var reader = new StreamReader(archive.GetEntry("version.json")!.Open(), Encoding.UTF8))
        {
            Assert.DoesNotContain("忘却的旋律", reader.ReadToEnd(), StringComparison.Ordinal);
        }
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
        var instanceDirectory = Path.GetDirectoryName(Path.GetDirectoryName(result.ReplacementClientJar!))!;

        VersionTypePatchService.CleanupTransientCopies(config, "26.3");

        Assert.False(Directory.Exists(instanceDirectory));
        Assert.False(File.Exists(result.ReplacementClientJar));
    }
}
