using System.Net;
using System.Net.Sockets;

namespace MCLauncher.Core.Connect;

public sealed class LocalTcpForwarder : IAsyncDisposable
{
    private const int MaxConnections = 32;

    private readonly Socket _listener;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _connections;
    private int _disposed;

    private LocalTcpForwarder(Socket listener, int targetPort)
    {
        _listener = listener;
        _targetPort = targetPort;
        Port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref _connections);

    public static LocalTcpForwarder Start(int targetPort)
    {
        if (!DirectProtocol.IsValidPort(targetPort))
        {
            throw new ArgumentOutOfRangeException(nameof(targetPort), "目标端口必须在 1–65535 之间");
        }

        Socket listener;
        try
        {
            listener = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
            {
                DualMode = true,
            };

            try
            {
                listener.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                listener.Listen(64);
            }
            catch
            {
                // Bind/Listen 失败也要立即释放，不然回退 IPv4 前先漏一个句柄。
                listener.Dispose();
                throw;
            }
        }
        catch (SocketException)
        {
            listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            try
            {
                listener.Bind(new IPEndPoint(IPAddress.Any, 0));
                listener.Listen(64);
            }
            catch
            {
                listener.Dispose();
                throw;
            }
        }

        return new LocalTcpForwarder(listener, targetPort);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (Volatile.Read(ref _connections) >= MaxConnections)
            {
                client.Dispose();
                continue;
            }

            Interlocked.Increment(ref _connections);
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(Socket client)
    {
        using (client)
        using (var upstream = new TcpClient())
        {
            NetworkStream? inbound = null;
            NetworkStream? outbound = null;

            try
            {
                client.NoDelay = true;

                await upstream
                    .ConnectAsync(IPAddress.Loopback, _targetPort, _cts.Token)
                    .ConfigureAwait(false);

                upstream.NoDelay = true;

                inbound = new NetworkStream(client, ownsSocket: false);
                outbound = upstream.GetStream();

                var up = PumpAsync(inbound, outbound, upstream.Client);
                var down = PumpAsync(outbound, inbound, client);

                // 要两个方向都 EOF 才算完，单边 EOF 只关目标写方向。对端半开时靠这个超时收尾。
                try
                {
                    await Task.WhenAll(up, down)
                        .WaitAsync(TimeSpan.FromSeconds(15), _cts.Token)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Decrement(ref _connections);

                try
                {
                    inbound?.Dispose();
                }
                catch (IOException)
                {
                }

                try
                {
                    outbound?.Dispose();
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private async Task PumpAsync(NetworkStream source, NetworkStream destination, Socket destinationSocket)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read <= 0)
                {
                    try
                    {
                        destinationSocket.Shutdown(SocketShutdown.Send);
                    }
                    catch (SocketException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    return;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                await destination.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();

        try
        {
            _listener.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }
}
