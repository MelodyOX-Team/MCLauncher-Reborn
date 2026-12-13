using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public sealed class InstanceServiceTests : IDisposable
{
    private readonly List<HttpDownloader> _downloaders = new();

    private InstanceService Create(TempDirectory temp, out VersionRepository repository)
    {
        var log = new TestLog();
        repository = new VersionRepository(new VersionResolver(log), log);

        var config = new ConfigService(
            new JsonConfigStore(Path.Combine(temp.Path, "config"), log),
            log,
            includeBuiltInSecrets: false);
        config.Load();

        // 用例不联网，但 HttpDownloader 持有连接池，必须登记到 Dispose 统一释放。
        var downloader = new HttpDownloader(log);
        _downloaders.Add(downloader);

        var manifests = new VersionManifestService(
            downloader,
            new DownloadSourceResolver(log),
            log,
            Path.Combine(temp.Path, "cache"));

        return new InstanceService(repository, config, manifests, log);
    }

    public void Dispose()
    {
        foreach (var downloader in _downloaders)
        {
            downloader.Dispose();
        }
    }

    [Fact]
    public void 加载器实例会隐藏它依赖的原版基底()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>("""{"id":"26.3"}""")!);
        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"Fabric26.3","inheritsFrom":"26.3"}""")!);

        var visible = instances.ListVisibleInstanceIds(temp.Path);

        Assert.Equal(new[] { "Fabric26.3" }, visible);
    }

    [Fact]
    public void 没有被继承的原版仍然显示()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>("""{"id":"1.20.1"}""")!);
        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>("""{"id":"26.3"}""")!);
        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"Fabric26.3","inheritsFrom":"26.3"}""")!);

        var visible = instances.ListVisibleInstanceIds(temp.Path);

        Assert.Equal(new[] { "1.20.1", "Fabric26.3" }, visible);
    }

    [Fact]
    public void 实例覆盖项保存在全局设置且会清理空条目()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out _);

        var config = instances.Load(temp.Path, "26.3");
        config.MaxMemoryMb = 4096;
        config.Isolated = false;
        instances.Save(temp.Path, "26.3", config);

        Assert.Equal(4096, instances.Load(temp.Path, "26.3").MaxMemoryMb);
        Assert.False(instances.IsIsolated(temp.Path, "26.3", globalDefault: true));

        config.MaxMemoryMb = null;
        config.Isolated = null;
        instances.Save(temp.Path, "26.3", config);

        Assert.True(instances.IsIsolated(temp.Path, "26.3", globalDefault: true));
        Assert.Null(instances.Load(temp.Path, "26.3").MaxMemoryMb);
    }

    [Fact]
    public void 重命名实例会迁移全局覆盖项()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"OldName","jar":"OldName","mainClass":"net.minecraft.client.main.Main"}""")!);

        var config = instances.Load(temp.Path, "OldName");
        config.MaxMemoryMb = 8192;
        instances.Save(temp.Path, "OldName", config);

        var newId = instances.RenameInstance(temp.Path, "OldName", "Eternal");

        Assert.Equal("Eternal", newId);
        Assert.True(repository.IsInstalled(temp.Path, "Eternal"));
        Assert.False(repository.IsInstalled(temp.Path, "OldName"));
        Assert.Equal(8192, instances.Load(temp.Path, "Eternal").MaxMemoryMb);
        Assert.Null(instances.Load(temp.Path, "OldName").MaxMemoryMb);
    }

    [Fact]
    public void 重命名为已存在的实例名会追加序号()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"One","mainClass":"net.minecraft.client.main.Main"}""")!);
        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"Two","mainClass":"net.minecraft.client.main.Main"}""")!);

        var newId = instances.RenameInstance(temp.Path, "One", "Two");

        Assert.Equal("Two (2)", newId);
        Assert.True(repository.IsInstalled(temp.Path, "Two"));
        Assert.True(repository.IsInstalled(temp.Path, "Two (2)"));
        Assert.False(repository.IsInstalled(temp.Path, "One"));
    }

    [Fact]
    public void 删除实例会清掉全局覆盖项()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"26.3","mainClass":"net.minecraft.client.main.Main"}""")!);

        var config = instances.Load(temp.Path, "26.3");
        config.MaxMemoryMb = 4096;
        instances.Save(temp.Path, "26.3", config);

        Assert.True(instances.Delete(temp.Path, "26.3"));
        Assert.Null(instances.Load(temp.Path, "26.3").MaxMemoryMb);
    }

    [Fact]
    public async Task 基底存在时卸载加载器恢复为继承原版()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"26.3","mainClass":"net.minecraft.client.main.Main","libraries":[{"name":"base:a:1"}]}""")!);
        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"Fabric26.3","mainClass":"net.fabricmc.KnotClient","libraries":[{"name":"fabric:b:1"}]}""")!);

        Assert.True(await instances.RemoveLoaderAsync(temp.Path, "Fabric26.3", "26.3"));

        var restored = repository.TryLoad(temp.Path, "Fabric26.3")!;
        Assert.Equal("26.3", restored.InheritsFrom);
        Assert.Null(restored.MainClass);

        Assert.Equal(new[] { "Fabric26.3" }, instances.ListVisibleInstanceIds(temp.Path));
    }

    [Fact]
    public async Task 同名实例卸载加载器会尝试从版本清单还原()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        // 加载器合并进了同名版本，本地 JSON 已不再是原版基底，只能走版本清单。
        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"26.3","mainClass":"net.minecraftforge.bootstrap.ForgeBootstrap","clientVersion":"26.3"}""")!);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => instances.RemoveLoaderAsync(temp.Path, "26.3", "26.3", ct: cts.Token));

        // 失败时不能把加载器版本误写成原版
        var version = repository.TryLoad(temp.Path, "26.3")!;
        Assert.Equal("net.minecraftforge.bootstrap.ForgeBootstrap", version.MainClass);
    }

    [Fact]
    public void 从客户端jar读取导入实例的游戏版本()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"Eternal","jar":"Eternal","mainClass":"net.fabricmc.KnotClient"}""")!);
        var jarPath = VersionRepository.VersionJarPath(temp.Path, "Eternal");
        Directory.CreateDirectory(Path.GetDirectoryName(jarPath)!);
        ZipBuilder.Create(jarPath, ("version.json", """{"id":"26.3","name":"26.3"}"""));

        Assert.Equal("26.3", instances.ReadJarGameVersion(temp.Path, "Eternal"));
    }

    [Fact]
    public void 客户端jar没有版本信息时返回空()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out _);

        var jarPath = VersionRepository.VersionJarPath(temp.Path, "Eternal");
        Directory.CreateDirectory(Path.GetDirectoryName(jarPath)!);
        ZipBuilder.Create(jarPath, ("META-INF/MANIFEST.MF", "Manifest-Version: 1.0"));

        Assert.Null(instances.ReadJarGameVersion(temp.Path, "Eternal"));
        Assert.Null(instances.ReadJarGameVersion(temp.Path, "不存在"));
    }

    [Fact]
    public async Task DeleteAsync删除实例并清掉覆盖项()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"26.3","mainClass":"net.minecraft.client.main.Main"}""")!);

        var config = instances.Load(temp.Path, "26.3");
        config.MaxMemoryMb = 4096;
        instances.Save(temp.Path, "26.3", config);

        Assert.True(await instances.DeleteAsync(temp.Path, "26.3"));

        Assert.False(repository.IsInstalled(temp.Path, "26.3"));
        Assert.Null(instances.Load(temp.Path, "26.3").MaxMemoryMb);
    }

    [Fact]
    public async Task 删除实例失败时不会提前清除覆盖项()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"26.3","mainClass":"net.minecraft.client.main.Main"}""")!);

        var config = instances.Load(temp.Path, "26.3");
        config.MaxMemoryMb = 4096;
        instances.Save(temp.Path, "26.3", config);

        // 独占打开实例目录内的文件，让递归删除在 Windows 上抛错
        var lockedFile = Path.Combine(
            VersionRepository.VersionDirectory(temp.Path, "26.3"),
            "locked.jar");
        File.WriteAllText(lockedFile, "lock");
        using var holder = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Exception? error = null;
        try
        {
            await instances.DeleteAsync(temp.Path, "26.3");
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.NotNull(error);

        // 删除失败时覆盖项必须保留，否则重新打开实例会丢失内存等配置
        Assert.Equal(4096, instances.Load(temp.Path, "26.3").MaxMemoryMb);
    }

    [Fact]
    public void 清理未使用库只删除无人引用的jar()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """{"id":"26.3","libraries":[{"name":"org.example:used:1.0"}]}""")!);

        var used = CreateLibraryFile(temp, "org/example/used/1.0/used-1.0.jar");
        var unused = CreateLibraryFile(temp, "org/example/unused/1.0/unused-1.0.jar");
        var toolFile = CreateLibraryFile(temp, "org/example/unused/1.0/unused.cache");
        var emptyDirectory = Path.Combine(
            GameInstaller.LibrariesDirectory(temp.Path), "org", "example", "empty");
        Directory.CreateDirectory(emptyDirectory);

        var result = instances.CleanupUnusedLibraries(temp.Path);

        Assert.True(File.Exists(used));
        Assert.False(File.Exists(unused));
        Assert.True(File.Exists(toolFile));
        Assert.Equal(2, result.ScannedFiles);
        Assert.Equal(1, result.DeletedFiles);
        Assert.Equal(1, result.KeptFiles);
        Assert.Empty(result.FailedFiles);

        // 空目录收掉，但还留着 .cache 的目录不能删
        Assert.False(Directory.Exists(emptyDirectory));
        Assert.True(Directory.Exists(Path.Combine(
            GameInstaller.LibrariesDirectory(temp.Path), "org", "example", "unused")));
    }

    [Fact]
    public void 清理未使用库保留分类器和natives制品()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out var repository);

        repository.Save(temp.Path, JsonUtil.Deserialize<GameVersionJson>(
            """
            {"id":"26.3","libraries":[{
              "name":"org.example:multi:1.0",
              "downloads":{
                "artifact":{"path":"custom/dir/multi-1.0.jar"},
                "classifiers":{
                  "natives-windows":{"path":"org/example/multi/1.0/multi-1.0-natives-windows.jar"}
                }
              },
              "natives":{"windows":"natives-windows"}
            }]}
            """)!);

        var artifact = CreateLibraryFile(temp, "custom/dir/multi-1.0.jar");
        var classifier = CreateLibraryFile(temp, "org/example/multi/1.0/multi-1.0-natives-windows.jar");
        var unused = CreateLibraryFile(temp, "org/example/multi/1.0/multi-1.0-sources.jar");

        var result = instances.CleanupUnusedLibraries(temp.Path);

        Assert.True(File.Exists(artifact));
        Assert.True(File.Exists(classifier));
        Assert.False(File.Exists(unused));
        Assert.Equal(1, result.DeletedFiles);
    }

    [Fact]
    public void 版本JSON损坏时取消清理()
    {
        using var temp = new TempDirectory();
        var instances = Create(temp, out _);

        var versionDirectory = VersionRepository.VersionDirectory(temp.Path, "broken");
        Directory.CreateDirectory(versionDirectory);
        File.WriteAllText(Path.Combine(versionDirectory, "broken.json"), "{not json");

        var unused = CreateLibraryFile(temp, "org/example/unused/1.0/unused-1.0.jar");

        Assert.Throws<InvalidDataException>(() => instances.CleanupUnusedLibraries(temp.Path));
        Assert.True(File.Exists(unused));
    }

    private static string CreateLibraryFile(TempDirectory temp, string relativePath)
    {
        var path = Path.Combine(
            GameInstaller.LibrariesDirectory(temp.Path),
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }
}
