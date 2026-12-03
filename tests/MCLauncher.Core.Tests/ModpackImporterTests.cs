using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

// MCBBS 包常同时带 manifest.json，识别顺序错了会被当成 CurseForge
public sealed class ModpackImporterTests
{
    private static ModpackImporter Create(out TestLog log, out HttpDownloader downloader)
    {
        log = new TestLog();
        downloader = new HttpDownloader(log, new FakeHttpHandler("{}"));
        return new ModpackImporter(downloader, new DownloadSourceResolver(log), new ResourceRepository(log), log);
    }

    [Fact]
    public void 识别Modrinth整合包()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.mrpack");
            ZipBuilder.Create(archive,
                ("modrinth.index.json", """
                {"name":"性能整合","versionId":"1.0","dependencies":{"minecraft":"1.20.4","fabric-loader":"0.15.3"},
                 "files":[{"path":"mods/sodium.jar","hashes":{"sha1":"aa"},"downloads":["https://cdn.example.com/sodium.jar"],"fileSize":100}]}
                """),
                ("overrides/config/foo.toml", "x=1"));

            var info = importer.Inspect(archive);

            Assert.Equal(ModpackKind.Modrinth, info.Kind);
            Assert.Equal("性能整合", info.Name);
            Assert.Equal("1.20.4", info.GameVersion);
            Assert.Equal("Fabric 0.15.3", info.Loader);
            Assert.Equal(1, info.FileCount);
        }
    }

    [Fact]
    public void 识别MCBBS整合包()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.zip");
            ZipBuilder.Create(archive,
                ("mcbbs.packmeta", """
                {"name":"MCBBS包","version":"2.0",
                 "addons":[{"files":[{"path":"mods/a.jar","url":"https://example.com/a.jar","size":10},
                                     {"path":"mods/b.jar","size":20}]}],
                 "launchInfo":{"version":"1.12.2","loaderType":"Forge","loaderVersion":"14.23.5.2860"}}
                """),
                ("manifest.json", """{"addons":[]}"""));

            var info = importer.Inspect(archive);

            Assert.Equal(ModpackKind.Mcbbs, info.Kind);
            Assert.Equal("MCBBS包", info.Name);
            Assert.Equal("1.12.2", info.GameVersion);
            Assert.Equal("Forge 14.23.5.2860", info.Loader);
            Assert.Equal(2, info.FileCount);
        }
    }

    [Fact]
    public void 带addons的manifest也识别为MCBBS()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.zip");
            ZipBuilder.Create(archive, ("manifest.json", """{"name":"x","addons":[{"files":[]}]}"""));

            Assert.Equal(ModpackKind.Mcbbs, importer.Inspect(archive).Kind);
        }
    }

    [Fact]
    public void 识别MultiMC整合包()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.zip");
            ZipBuilder.Create(archive,
                ("mmc-pack.json", """
                {"formatVersion":1,"components":[
                  {"uid":"net.minecraft","version":"1.20.4","cachedName":"Minecraft"},
                  {"uid":"net.neoforged","version":"20.4.237","cachedName":"NeoForge"}]}
                """),
                ("minecraft/config/x.toml", "y=2"));

            var info = importer.Inspect(archive);

            Assert.Equal(ModpackKind.Mmc, info.Kind);
            Assert.Equal("1.20.4", info.GameVersion);
            Assert.Contains("NeoForge", info.Loader);
        }
    }

    [Fact]
    public void 识别CurseForge整合包且不再提示需要APIKey()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.zip");
            ZipBuilder.Create(archive, ("manifest.json", """
            {"name":"CF包","version":"1.0","overrides":"overrides",
             "minecraft":{"version":"1.19.2","modLoaders":[{"id":"forge-43.2.0","primary":true}]},
             "files":[{"projectID":238222,"fileID":123456,"required":true}]}
            """));

            var info = importer.Inspect(archive);

            Assert.Equal(ModpackKind.CurseForge, info.Kind);
            Assert.Equal("1.19.2", info.GameVersion);
            Assert.Equal("forge-43.2.0", info.Loader);
            Assert.Equal(1, info.FileCount);
            Assert.Null(info.Note);
        }
    }

    [Fact]
    public void 识别普通压缩包()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("plain.zip");
            ZipBuilder.Create(archive, ("wrapper/.minecraft/config/a.toml", "z=3"), ("wrapper/.minecraft/mods/b.jar", "jar"));

            Assert.Equal(ModpackKind.PlainArchive, importer.Inspect(archive).Kind);
        }
    }

    [Fact]
    public void rar会被明确拒绝()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.rar");
            File.WriteAllText(archive, "not a rar really");

            var info = importer.Inspect(archive);

            Assert.Equal(ModpackKind.Rar, info.Kind);
            Assert.Contains("rar", info.Note, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task 普通压缩包导入会铺开文件()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("plain.zip");
            ZipBuilder.Create(archive, ("mods/a.jar", "jar-a"), ("config/b.toml", "k=v"));

            var instance = temp.File("instance");
            var result = await importer.ImportAsync(new ModpackImportRequest
            {
                ArchivePath = archive,
                GameRoot = temp.Path,
                InstanceDirectory = instance,
                DownloadFiles = false,
            });

            Assert.True(result.Success);
            Assert.True(File.Exists(Path.Combine(instance, "mods", "a.jar")));
            Assert.True(File.Exists(Path.Combine(instance, "config", "b.toml")));
        }
    }

    [Fact]
    public async Task 缺少CurseForge服务凭据时给出可操作提示()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.zip");
            ZipBuilder.Create(archive, ("manifest.json", """{"name":"x","files":[{"projectID":1,"fileID":2}]}"""));

            var result = await importer.ImportAsync(new ModpackImportRequest
            {
                ArchivePath = archive,
                GameRoot = temp.Path,
                InstanceDirectory = temp.File("instance"),
            });

            Assert.False(result.Success);
            Assert.Contains("Modrinth", result.Error);
            Assert.DoesNotContain("API Key", result.Error);
            Assert.DoesNotContain("设置", result.Error);
        }
    }

    [Fact]
    public async Task Modrinth整合包会铺开overrides()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("pack.mrpack");
            ZipBuilder.Create(archive,
                ("modrinth.index.json", """{"name":"n","dependencies":{"minecraft":"1.20.4"},"files":[]}"""),
                ("overrides/config/client.toml", "a=1"),
                ("client-overrides/options.txt", "fov:0.5"));

            var instance = temp.File("instance");
            var result = await importer.ImportAsync(new ModpackImportRequest
            {
                ArchivePath = archive,
                GameRoot = temp.Path,
                InstanceDirectory = instance,
                DownloadFiles = false,
            });

            Assert.True(result.Success);
            Assert.Equal(2, result.Overwritten);
            Assert.True(File.Exists(Path.Combine(instance, "config", "client.toml")));
            Assert.True(File.Exists(Path.Combine(instance, "options.txt")));
        }
    }

    [Fact]
    public async Task Modrinth整合包下载失败会返回失败而不是静默成功()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        using var downloader = new HttpDownloader(log, new FakeHttpHandler("{}", failFirstRequests: 1000));
        var importer = new ModpackImporter(downloader, new DownloadSourceResolver(log), new ResourceRepository(log), log);

        var archive = temp.File("pack.mrpack");
        ZipBuilder.Create(archive,
            ("modrinth.index.json", """
            {"name":"n","dependencies":{"minecraft":"1.20.4"},
             "files":[{"path":"mods/a.jar","downloads":["https://cdn.example.com/a.jar"],"fileSize":100}]}
            """));

        var result = await importer.ImportAsync(new ModpackImportRequest
        {
            ArchivePath = archive,
            GameRoot = temp.Path,
            InstanceDirectory = temp.File("instance"),
            DownloadFiles = true,
        });

        Assert.False(result.Success);
        Assert.Equal(1, result.Failed);
        Assert.NotNull(result.Error);
        Assert.Contains("下载失败", result.Error!);
    }

    // ---- zip-slip 防护（T-02） ----

    [Fact]
    public async Task 普通压缩包越界条目不会写到实例目录之外()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("evil.zip");

            // ZipArchive 允许写入任意条目名；盘符路径用不存在的 Z:，避免防护失效时真的写到系统盘根目录。
            ZipBuilder.Create(archive,
                ("safe.txt", "safe"),
                ("../evil.txt", "evil"),
                ("..\\..\\evil.txt", "evil"),
                ("Z:\\evil.txt", "evil"),
                ("/abs.txt", "abs"));

            var instance = temp.File("instance");
            var result = await importer.ImportAsync(new ModpackImportRequest
            {
                ArchivePath = archive,
                GameRoot = temp.Path,
                InstanceDirectory = instance,
                DownloadFiles = false,
            });

            Assert.True(result.Success);
            Assert.Null(result.Error);

            // 越界条目不能在实例目录之外落盘（压缩包和实例都在 temp 下）
            Assert.False(File.Exists(temp.File("evil.txt")));
            Assert.False(File.Exists(Path.Combine(temp.Path, "..", "evil.txt")));
            Assert.False(File.Exists(Path.Combine(instance, "evil.txt")));

            // 前导 / 会被 TrimStart 归一成相对路径，仍安全地落在实例目录内
            Assert.True(File.Exists(Path.Combine(instance, "safe.txt")));
            Assert.True(File.Exists(Path.Combine(instance, "abs.txt")));

            // 现有语义：越界条目静默跳过，不计入 Overwritten，也不产生 warning/失败
            Assert.Equal(2, result.Overwritten);
            Assert.Empty(result.Warnings);
            Assert.Equal(0, result.Failed);
        }
    }

    [Fact]
    public async Task Modrinth的overrides越界条目不会写到实例目录之外()
    {
        using var temp = new TempDirectory();
        var importer = Create(out _, out var downloader);
        using (downloader)
        {
            var archive = temp.File("evil.mrpack");
            ZipBuilder.Create(archive,
                ("modrinth.index.json", """{"name":"n","dependencies":{"minecraft":"1.20.4"},"files":[]}"""),
                ("overrides/ok.toml", "a=1"),
                ("overrides/../../evil.txt", "evil"),
                ("overrides/Z:\\evil.txt", "evil"));

            var instance = temp.File("instance");
            var result = await importer.ImportAsync(new ModpackImportRequest
            {
                ArchivePath = archive,
                GameRoot = temp.Path,
                InstanceDirectory = instance,
                DownloadFiles = false,
            });

            Assert.True(result.Success);

            // 越界条目不能在实例目录之外落盘
            Assert.False(File.Exists(temp.File("evil.txt")));
            Assert.False(File.Exists(Path.Combine(temp.Path, "..", "evil.txt")));
            Assert.False(File.Exists(Path.Combine(instance, "evil.txt")));

            Assert.True(File.Exists(Path.Combine(instance, "ok.toml")));

            // 现有语义：越界条目静默跳过，只统计真正落盘的文件
            Assert.Equal(1, result.Overwritten);
            Assert.Empty(result.Warnings);
            Assert.Equal(0, result.Failed);
        }
    }

    // ---- 部分失败、重试与服务端专用文件（T-08） ----

    [Fact]
    public async Task Modrinth部分文件下载失败时仍铺开overrides并返回失败()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        var badUrl = "https://cdn.example.com/bad.jar";
        using var handler = new RoutedHttpHandler(new Dictionary<string, Func<int, HttpResponseMessage>>
        {
            ["https://cdn.example.com/a.jar"] = _ => TextResponse("ok"),
            [badUrl] = _ => StatusResponse(HttpStatusCode.NotFound),
            ["https://cdn.example.com/c.jar"] = _ => TextResponse("ok"),
        });
        using var downloader = new HttpDownloader(log, handler);
        var importer = new ModpackImporter(downloader, new DownloadSourceResolver(log), new ResourceRepository(log), log);

        var archive = temp.File("pack.mrpack");
        ZipBuilder.Create(archive,
            ("modrinth.index.json", """
            {"name":"n","dependencies":{"minecraft":"1.20.4"},
             "files":[
               {"path":"mods/a.jar","downloads":["https://cdn.example.com/a.jar"],"fileSize":2},
               {"path":"mods/bad.jar","downloads":["https://cdn.example.com/bad.jar"],"fileSize":2},
               {"path":"mods/c.jar","downloads":["https://cdn.example.com/c.jar"],"fileSize":2}]}
            """),
            ("overrides/config/keep.toml", "a=1"));

        var instance = temp.File("instance");
        var result = await importer.ImportAsync(new ModpackImportRequest
        {
            ArchivePath = archive,
            GameRoot = temp.Path,
            InstanceDirectory = instance,
            DownloadFiles = true,
        });

        Assert.False(result.Success);
        Assert.Equal(2, result.Downloaded);
        Assert.Equal(1, result.Failed);
        Assert.Contains(result.Failures, failure => failure.Name == "mods/bad.jar");
        Assert.Contains("1 个整合包文件下载失败", result.Error!);

        Assert.True(File.Exists(Path.Combine(instance, "mods", "a.jar")));
        Assert.True(File.Exists(Path.Combine(instance, "mods", "c.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mods", "bad.jar")));

        // 下载失败不影响 overrides 铺设
        Assert.True(File.Exists(Path.Combine(instance, "config", "keep.toml")));

        // 404 是永久性客户端错误，不应重试
        Assert.Equal(1, handler.Count(badUrl));
    }

    [Fact]
    public async Task Modrinth下载遇到503会重试并最终成功()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        var url = "https://cdn.example.com/flaky.jar";
        using var handler = new RoutedHttpHandler(new Dictionary<string, Func<int, HttpResponseMessage>>
        {
            [url] = attempt => attempt <= 2
                ? StatusResponse(HttpStatusCode.ServiceUnavailable)
                : TextResponse("ok"),
        });
        using var downloader = new HttpDownloader(log, handler);
        var importer = new ModpackImporter(downloader, new DownloadSourceResolver(log), new ResourceRepository(log), log);

        var archive = temp.File("pack.mrpack");
        ZipBuilder.Create(archive,
            ("modrinth.index.json", """
            {"name":"n","dependencies":{"minecraft":"1.20.4"},
             "files":[{"path":"mods/flaky.jar","downloads":["https://cdn.example.com/flaky.jar"],"fileSize":2}]}
            """));

        var instance = temp.File("instance");
        var result = await importer.ImportAsync(new ModpackImportRequest
        {
            ArchivePath = archive,
            GameRoot = temp.Path,
            InstanceDirectory = instance,
            DownloadFiles = true,
        });

        Assert.True(result.Success);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(0, result.Failed);

        // 前两次 503 重试，第三次成功
        Assert.Equal(3, handler.Count(url));
        Assert.Equal("ok", await File.ReadAllTextAsync(Path.Combine(instance, "mods", "flaky.jar")));
    }

    [Fact]
    public async Task Modrinth服务端专用文件会被跳过且不发请求()
    {
        using var temp = new TempDirectory();
        var log = new TestLog();
        var clientUrl = "https://cdn.example.com/client.jar";
        var serverUrl = "https://cdn.example.com/server.jar";
        using var handler = new RoutedHttpHandler(new Dictionary<string, Func<int, HttpResponseMessage>>
        {
            [clientUrl] = _ => TextResponse("ok"),
            [serverUrl] = _ => TextResponse("should-not-download"),
        });
        using var downloader = new HttpDownloader(log, handler);
        var importer = new ModpackImporter(downloader, new DownloadSourceResolver(log), new ResourceRepository(log), log);

        var archive = temp.File("pack.mrpack");
        ZipBuilder.Create(archive,
            ("modrinth.index.json", """
            {"name":"n","dependencies":{"minecraft":"1.20.4"},
             "files":[
               {"path":"mods/client.jar","downloads":["https://cdn.example.com/client.jar"],"fileSize":2},
               {"path":"mods/server.jar","downloads":["https://cdn.example.com/server.jar"],"fileSize":2,
                "env":{"client":"unsupported"}}]}
            """));

        var instance = temp.File("instance");
        var result = await importer.ImportAsync(new ModpackImportRequest
        {
            ArchivePath = archive,
            GameRoot = temp.Path,
            InstanceDirectory = instance,
            DownloadFiles = true,
        });

        Assert.True(result.Success);
        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Failed);

        Assert.True(File.Exists(Path.Combine(instance, "mods", "client.jar")));
        Assert.False(File.Exists(Path.Combine(instance, "mods", "server.jar")));
        Assert.Equal(0, handler.Count(serverUrl));
    }

    // 按 URL 编排响应并统计每个 URL 的请求次数
    private sealed class RoutedHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<int, HttpResponseMessage>> _routes;
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);

        public RoutedHttpHandler(Dictionary<string, Func<int, HttpResponseMessage>> routes) => _routes = routes;

        public int Count(string url) => _counts.TryGetValue(url, out var count) ? count : 0;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var attempt = _counts.AddOrUpdate(url, 1, (_, current) => current + 1);
            var response = _routes.TryGetValue(url, out var factory)
                ? factory(attempt)
                : StatusResponse(HttpStatusCode.NotFound);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage TextResponse(string content) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(Encoding.UTF8.GetBytes(content)),
    };

    private static HttpResponseMessage StatusResponse(HttpStatusCode status) => new(status)
    {
        ReasonPhrase = "fake",
    };
}
