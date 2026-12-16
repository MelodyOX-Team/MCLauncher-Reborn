using System.Text.Json;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Services.Auth;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

public sealed class SecurityHardeningTests
{
    [WindowsFact]
    public void 账号令牌落盘会加密且可还原()
    {
        var account = new Account
        {
            Kind = AccountKind.Microsoft,
            Name = "Steve",
            Uuid = "u",
            AccessToken = "plain-access-token",
            RefreshToken = "plain-refresh-token",
            ClientToken = "plain-client-token",
        };

        var json = JsonSerializer.Serialize(account);

        Assert.DoesNotContain("plain-access-token", json);
        Assert.DoesNotContain("plain-refresh-token", json);
        Assert.DoesNotContain("plain-client-token", json);
        Assert.Contains("enc:v1:", json);

        var round = JsonSerializer.Deserialize<Account>(json)!;
        Assert.Equal("plain-access-token", round.AccessToken);
        Assert.Equal("plain-refresh-token", round.RefreshToken);
        Assert.Equal("plain-client-token", round.ClientToken);
    }

    [Fact]
    public void 旧版明文令牌仍可读取()
    {
        const string json = """
        {"Kind":0,"Name":"P","Uuid":"u","AccessToken":"legacy-token"}
        """;

        var account = JsonSerializer.Deserialize<Account>(json)!;

        Assert.Equal("legacy-token", account.AccessToken);
    }

    [Theory]
    [InlineData("https://example.com/api", true)]
    [InlineData("http://localhost:8080/api", true)]
    [InlineData("http://127.0.0.1/api", true)]
    [InlineData("http://example.com/api", false)]
    [InlineData("ftp://example.com", false)]
    [InlineData("not a url", false)]
    public void 认证服务器地址必须安全(string url, bool expected)
    {
        Assert.Equal(expected, AuthlibAuthService.IsSecureServerUrl(url, out _));
    }

    [Fact]
    public void 依赖库路径越界会被拒绝()
    {
        var root = Path.Combine(Path.GetTempPath(), "mclr-libs-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<InvalidDataException>(() => GameInstaller.LibraryFilePath(root, "../../evil.jar"));
        Assert.Throws<InvalidDataException>(() => GameInstaller.LibraryFilePath(root, "com/../../../evil.jar"));

        var normal = GameInstaller.LibraryFilePath(root, "com/example/a.jar");
        Assert.StartsWith(
            Path.GetFullPath(Path.Combine(root, "libraries")),
            normal,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task 非本机的HTTP认证服务器会被拒绝()
    {
        var log = new TestLog();
        var handler = new FakeHttpHandler("{}");
        using var downloader = new HttpDownloader(log, handler);
        var service = new AuthlibAuthService(downloader, log);

        var exception = await Assert.ThrowsAsync<AuthlibAuthException>(
            () => service.FetchMetadataAsync("http://example.com/api"));

        // 必须是地址安全检查拦下，而不是请求发出后解析失败碰巧抛同类异常
        Assert.Contains("https", exception.Message);
        Assert.Equal(0, handler.RequestCount);
    }
}
