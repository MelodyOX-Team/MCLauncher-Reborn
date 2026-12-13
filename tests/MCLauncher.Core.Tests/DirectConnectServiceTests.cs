using System.Net;
using System.Net.Sockets;
using MCLauncher.Core.Connect;
using MCLauncher.Core.Tests.Support;

namespace MCLauncher.Core.Tests;

public sealed class DirectConnectServiceTests
{
    private static DirectConnectService Create(out TestLog log, StubFirewall? firewall = null)
    {
        log = new TestLog();
        return new DirectConnectService(log, firewall ?? new StubFirewall());
    }

    private sealed class StubFirewall : IFirewallService
    {
        public int Calls { get; private set; }

        public Task<FirewallRuleResult> EnsureDirectConnectRuleAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new FirewallRuleResult { Reused = true });
        }

        public Task<FirewallRemovalResult> RemoveDirectConnectRuleAsync(CancellationToken ct = default)
            => Task.FromResult(new FirewallRemovalResult { Removed = true });
    }

    [Fact]
    public async Task 没有游戏日志时不返回端口()
    {
        using var temp = new TempDirectory();
        using var service = Create(out _);

        Assert.Null(await service.DetectLanPortAsync(temp.Path));
    }

    [Fact]
    public async Task 从latest_log读取局域网端口()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "logs"));
        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "logs", "latest.log"),
            "[12:34:56] [Server thread/INFO]: Started serving on 61234\n");

        using var service = Create(out _);
        Assert.Equal(61234, await service.DetectLanPortAsync(temp.Path));
    }

    [Fact]
    public async Task 端口未开放时拒绝开房()
    {
        using var temp = new TempDirectory();
        var firewall = new StubFirewall();
        using var service = Create(out _, firewall);

        var request = new DirectHostRequest
        {
            InstanceId = "1.21.1",
            InstanceName = "测试实例",
            InstanceDirectory = temp.Path,
            MinecraftVersion = "1.21.1",
            Port = 1,
            Mode = DirectHostMode.Ipv6,
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.StartHostAsync(request));
        Assert.Contains("没有检测到正在监听", error.Message);
        Assert.False(service.State.Active);
        Assert.Equal(0, firewall.Calls);
    }

    [Fact]
    public void 邀请编解码保留实例名称与加载器信息()
    {
        // 单独覆盖邀请内容，避免整段断言依赖机器是否有公网 IPv6 / UPnP。
        var invitation = new DirectInvitation
        {
            Name = "测试实例",
            MinecraftVersion = "1.21.1",
            Loader = "Fabric",
            LoaderVersion = "0.16.9",
            Endpoints = new[]
            {
                new DirectEndpoint("2606:4700:4700::1111", 25565, DirectEndpointKind.Ipv6),
            },
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };

        var parsed = DirectProtocol.ParseInvitation(DirectProtocol.EncodeInvitation(invitation));

        Assert.Equal("测试实例", parsed.Name);
        Assert.Equal("1.21.1", parsed.MinecraftVersion);
        Assert.Equal("Fabric 0.16.9", parsed.LoaderText);
        Assert.Equal(25565, parsed.Endpoints[0].Port);
    }

    [Fact]
    public async Task 端口开放时可以开启并关闭房间()
    {
        using var temp = new TempDirectory();
        var firewall = new StubFirewall();
        using var service = Create(out _, firewall);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var request = new DirectHostRequest
            {
                InstanceId = "1.21.1",
                InstanceName = "测试实例",
                InstanceDirectory = temp.Path,
                MinecraftVersion = "1.21.1",
                Loader = "Fabric",
                LoaderVersion = "0.16.9",
                Port = port,
                Mode = DirectHostMode.Ipv6,
            };

            var state = await service.StartHostAsync(request);

            Assert.True(state.Active);
            Assert.Equal(port, state.LocalPort);
            Assert.Equal(1, firewall.Calls);

            // 没有公网 IPv6 / UPnP 的环境只能局域网加入，此时不生成邀请。
            if (state.Invite is not null)
            {
                var invitation = DirectProtocol.ParseInvitation(state.Invite);
                Assert.Equal("测试实例", invitation.Name);
                Assert.Equal("1.21.1", invitation.MinecraftVersion);
                Assert.Equal("Fabric 0.16.9", invitation.LoaderText);
            }

            var stopped = await service.StopHostAsync();
            Assert.False(stopped.Active);
            Assert.False(string.IsNullOrWhiteSpace(stopped.Messages.FirstOrDefault()));
        }
        finally
        {
            listener.Stop();
        }
    }
}
