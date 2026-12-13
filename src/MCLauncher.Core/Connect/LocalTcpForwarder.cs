using System.Net;
using System.Net.Sockets;

namespace MCLauncher.Core.Connect;

public sealed class LocalTcpForwarder : IAsyncDisposable
{
    private const int MaxConnections = 32;

    // 只在一侧结束后才给另一侧收尾时限，不能从建连开始算，否则长连接会被误杀
    private static readonly TimeSpan HalfCloseTimeout = TimeSpan.FromSeconds(15);

    private readonly Socket _listener;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly List<Task> _handlers = new();
    private readonly object _handlersGate = new();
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

            // 记录在途连接：关闭时必须等它们收尾，否则会用到已释放的 CTS。
            var handler = HandleAsync(client);
            lock (_handlersGate)
            {
                _handlers.Add(handler);
            }

            _ = handler.ContinueWith(
                completed =>
                {
                    lock (_handlersGate)
                    {
                        _handlers.Remove(completed);
                    }
                },
                TaskScheduler.Default);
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

                // 正常情况下两个方向会各自 EOF。单边 EOF 后另一方向可能半开，
                // 这时才给剩余方向一个收尾时限，避免正常长连接被固定时长误断。
                var first = await Task.WhenAny(up, down).ConfigureAwait(false);
                await first.ConfigureAwait(false);

                var remaining = ReferenceEquals(first, up) ? down : up;

                try
                {
                    await remaining.WaitAsync(HalfCloseTimeout, _cts.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException
                                           or ObjectDisposedException)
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

        Task[] pending;
        lock (_handlersGate)
        {
            pending = _handlers.ToArray();
        }

        if (pending.Length > 0)
        {
            // Cancel 之后给在途连接一个有界收尾时间，再释放 CTS。
            var all = Task.WhenAll(pending);
            await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);

            // 观察异常，避免变成未观察任务异常
            _ = all.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }

        _cts.Dispose();
    }
}
