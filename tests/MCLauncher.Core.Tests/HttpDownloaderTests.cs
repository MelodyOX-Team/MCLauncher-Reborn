using System.Text;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Network;
using MCLauncher.Core.Tests.Support;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public sealed class HttpDownloaderTests
{
    private const string Url = "https://libraries.minecraft.net/file.bin";
    private const string Content = "hello-minecraft-reborn-downloader-test-content";

    private static IReadOnlyList<DownloadCandidate> Candidates(params string[] urls) =>
        urls.Select(u => new DownloadCandidate(u, "测试源")).ToArray();

    private static FileChecker Checker() =>
        FileChecker.Of(HashUtil.Sha1OfString(Content), Encoding.UTF8.GetByteCount(Content));

    [Fact]
    public async Task 正常下载并通过校验()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("out.bin");
        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker());

        Assert.True(outcome.Success, outcome.Error);
        Assert.False(outcome.Skipped);
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task 已存在且校验通过时跳过下载()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("out.bin");
        File.WriteAllText(target, Content);

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker());

        Assert.True(outcome.Success);
        Assert.True(outcome.Skipped);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task 带part分片时走206断点续传()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("out.bin");
        var bytes = Encoding.UTF8.GetBytes(Content);
        File.WriteAllBytes(target + ".part", bytes[..10]);

        var progress = new List<DownloadProgress>();
        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker(), new InlineProgress<DownloadProgress>(progress.Add));

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.Contains(handler.RangeHeaders, h => h == "bytes=10-");

        // 续传进度从已有的 10 字节起算，不是 0
        Assert.True(progress.Count > 0);
        Assert.Equal(10, progress[0].BytesReceived);
        Assert.Equal(bytes.Length, progress[^1].BytesReceived);
    }

    [Fact]
    public async Task 服务器忽略Range时丢弃分片重下()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, supportsRange: false);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("out.bin");
        File.WriteAllBytes(target + ".part", Encoding.UTF8.GetBytes(Content)[..10]);

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker());

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.True(log.Contains("不支持断点续传"), "应记录服务器不支持断点续传");
    }

    [Fact]
    public async Task 服务器返回416时清掉分片并重下()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(
            Content,
            rangeErrorStatus: System.Net.HttpStatusCode.RequestedRangeNotSatisfiable);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("out.bin");
        File.WriteAllBytes(target + ".part", Encoding.UTF8.GetBytes(Content)[..10]);

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker());

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.Equal(2, outcome.Attempts);
        Assert.True(log.Contains("416"), "应记录 416 并重置分片");
    }

    [Fact]
    public async Task 续传起点不一致时清掉分片并重下()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, contentRangeStart: 5);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("out.bin");
        File.WriteAllBytes(target + ".part", Encoding.UTF8.GetBytes(Content)[..10]);

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker());

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.Equal(2, outcome.Attempts);
        Assert.True(log.Contains("续传起点不一致"), "应记录起点不一致");
    }

    [Fact]
    public async Task 哈希不符时判失败并清掉残留文件()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("out.bin");
        var wrong = FileChecker.Of(new string('a', 40), Encoding.UTF8.GetByteCount(Content));

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, wrong);

        Assert.False(outcome.Success);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task 同一候选失败后会重试()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, failFirstRequests: 2);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("out.bin");
        var outcome = await downloader.DownloadAsync(Candidates(Url), target, Checker());

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(3, outcome.Attempts);
        Assert.Equal(3, handler.RequestCount);
    }

    [Fact]
    public async Task 前置候选全挂时切换到后面的候选()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, failFirstRequests: 3);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("out.bin");
        var outcome = await downloader.DownloadAsync(
            Candidates("https://libraries.minecraft.net/bad.bin", "https://libraries.minecraft.net/good.bin"),
            target,
            Checker());

        Assert.True(outcome.Success, outcome.Error);
        Assert.False(log.Contains("所有候选"), "不应该直接放弃");
    }

    [Fact]
    public async Task 所有候选都失败时返回失败()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, failFirstRequests: 1000);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("out.bin");
        var outcome = await downloader.DownloadAsync(
            Candidates("https://libraries.minecraft.net/a.bin", "https://libraries.minecraft.net/b.bin"),
            target,
            Checker());

        Assert.False(outcome.Success);
        Assert.Equal(6, outcome.Attempts);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task 获取文本走候选列表()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var text = await downloader.GetStringAsync(Candidates(Url));
        Assert.Equal(Content, text);
    }

    [Fact]
    public async Task 批量下载汇总进度()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content);
        using var downloader = new HttpDownloader(new TestLog(), handler);
        var batch = new DownloadBatch(downloader, new TestLog());

        var requests = Enumerable.Range(0, 4).Select(i => new DownloadRequest
        {
            Name = $"file{i}.bin",
            Candidates = Candidates(Url),
            TargetPath = temp.File($"file{i}.bin"),
            Checker = Checker(),
        }).ToList();

        // 并发上报最后一条不一定完整，只认已完成数等于总数的快照
        DownloadBatchProgress? finished = null;
        var result = await batch.RunAsync(
            requests,
            maxParallel: 4,
            new InlineProgress<DownloadBatchProgress>(p =>
            {
                if (p.Completed == p.Total)
                {
                    finished = p;
                }
            }));

        Assert.True(result.Success);
        Assert.Equal(4, result.Completed);
        Assert.Equal(0, result.Failed);
        Assert.NotNull(finished);
        Assert.Equal(4, finished!.Total);
        Assert.Equal(4, finished.Completed);
        Assert.Equal(Encoding.UTF8.GetByteCount(Content) * 4, finished.DownloadedBytes);
    }

    [Fact]
    public async Task 空闲连接会把同一个文件切成多段下载()
    {
        using var temp = new TempDirectory();
        var content = new string('x', 3 * 1024 * 1024);
        var handler = new FakeHttpHandler(content);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("segmented.bin");
        var checker = FileChecker.Of(HashUtil.Sha1OfString(content), Encoding.UTF8.GetByteCount(content));

        var outcome = await downloader.DownloadAsync(
            Candidates(Url), target, checker, maxConnections: 4);

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(content, File.ReadAllText(target));
        Assert.False(File.Exists(target + ".part"));

        // 1 次探测 + 3 个分片请求
        Assert.True(
            handler.RangeHeaders.Count(header => header is not null) >= 4,
            "应该发出探测和多个分片 Range 请求");
        Assert.Contains(handler.RangeHeaders, header => header == "bytes=0-0");
    }

    [Fact]
    public async Task 文件数少于线程数时优先把空闲线程分给最大的文件()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, failFirstRequests: 10000);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);
        var batch = new DownloadBatch(downloader, log);

        var requests = new[]
        {
            new DownloadRequest
            {
                Name = "small.bin",
                Candidates = Candidates(Url),
                TargetPath = temp.File("small.bin"),
                Checker = FileChecker.OfSize(10),
            },
            new DownloadRequest
            {
                Name = "large.bin",
                Candidates = Candidates(Url),
                TargetPath = temp.File("large.bin"),
                Checker = FileChecker.OfSize(100 * 1024 * 1024),
            },
        };

        await batch.RunAsync(requests, maxParallel: 4);

        Assert.True(log.Contains("large.bin×3"), "最大的文件应分到更多连接");
    }

    [Fact]
    public async Task 批量下载中可选文件失败不算整批失败()
    {
        using var temp = new TempDirectory();
        var handler = new FakeHttpHandler(Content, failFirstRequests: 1000);
        using var downloader = new HttpDownloader(new TestLog(), handler);
        var batch = new DownloadBatch(downloader, new TestLog());

        var requests = new List<DownloadRequest>
        {
            new()
            {
                Name = "opt.bin",
                Candidates = Candidates(Url),
                TargetPath = temp.File("opt.bin"),
                Checker = Checker(),
                Optional = true,
            },
        };

        var result = await batch.RunAsync(requests);
        Assert.True(result.Success);
        Assert.Equal(1, result.Skipped);
    }
}
