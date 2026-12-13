using System.Net;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

[Trait("Category", "Live")]
public sealed class VersionManifestLiveTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(4);

    [Fact]
    public async Task 真实版本JSON能完整解析()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log);
        var resolver = new DownloadSourceResolver(log)
        {
            VersionListSource = DownloadSourcePreference.Official,
            FileSource = DownloadSourcePreference.Official,
        };
        var service = new VersionManifestService(downloader, resolver, log, temp.Path);
        using var cts = new CancellationTokenSource(Timeout);

        var manifest = await service.GetAsync(ct: cts.Token);
        Assert.NotEmpty(manifest.Versions);

        var entry = await service.FindAsync(manifest.Latest.Release!, cts.Token);
        Assert.NotNull(entry);

        var version = await service.GetVersionJsonAsync(entry!, cts.Token);

        Assert.Equal(entry!.Id, version.Id);
        Assert.False(string.IsNullOrWhiteSpace(version.MainClass), "mainClass 不应为空");
        Assert.NotNull(version.AssetIndex);
        Assert.False(string.IsNullOrWhiteSpace(version.AssetIndex!.Url), "assetIndex.url 不应为空");
        Assert.NotNull(version.Downloads?.Client);
        Assert.False(string.IsNullOrWhiteSpace(version.Downloads!.Client!.Url), "downloads.client.url 不应为空");
        Assert.True(version.RequiredJavaMajor >= 8, "javaVersion.majorVersion 应 ≥ 8");
        Assert.NotEmpty(version.Libraries!);

        var pathless = version.Libraries!
            .Where(l => l.Applies() && !l.IsNativeLibrary)
            .Where(l => l.ArtifactPath() is null)
            .Select(l => l.Name)
            .ToList();
        Assert.True(pathless.Count == 0, "以下库无法解析坐标：" + string.Join("；", pathless));

        Assert.NotNull(version.Arguments);
        Assert.False(version.UsesLegacyArguments);
    }

    [Fact]
    public async Task 清单缓存落盘后二次读取不再请求网络()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log);
        var resolver = new DownloadSourceResolver(log)
        {
            VersionListSource = DownloadSourcePreference.Official,
            FileSource = DownloadSourcePreference.Official,
        };
        using var cts = new CancellationTokenSource(Timeout);

        var first = new VersionManifestService(downloader, resolver, log, temp.Path);
        var manifest = await first.GetAsync(ct: cts.Token);
        Assert.True(File.Exists(Path.Combine(temp.Path, "version_manifest_v2.json")));

        // 第二次换成计数桩：只要还发请求就会被记下来（返回 500 也会让用例失败）。
        var counter = new CountingHttpHandler();
        using var offlineDownloader = new HttpDownloader(log, counter);
        var second = new VersionManifestService(offlineDownloader, resolver, log, temp.Path);
        var cached = await second.GetAsync(ct: cts.Token);

        Assert.Equal(0, counter.Requests);
        Assert.Equal(manifest.Versions.Count, cached.Versions.Count);
    }

    private sealed class CountingHttpHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                RequestMessage = request,
            });
        }
    }

    [Fact]
    public async Task 清单里找得到指定版本且带sha1()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log);
        var resolver = new DownloadSourceResolver(log)
        {
            VersionListSource = DownloadSourcePreference.Official,
            FileSource = DownloadSourcePreference.Official,
        };
        var service = new VersionManifestService(downloader, resolver, log, temp.Path);
        using var cts = new CancellationTokenSource(Timeout);

        var entry = await service.FindAsync("1.20.4", cts.Token);

        Assert.NotNull(entry);
        Assert.Equal("release", entry!.Type);
        Assert.False(string.IsNullOrWhiteSpace(entry.Sha1));
        Assert.StartsWith("https://piston-meta.mojang.com/", entry.Url);
    }

    [Fact]
    public async Task 不存在的版本返回空()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log);
        var resolver = new DownloadSourceResolver(log)
        {
            VersionListSource = DownloadSourcePreference.Official,
            FileSource = DownloadSourcePreference.Official,
        };
        var service = new VersionManifestService(downloader, resolver, log, temp.Path);
        using var cts = new CancellationTokenSource(Timeout);

        var entry = await service.FindAsync("99.99.99-not-a-version", cts.Token);
        Assert.Null(entry);
    }
}
