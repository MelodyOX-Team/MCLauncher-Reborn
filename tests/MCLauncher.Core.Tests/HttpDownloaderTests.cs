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

    // 位置相关内容：第 i 字节 = (byte)(i % 251)。分片边界错位、重复写、越界写都会反映到最终字节里。
    private static byte[] PositionContent(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 251);
        }

        return data;
    }

    private static FileChecker CheckerOf(byte[] data) =>
        FileChecker.Of(HashUtil.Sha1OfBytes(data), data.Length);

    private static void AssertBytesEqual(byte[] expected, string path)
    {
        var actual = File.ReadAllBytes(path);
        Assert.True(actual.AsSpan().SequenceEqual(expected), "下载内容与期望逐字节不一致");
    }

    // 只取真正的数据分片请求，排除 bytes=0-0 的探测请求
    private static List<FakeHttpHandler.RangeRequestRecord> SegmentRecords(FakeHttpHandler handler) =>
        handler.RangeRecords
            .Where(r => r.From is not null && r.To is not null && !(r.From == 0 && r.To == 0))
            .ToList();

    // 严格铺满：分片互不重叠、无缺口，且完整覆盖 [0, total)
    private static void AssertTiles(IReadOnlyList<FakeHttpHandler.RangeRequestRecord> records, long total)
    {
        Assert.NotEmpty(records);

        long next = 0;
        foreach (var record in records.OrderBy(r => r.From!.Value))
        {
            Assert.Equal(next, record.From!.Value);
            next = record.To!.Value + 1;
        }

        Assert.Equal(total, next);
    }

    // 允许重试重复请求已回滚区间，只要求最终并集完整覆盖整个文件
    private static void AssertCovers(IReadOnlyList<FakeHttpHandler.RangeRequestRecord> records, long total)
    {
        Assert.NotEmpty(records);

        long covered = -1;
        foreach (var record in records.OrderBy(r => r.From!.Value))
        {
            Assert.True(record.From!.Value <= covered + 1, $"范围 {record.From}-{record.To} 之前存在缺口");
            covered = Math.Max(covered, record.To!.Value);
        }

        Assert.Equal(total - 1, covered);
    }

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
    public async Task 只有大小约束时416不会把空洞分片当成完整文件()
    {
        using var temp = new TempDirectory();
        var data = Encoding.UTF8.GetBytes(Content);
        var handler = new FakeHttpHandler(
            Content,
            rangeErrorStatus: System.Net.HttpStatusCode.RequestedRangeNotSatisfiable);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("out.bin");

        // 长度正确但内容全零：模拟分片预分配后进程被杀留下的空洞。
        File.WriteAllBytes(target + ".part", new byte[data.Length]);

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, FileChecker.OfSize(data.Length));

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal(Content, File.ReadAllText(target));
        Assert.Equal(2, outcome.Attempts);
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
    public async Task 分片下载严格按Range切片且区间不重叠覆盖全文件()
    {
        using var temp = new TempDirectory();
        const int total = 3 * 1024 * 1024 + 12347;
        var data = PositionContent(total);
        var handler = new FakeHttpHandler(data);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("segmented-strict.bin");
        var outcome = await downloader.DownloadAsync(
            Candidates(Url), target, CheckerOf(data), maxConnections: 4);

        Assert.True(outcome.Success, outcome.Error);
        Assert.False(File.Exists(target + ".part"));
        AssertBytesEqual(data, target);

        // 3 MiB 以上按 1 MiB 一段切成 4 段，成功路径不应出现重试
        var segments = SegmentRecords(handler);
        Assert.Equal(4, segments.Count);
        AssertTiles(segments, total);
    }

    [Fact]
    public async Task 分片首个请求返回503后重试仍下载完整()
    {
        using var temp = new TempDirectory();
        const int total = 2 * 1024 * 1024 + 5001;
        var data = PositionContent(total);
        var handler = new FakeHttpHandler(data, failFirstSegmentRequests: 1);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("segmented-retry.bin");
        var outcome = await downloader.DownloadAsync(
            Candidates(Url), target, CheckerOf(data), maxConnections: 3);

        Assert.True(outcome.Success, outcome.Error);
        Assert.False(File.Exists(target + ".part"));
        AssertBytesEqual(data, target);

        // 一个分片先吃到 503，再重试成功
        Assert.Equal(1, handler.ServiceUnavailableCount);
        var segments = SegmentRecords(handler);
        Assert.Equal(4, segments.Count); // 3 个分片 + 1 次重试请求
        AssertCovers(segments, total);
    }

    [Fact]
    public async Task 分片请求被服务器忽略Range时回退单连接下载()
    {
        using var temp = new TempDirectory();
        const int total = 3 * 1024 * 1024 + 12347;
        var data = PositionContent(total);
        // 探测返回 206，但真正的分片请求被当成全量 200，触发 RangeUnsupportedException 回退
        var handler = new FakeHttpHandler(data, ignoreRangeAfterProbe: true);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("segmented-fallback.bin");
        var outcome = await downloader.DownloadAsync(
            Candidates(Url), target, CheckerOf(data), maxConnections: 4);

        Assert.True(outcome.Success, outcome.Error);
        Assert.False(File.Exists(target + ".part"));
        AssertBytesEqual(data, target);
        Assert.True(log.Contains("改用单连接"), "分片被忽略 Range 后应回退单连接下载");
    }

    [Fact]
    public async Task 正文被截断时判失败并清理残留分片()
    {
        using var temp = new TempDirectory();
        var data = PositionContent(256 * 1024);
        // 声明完整 Content-Length，但正文只写一半
        var handler = new FakeHttpHandler(data, shortBodyLength: data.Length / 2);
        using var downloader = new HttpDownloader(new TestLog(), handler);

        var target = temp.File("truncated.bin");
        var outcome = await downloader.DownloadAsync(Candidates(Url), target, CheckerOf(data));

        Assert.False(outcome.Success);
        Assert.Contains("下载不完整", outcome.Error);
        Assert.Equal(3, outcome.Attempts);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task 远端长度与期望不符时清掉分片并最终失败()
    {
        using var temp = new TempDirectory();
        var data = PositionContent(1024);
        // 上报的总长度比真实内容多 100，模拟远端长度不符
        var handler = new FakeHttpHandler(data, reportedTotal: data.Length + 100);
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, handler);

        var target = temp.File("length-mismatch.bin");
        File.WriteAllBytes(target + ".part", data[..10]);

        var outcome = await downloader.DownloadAsync(Candidates(Url), target, CheckerOf(data));

        Assert.False(outcome.Success);
        Assert.True(log.Contains("远端文件长度与期望不符"), "应命中续传远端长度不符分支");
        Assert.Contains(handler.RangeHeaders, h => h == "bytes=10-");
        Assert.Equal(3, outcome.Attempts);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));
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
