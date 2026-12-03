using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

public sealed class ResourceDownloadServiceTests
{
    [Fact]
    public async Task 替换下载失败后不留下临时文件且保留原文件()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("x", failFirstRequests: 1000));
        var service = new ResourceDownloadService(downloader, new DownloadSourceResolver(log), log);

        var instance = temp.File("instance");
        var mods = Path.Combine(instance, "mods");
        Directory.CreateDirectory(mods);

        var existing = Path.Combine(mods, "old.jar");
        File.WriteAllText(existing, "old");

        var result = await service.DownloadAsync(
            new ResourceDownloadRequest
            {
                Kind = ResourceKind.Mod,
                File = new ResourceFile
                {
                    FileName = "new.jar",
                    DownloadUrl = "https://cdn.example.com/new.jar",
                    FileLength = 100,
                },
                InstanceDirectory = instance,
                ReplacePath = existing,
                TargetFileName = "new.jar",
            },
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(File.Exists(existing), "替换失败时原文件必须保留");
        Assert.Empty(Directory.GetFiles(mods, "*.download*"));
    }

    [Fact]
    public async Task 替换成功会写入新内容并删除旧文件()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("new-content"));
        var service = new ResourceDownloadService(downloader, new DownloadSourceResolver(log), log);

        var instance = temp.File("instance");
        var mods = Path.Combine(instance, "mods");
        Directory.CreateDirectory(mods);

        var oldFile = Path.Combine(mods, "old.jar");
        File.WriteAllText(oldFile, "old");

        var result = await service.DownloadAsync(
            new ResourceDownloadRequest
            {
                Kind = ResourceKind.Mod,
                File = new ResourceFile
                {
                    FileName = "new.jar",
                    DownloadUrl = "https://cdn.example.com/new.jar",
                },
                InstanceDirectory = instance,
                ReplacePath = oldFile,
                TargetFileName = "new.jar",
            },
            null,
            CancellationToken.None);

        var target = Path.Combine(mods, "new.jar");
        Assert.True(result.Success);
        Assert.Equal(target, result.InstalledPath);
        Assert.Equal("new-content", await File.ReadAllTextAsync(target));
        Assert.False(File.Exists(oldFile), "替换成功后旧文件必须删除");
        Assert.Empty(Directory.GetFiles(mods, "*.download*"));
    }

    [Fact]
    public async Task 旧文件被占用时替换返回失败并提示手动删除()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("new-content"));
        var service = new ResourceDownloadService(downloader, new DownloadSourceResolver(log), log);

        var instance = temp.File("instance");
        var mods = Path.Combine(instance, "mods");
        Directory.CreateDirectory(mods);

        var oldFile = Path.Combine(mods, "old.jar");
        File.WriteAllText(oldFile, "old");

        // FileShare.None 模拟游戏/杀软占用旧文件，Delete 会抛 IOException
        using var holder = new FileStream(oldFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await service.DownloadAsync(
            new ResourceDownloadRequest
            {
                Kind = ResourceKind.Mod,
                File = new ResourceFile
                {
                    FileName = "new.jar",
                    DownloadUrl = "https://cdn.example.com/new.jar",
                },
                InstanceDirectory = instance,
                ReplacePath = oldFile,
                TargetFileName = "new.jar",
            },
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("旧文件无法删除", result.Error!);
        Assert.True(File.Exists(oldFile), "旧文件删不掉时必须保留，等待用户手动清理");
        Assert.True(File.Exists(Path.Combine(mods, "new.jar")), "新文件已经下载完成，只是旧文件残留");
        Assert.Empty(Directory.GetFiles(mods, "*.download*"));
    }

    [Fact]
    public async Task 替换禁用资源时新文件保持disabled后缀()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("new-content"));
        var service = new ResourceDownloadService(downloader, new DownloadSourceResolver(log), log);

        var instance = temp.File("instance");
        var mods = Path.Combine(instance, "mods");
        Directory.CreateDirectory(mods);

        var oldFile = Path.Combine(mods, "old.jar.disabled");
        File.WriteAllText(oldFile, "old");

        var result = await service.DownloadAsync(
            new ResourceDownloadRequest
            {
                Kind = ResourceKind.Mod,
                File = new ResourceFile
                {
                    FileName = "new.jar",
                    DownloadUrl = "https://cdn.example.com/new.jar",
                },
                InstanceDirectory = instance,
                ReplacePath = oldFile,
                TargetFileName = "new.jar",
            },
            null,
            CancellationToken.None);

        var target = Path.Combine(mods, "new.jar.disabled");
        Assert.True(result.Success);
        Assert.Equal(target, result.InstalledPath);
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(Path.Combine(mods, "new.jar")), "替换禁用资源不应自动启用");
        Assert.False(File.Exists(oldFile));
    }

    [Fact]
    public async Task 同文件名替换成功会用新内容覆盖原文件()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("new-content"));
        var service = new ResourceDownloadService(downloader, new DownloadSourceResolver(log), log);

        var instance = temp.File("instance");
        var mods = Path.Combine(instance, "mods");
        Directory.CreateDirectory(mods);

        var original = Path.Combine(mods, "same.jar");
        File.WriteAllText(original, "old");

        var result = await service.DownloadAsync(
            new ResourceDownloadRequest
            {
                Kind = ResourceKind.Mod,
                File = new ResourceFile
                {
                    FileName = "same.jar",
                    DownloadUrl = "https://cdn.example.com/same.jar",
                },
                InstanceDirectory = instance,
                ReplacePath = original,
                TargetFileName = "same.jar",
            },
            null,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("new-content", await File.ReadAllTextAsync(original));
        Assert.Empty(Directory.GetFiles(mods, "*.download*"));
    }

    [Fact]
    public async Task 同文件名替换失败时回滚并保留原文件()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("x", failFirstRequests: 1000));
        var service = new ResourceDownloadService(downloader, new DownloadSourceResolver(log), log);

        var instance = temp.File("instance");
        var mods = Path.Combine(instance, "mods");
        Directory.CreateDirectory(mods);

        var original = Path.Combine(mods, "same.jar");
        File.WriteAllText(original, "old");

        var result = await service.DownloadAsync(
            new ResourceDownloadRequest
            {
                Kind = ResourceKind.Mod,
                File = new ResourceFile
                {
                    FileName = "same.jar",
                    DownloadUrl = "https://cdn.example.com/same.jar",
                },
                InstanceDirectory = instance,
                ReplacePath = original,
                TargetFileName = "same.jar",
            },
            null,
            CancellationToken.None);

        Assert.False(result.Success);

        // 同名替换失败时原文件内容不能变
        Assert.Equal("old", await File.ReadAllTextAsync(original));
        Assert.Empty(Directory.GetFiles(mods, "*.download*"));
    }
}
