using System.Net;
using System.Text;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Services.Auth;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

public sealed class MicrosoftAuthTests
{
    // 账号服务依赖临时配置目录和下载器，统一交给可释放上下文清理，避免临时目录泄漏
    private sealed class AuthContext : IDisposable
    {
        public required MicrosoftAuthService Service { get; init; }

        public required HttpDownloader Downloader { get; init; }

        public required HttpMessageHandler Handler { get; init; }

        public required IDisposable Temp { get; init; }

        public void Dispose()
        {
            Downloader.Dispose();
            Temp.Dispose();
        }
    }

    private static AuthContext CreateService(string? clientId = null)
    {
        var log = new TestLog();
        var temp = new TempDirectory();
        var store = new JsonConfigStore(temp.Path, log);
        var config = new ConfigService(store, log, includeBuiltInSecrets: false);
        config.Load();

        if (clientId is not null)
        {
            config.Settings.MsClientId = clientId;
        }

        var handler = new FakeHttpHandler("{}");
        var downloader = new HttpDownloader(log, handler);
        return new AuthContext
        {
            Service = new MicrosoftAuthService(downloader, config, log),
            Downloader = downloader,
            Handler = handler,
            Temp = temp,
        };
    }

    [Fact]
    public void 未配置客户端ID时给出引导而不是崩溃()
    {
        // 环境变量也是客户端 ID 的正式来源，临时清空并在结束后还原，避免受本机/CI 环境干扰
        var previous = Environment.GetEnvironmentVariable("MCLR_MS_CLIENT_ID");
        try
        {
            Environment.SetEnvironmentVariable("MCLR_MS_CLIENT_ID", null);

            using var ctx = CreateService();

            Assert.False(ctx.Service.IsConfigured);

            var exception = Assert.Throws<MsAuthException>(() =>
                ctx.Service.LoginWithDeviceCodeAsync(null).GetAwaiter().GetResult());

            Assert.Equal(MsAuthFailure.NotConfigured, exception.Failure);
            Assert.Contains("客户端 ID", exception.ToUserMessage());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCLR_MS_CLIENT_ID", previous);
        }
    }

    [Fact]
    public void 登录说明只描述设备码流程不要求用户配置()
    {
        using var ctx = CreateService("cid");

        var text = ctx.Service.DescribeSetup();
        Assert.Contains("浏览器", text);
        Assert.Contains("一次性验证码", text);
        Assert.DoesNotContain("Azure", text);
        Assert.DoesNotContain("客户端 ID", text);
    }

    [Fact]
    public void 错误码映射成人话()
    {
        Assert.Contains("封禁", new MsAuthException(MsAuthFailure.AccountBanned, "").ToUserMessage());
        Assert.Contains("xbox.com", new MsAuthException(MsAuthFailure.NoXboxAccount, "").ToUserMessage());
        Assert.Contains("地区", new MsAuthException(MsAuthFailure.RegionBlocked, "").ToUserMessage());
        Assert.Contains("家庭组", new MsAuthException(MsAuthFailure.ChildAccount, "").ToUserMessage());
        Assert.Contains("没有购买", new MsAuthException(MsAuthFailure.NoGameOwnership, "").ToUserMessage());
        Assert.Contains("重新登录", new MsAuthException(MsAuthFailure.MustSignInAgain, "").ToUserMessage());
        Assert.Contains("稍后", new MsAuthException(MsAuthFailure.RateLimited, "").ToUserMessage());
    }

    // 未授权时令牌端点回 400 + authorization_pending，这不是失败，要继续轮询
    [Fact]
    public async Task 设备码流程在授权前会持续轮询并最终登录成功()
    {
        var log = new TestLog();
        using var temp = new TempDirectory();
        var store = new JsonConfigStore(temp.Path, log);
        var config = new ConfigService(store, log);
        config.Load();
        config.Settings.MsClientId = "client-123";

        var handler = new SequencedHttpHandler(
            (HttpStatusCode.OK, """
            {"device_code":"dev-code","user_code":"ABCD-EFGH",
             "verification_uri":"https://www.microsoft.com/link","expires_in":60,"interval":1,
             "message":"请在浏览器中输入代码"}
            """),
            (HttpStatusCode.BadRequest, """{"error":"authorization_pending"}"""),
            (HttpStatusCode.OK, """{"access_token":"msa-token","refresh_token":"refresh-1","expires_in":3600}"""),
            (HttpStatusCode.OK, """{"Token":"xbl-token","DisplayClaims":{"xui":[{"uhs":"user-hash"}]}}"""),
            (HttpStatusCode.OK, """{"Token":"xsts-token","DisplayClaims":{"xui":[{"uhs":"user-hash"}]}}"""),
            (HttpStatusCode.OK, """{"Token":"xsts-token","DisplayClaims":{"xui":[{"uhs":"user-hash","gtg":"SteveGamer"}]}}"""),
            (HttpStatusCode.OK, """{"access_token":"mc-token","expires_in":86400}"""),
            (HttpStatusCode.OK, """{"items":[{"name":"product_minecraft"}]}"""),
            (HttpStatusCode.OK, """{"id":"5627dd98e6be3c21b8a8e92344183641","name":"Steve"}"""));

        using var downloader = new HttpDownloader(log, handler);
        var service = new MicrosoftAuthService(downloader, config, log);

        MsDeviceCodePrompt? shown = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var account = await service.LoginWithDeviceCodeAsync(
            new InlineProgress<MsDeviceCodePrompt>(p => shown = p),
            null,
            cts.Token);

        Assert.NotNull(shown);
        Assert.Equal("ABCD-EFGH", shown!.UserCode);
        Assert.Equal("https://www.microsoft.com/link", shown.VerificationUri);
        Assert.Equal("https://www.microsoft.com/link", shown.LinkUri);
        Assert.DoesNotContain("otc=", shown.LinkUri);

        Assert.Equal(AccountKind.Microsoft, account.Kind);
        Assert.Equal("Steve", account.Name);
        Assert.Equal("5627dd98e6be3c21b8a8e92344183641", account.Uuid);
        Assert.Equal("user-hash", account.Xuid);
        Assert.Equal("SteveGamer", account.XboxName);
        Assert.Equal("refresh-1", account.RefreshToken);

        var pollBody = handler.Bodies.FirstOrDefault(b => b.Contains("device_code", StringComparison.Ordinal));
        Assert.NotNull(pollBody);
        Assert.Contains("urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code", pollBody);

        Assert.Contains(handler.Bodies, b => b.Contains("http://xboxlive.com", StringComparison.Ordinal));
    }

    // RFC 8628 的完整验证地址要直接用，不能自己再拼
    [Fact]
    public async Task 服务端给出完整验证地址时优先使用()
    {
        const string deviceJson = """
        {"device_code":"d","user_code":"ABC",
         "verification_uri":"https://microsoft.com/devicelogin",
         "verification_uri_complete":"https://microsoft.com/devicelogin?code=ABC",
         "expires_in":30,"interval":1}
        """;

        using var ctx = CreateWithHandler(
            (HttpStatusCode.OK, deviceJson),
            (HttpStatusCode.BadRequest, """{"error":"expired_token"}"""));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        MsDeviceCodePrompt? shown = null;

        await Assert.ThrowsAsync<MsAuthException>(() => ctx.Service.LoginWithDeviceCodeAsync(
            new InlineProgress<MsDeviceCodePrompt>(p => shown = p),
            null,
            cts.Token));

        Assert.NotNull(shown);
        Assert.Equal("https://microsoft.com/devicelogin?code=ABC", shown!.LinkUri);
    }

    private const string DeviceCodeJson = """
    {"device_code":"dev","user_code":"CODE-1","verification_uri":"https://microsoft.com/devicelogin",
     "expires_in":120,"interval":1}
    """;

    private const string MsaTokenJson = """{"access_token":"msa","refresh_token":"rt","expires_in":3600,"scope":"XboxLive.signin offline_access"}""";

    // 只拿到别的 scope 时要直接点明缺 XboxLive.signin，别让人去怀疑客户端 ID
    [Fact]
    public async Task 未授予XboxLive签名权限时直接点明原因()
    {
        using var ctx = CreateWithHandler(
            (HttpStatusCode.OK, DeviceCodeJson),
            (HttpStatusCode.OK, """{"access_token":"msa","expires_in":3600,"scope":"openid profile offline_access"}"""));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<MsAuthException>(() =>
            ctx.Service.LoginWithDeviceCodeAsync(null, null, cts.Token));

        Assert.Contains("XboxLive.signin", ex.Message);
        Assert.Contains("API 权限", ex.Message);
    }

    // Mojang 对未进允许清单的应用回 403 Invalid app registration，需要单独识别
    [Fact]
    public async Task Mojang拒绝未获许可的应用注册时给出白名单审核指引()
    {
        const string XboxTokenJson = """{"Token":"xbl","DisplayClaims":{"xui":[{"uhs":"user-hash"}]}}""";
        const string XboxProfileTokenJson =
            """{"Token":"xsts","DisplayClaims":{"xui":[{"uhs":"user-hash","gtg":"Steve"}]}}""";

        using var ctx = CreateWithHandler(
            (HttpStatusCode.OK, DeviceCodeJson),
            (HttpStatusCode.OK, MsaTokenJson),
            (HttpStatusCode.OK, XboxTokenJson),
            (HttpStatusCode.OK, XboxTokenJson),
            (HttpStatusCode.OK, XboxProfileTokenJson),
            (HttpStatusCode.Forbidden,
                """{"path":"/authentication/login_with_xbox","errorMessage":"Invalid app registration, see https://aka.ms/AppRegInfo for more information"}"""));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<MsAuthException>(() =>
            ctx.Service.LoginWithDeviceCodeAsync(null, null, cts.Token));

        Assert.Equal(MsAuthFailure.AppNotApproved, ex.Failure);

        // 403 必须真正落在 login_with_xbox 请求上，而不是被玩家代号请求消耗、靠响应复用碰巧通过
        var handler = Assert.IsType<SequencedHttpHandler>(ctx.Handler);
        Assert.Equal(MsAuthEndpoints.MinecraftLoginUrl, handler.Urls[^1]);

        var message = ex.ToUserMessage();
        Assert.Contains("mce-reviewappid", message);
        Assert.Contains("允许清单", message);
        Assert.Contains("历史保留", message);
    }

    private static AuthContext CreateWithHandler(params (HttpStatusCode, string)[] responses)
    {
        var log = new TestLog();
        var temp = new TempDirectory();
        var store = new JsonConfigStore(temp.Path, log);
        var config = new ConfigService(store, log);
        config.Load();
        config.Settings.MsClientId = "client-123";

        var handler = new SequencedHttpHandler(responses);
        var downloader = new HttpDownloader(log, handler);
        return new AuthContext
        {
            Service = new MicrosoftAuthService(downloader, config, log),
            Downloader = downloader,
            Handler = handler,
            Temp = temp,
        };
    }

    // XErr 曾被当通用 HTTP 失败，把"没有 Xbox 档案"糊成"微软拒绝请求"
    [Fact]
    public async Task XboxLive的XErr被映射成具体原因()
    {
        using var ctx = CreateWithHandler(
            (HttpStatusCode.OK, DeviceCodeJson),
            (HttpStatusCode.OK, MsaTokenJson),
            (HttpStatusCode.Unauthorized, """{"Identity":"0","XErr":2148916233,"Message":"无 Xbox 档案"}"""),
            (HttpStatusCode.Unauthorized, """{"Identity":"0","XErr":2148916233,"Message":"无 Xbox 档案"}"""));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<MsAuthException>(() =>
            ctx.Service.LoginWithDeviceCodeAsync(null, null, cts.Token));

        Assert.Equal(MsAuthFailure.NoXboxAccount, ex.Failure);
        Assert.Contains("xbox.com", ex.ToUserMessage());
    }

    [Fact]
    public async Task 通用401的报错带上接口与服务端原话()
    {
        // XBL 认证在 d= 失败后会用 t= 重试一次，两次 401 都返回同一个业务错误
        using var ctx = CreateWithHandler(
            (HttpStatusCode.OK, DeviceCodeJson),
            (HttpStatusCode.OK, MsaTokenJson),
            (HttpStatusCode.Unauthorized, """{"error":"invalid_token","error_description":"ticket rejected"}"""),
            (HttpStatusCode.Unauthorized, """{"error":"invalid_token","error_description":"ticket rejected"}"""));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<MsAuthException>(() =>
            ctx.Service.LoginWithDeviceCodeAsync(null, null, cts.Token));

        Assert.Contains("user.auth.xboxlive.com", ex.Message);
        Assert.Contains("invalid_token", ex.Message);
        Assert.Contains("401", ex.Message);

        // d= 失败后必须真的用 t= 重试一次，否则重试回归会被静默放过
        var handler = Assert.IsType<SequencedHttpHandler>(ctx.Handler);
        const string XboxLiveAuthUrl = "https://user.auth.xboxlive.com/user/authenticate";
        Assert.Equal(2, handler.Urls.Count(url => url == XboxLiveAuthUrl));

        var xblBodies = handler.Bodies
            .Where(body => body.Contains("user.auth.xboxlive.com", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, xblBodies.Count);
        Assert.Contains(xblBodies, body => body.Contains("d=", StringComparison.Ordinal));
        Assert.Contains(xblBodies, body => body.Contains("t=", StringComparison.Ordinal));
        Assert.Equal(0, handler.Remaining);
    }

    private sealed class SequencedHttpHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses;

        public SequencedHttpHandler(params (HttpStatusCode Status, string Body)[] responses) =>
            _responses = new Queue<(HttpStatusCode, string)>(responses);

        public List<string> Bodies { get; } = new();

        // 按请求顺序记录地址，用来确认响应确实落在预期接口上
        public List<string> Urls { get; } = new();

        // 剩余响应数，用来确认响应序列全部被消费
        public int Remaining => _responses.Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri?.ToString() ?? string.Empty);

            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            }

            // 严格按队列消费：耗尽时直接失败并报出请求地址，避免 Peek 复用掩盖响应序列错位
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException(
                    $"假处理器响应已耗尽，收到意料之外的请求：{request.RequestUri}；已请求：{string.Join("、", Urls)}");
            }

            var response = _responses.Dequeue();

            return new HttpResponseMessage(response.Status)
            {
                RequestMessage = request,
                Content = new StringContent(response.Body, Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public void 微软账号的类型与协议字段()
    {
        var account = new Account
        {
            Kind = AccountKind.Microsoft,
            Name = "Steve",
            Uuid = "5627dd98e6be3c21b8a8e92344183641",
            Xuid = "123",
            ClientId = "cid",
            ExpiresAt = DateTimeOffset.Now.AddHours(1),
        };

        Assert.Equal("msa", account.UserType);
        Assert.False(account.IsExpired(TimeSpan.FromMinutes(5)));
    }
}
