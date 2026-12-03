using System.Net;
using System.Net.Sockets;
using MCLauncher.Core.Connect;

namespace MCLauncher.Core.Tests;

public sealed class LocalPortScannerTests
{
    [Fact]
    public void 能列出本机监听的TCP端口()
    {
        // 自己先监听一个端口，避免依赖机器上恰好有别的监听端口
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var expectedPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            var ports = LocalPortScanner.GetListeningTcpPorts();

            Assert.NotEmpty(ports);
            Assert.Contains(ports, port => port.Port == expectedPort);
            Assert.All(ports, port => Assert.InRange(port.Port, 1, 65535));
            Assert.Equal(ports.Count, ports.Select(port => port.Port).Distinct().Count());
        }
        finally
        {
            listener.Stop();
        }
    }
}
