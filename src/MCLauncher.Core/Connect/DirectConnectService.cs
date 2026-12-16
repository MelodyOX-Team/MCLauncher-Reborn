using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Connect;

public sealed class DirectConnectService : IDisposable
{
    private static readonly TimeSpan NetworkCacheLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan MappingLease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MappingRenewInterval = TimeSpan.FromMinutes(2);

    private readonly ILogger _log;
    private readonly IFirewallService _firewall;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Session? _session;
    private DirectHostState _idleState = new();
    private DirectNetworkInfo? _cachedNetwork;
    private IReadOnlyList<UpnpGateway> _cachedGateways = Array.Empty<UpnpGateway>();
    private DateTimeOffset _cachedAt;

    public DirectConnectService(ILogger log, IFirewallService? firewall = null)
    {
        _log = log;
        _firewall = firewall ?? new WindowsFirewallService(log);
    }

    public event EventHandler<DirectHostState>? StateChanged;

    public DirectHostState State
    {
        get
        {
            var session = _session;
            return session is null ? _idleState : Snapshot(session);
        }
    }

    public async Task<DirectNetworkInfo> InspectNetworkAsync(
        bool force = false,
        CancellationToken ct = default)
    {
        if (!force && _cachedNetwork is not null
            && DateTimeOffset.UtcNow - _cachedAt < NetworkCacheLifetime)
        {
            return _cachedNetwork;
        }

        var addresses = CollectAddresses();
        var gateways = await UpnpGateway.DiscoverAsync(_log, ct).ConfigureAwait(false);
        var gatewayInfos = new List<UpnpGatewayInfo>();
        var messages = new List<string>
        {
            "公网可达性需要好友从另一个网络实际连接验证，本机检测无法确认运营商与防火墙是否放行。",
        };

        foreach (var gateway in gateways)
        {
            var external = gateway.ExternalAddress;
            var scope = string.IsNullOrWhiteSpace(external)
                ? (Ipv4Scope?)null
                : DirectProtocol.ClassifyIpv4(external!);

            gatewayInfos.Add(new UpnpGatewayInfo
            {
                ControlHost = gateway.ControlHost,
                ExternalAddress = external,
                CanMap = scope == Ipv4Scope.Public,
                Diagnosis = scope switch
                {
                    Ipv4Scope.Public => "发现公网 IPv4，开启房间时可以尝试 UPnP 映射。",
                    Ipv4Scope.Cgnat => "网关 WAN 地址属于运营商级 NAT（100.64.0.0/10），UPnP 无法穿透运营商。",
                    Ipv4Scope.Private => "网关 WAN 仍是私网地址，存在上级 NAT；只映射本层路由器不能保证公网可达。",
                    _ => "网关未提供可用的公网 IPv4。",
                },
            });
        }

        if (!addresses.Any(address => address.Kind == DirectEndpointKind.Ipv6))
        {
            messages.Add("未发现公网 IPv6 地址。");
        }

        if (gateways.Count == 0)
        {
            messages.Add("未发现可用 UPnP 网关：路由器可能未开启 UPnP，或当前网络不支持。可使用公网 IPv6、手动端口映射，或改用樱花穿透/陶瓦联机。");
        }

        _cachedNetwork = new DirectNetworkInfo
        {
            Addresses = addresses,
            Gateways = gatewayInfos,
            Messages = messages,
        };
        _cachedGateways = gateways;
        _cachedAt = DateTimeOffset.UtcNow;

        return _cachedNetwork;
    }

    public async Task<int?> DetectLanPortAsync(string instanceDirectory, CancellationToken ct = default)
    {
        var path = Path.Combine(instanceDirectory, "logs", "latest.log");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.Asynchronous);

            var length = stream.Length;
            var readLength = (int)Math.Min(length, 256 * 1024);
            if (readLength <= 0)
            {
                return null;
            }

            stream.Seek(length - readLength, SeekOrigin.Begin);
            var buffer = new byte[readLength];
            var total = 0;

            while (total < readLength)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            return DirectProtocol.DetectLanPort(Encoding.UTF8.GetString(buffer, 0, total));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"读取游戏日志失败：{path}", ex);
            return null;
        }
    }

    public async Task<DirectHostState> StartHostAsync(
        DirectHostRequest request,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);

        LocalTcpForwarder? forwarder = null;
        var mappings = new List<Mapping>();

        try
        {
            if (_session is not null)
            {
                throw new InvalidOperationException("已有房间在运行，请先关闭当前房间。");
            }

            var port = request.Port ?? await DetectLanPortAsync(request.InstanceDirectory, ct).ConfigureAwait(false);
            if (port is null || !DirectProtocol.IsValidPort(port.Value))
            {
                throw new InvalidOperationException(
                    "没有检测到局域网端口。请先在游戏里选择「对局域网开放」，然后刷新端口或手动填写。");
            }

            if (!await DirectProtocol
                    .ProbeTcpAsync("127.0.0.1", port.Value, ProbeTimeout, ct)
                    .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "没有检测到正在监听的局域网端口。请先在游戏里选择「对局域网开放」，然后刷新端口或手动输入。");
            }

            // 端口确认在监听后再放通防火墙；规则按启动器程序放行，后续开房可直接复用。
            var firewall = await _firewall.EnsureDirectConnectRuleAsync(ct).ConfigureAwait(false);

            var network = await InspectNetworkAsync(ct: ct).ConfigureAwait(false);
            forwarder = LocalTcpForwarder.Start(port.Value);

            var messages = new List<string>(network.Messages);
            if (!string.IsNullOrWhiteSpace(firewall.Message))
            {
                messages.Add(firewall.Message);
            }

            var ipv6 = network.Addresses
                .Where(address => address.Kind == DirectEndpointKind.Ipv6)
                .Select(address => new DirectEndpoint(address.Address, forwarder.Port, DirectEndpointKind.Ipv6))
                .Take(1)
                .ToList();

            var mappedIpv4 = new List<DirectEndpoint>();

            if (request.Mode == DirectHostMode.Upnp)
            {
                foreach (var gateway in _cachedGateways
                             .Where(item => item.ExternalAddress is not null
                                            && DirectProtocol.ClassifyIpv4(item.ExternalAddress!) == Ipv4Scope.Public))
                {
                    ct.ThrowIfCancellationRequested();

                    var internalClient = FindInternalClientFor(gateway.ControlHost);
                    if (internalClient is null)
                    {
                        messages.Add("找不到与 UPnP 网关同网段的 IPv4 地址，跳过映射。");
                        continue;
                    }

                    var description = $"MCLR-{Random.Shared.Next(1, 0x7FFFFFFF):X8}";

                    try
                    {
                        await gateway
                            .AddPortMappingAsync(
                                forwarder.Port,
                                internalClient,
                                description,
                                (int)MappingLease.TotalSeconds,
                                ct)
                            .ConfigureAwait(false);

                        mappings.Add(new Mapping(gateway, internalClient, forwarder.Port, description));
                        mappedIpv4.Add(new DirectEndpoint(
                            gateway.ExternalAddress!, forwarder.Port, DirectEndpointKind.Ipv4));
                        messages.Add($"UPnP 临时映射已建立（{MappingLease.TotalMinutes:0} 分钟租约，开房期间自动续租）。");
                        break;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException
                                                   or TaskCanceledException or IOException or XmlException)
                    {
                        messages.Add($"UPnP 映射失败：{ex.Message}");
                        _log.Warn("UPnP 端口映射失败", ex);
                    }
                }

                if (mappedIpv4.Count == 0)
                {
                    messages.Add(ipv6.Count > 0
                        ? "UPnP 映射没有成功，邀请只包含 IPv6 地址。"
                        : "UPnP 映射失败，且没有可用的公网 IPv6：本房间只能由同一局域网联机，局域网外无法连接。可改用樱花穿透或陶瓦联机。");
                }
            }
            else if (ipv6.Count == 0)
            {
                messages.Add("没有可用的公网 IPv6：本房间只能由同一局域网联机，局域网外无法连接。可改用 UPnP 映射、樱花穿透或陶瓦联机。");
            }

            // 邀请只保留公网 IPv6 和 UPnP 映射成功的公网 IPv4，最多各一个。
            var unique = ipv6
                .Concat(mappedIpv4)
                .DistinctBy(endpoint => endpoint.Address)
                .Take(2)
                .ToList();

            // 同一局域网的好友可以直接连本机转发端口，不受公网地址是否可用影响。
            var lanEndpoints = network.Addresses
                .Where(address => address.Kind == DirectEndpointKind.Lan)
                .Select(address => new DirectEndpoint(address.Address, forwarder.Port, DirectEndpointKind.Lan))
                .DistinctBy(endpoint => endpoint.Address)
                .ToList();

            messages.Add(request.Mode == DirectHostMode.Ipv6
                ? "已启用 IPv6 直连，好友网络需要支持 IPv6。"
                : "已启用 UPnP 映射；如果本机同时有公网 IPv6，邀请会一并包含。");

            messages.Add("开启房间后需要保持启动器和游戏运行；退出游戏或关闭局域网世界会断开直连。");

            var invitation = new DirectInvitation
            {
                Name = request.InstanceName,
                MinecraftVersion = request.MinecraftVersion,
                Loader = NormalizeLoader(request.Loader),
                LoaderVersion = string.IsNullOrWhiteSpace(request.LoaderVersion) ? null : request.LoaderVersion.Trim(),
                Endpoints = unique,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
            };

            var cts = new CancellationTokenSource();
            var session = new Session
            {
                Forwarder = forwarder,
                Mappings = mappings,
                LocalPort = port.Value,
                Endpoints = unique,
                LanEndpoints = lanEndpoints,
                Invite = unique.Count > 0 ? DirectProtocol.EncodeInvitation(invitation) : null,
                Messages = messages,
                StartedAt = DateTimeOffset.UtcNow,
                Monitor = cts,
            };

            session.MonitorTask = Task.Run(() => MonitorAsync(session));
            _session = session;
            _idleState = Snapshot(session);

            _log.Info($"好友直连房间已开启：游戏端口 {port.Value}，对外端口 {forwarder.Port}，"
                      + $"候选地址 {unique.Count} 个");

            RaiseStateChanged();
            return State;
        }
        catch
        {
            // 后面步骤失败要立刻删掉已建映射，别等 5 分钟租约自动回收。
            foreach (var mapping in mappings)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await mapping.Gateway
                        .DeletePortMappingAsync(mapping.Port, cts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException
                                               or OperationCanceledException or IOException or XmlException)
                {
                    _log.Warn("回滚 UPnP 映射失败，租约到期后会自动失效", ex);
                }
            }

            if (forwarder is not null)
            {
                await forwarder.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<DirectHostState> StopHostAsync(
        string? message = null,
        CancellationToken ct = default)
        => StopHostCoreAsync(message, waitMonitor: true, ct);

    // waitMonitor=false 供监视任务自己调用：它不能等待自己退出，否则必然超时并刷一条假警告。
    private async Task<DirectHostState> StopHostCoreAsync(
        string? message,
        bool waitMonitor,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var session = _session;

            // 已被别的停止流程处理完：不要再改写已有的关闭文案（例如用户主动停止的提示）。
            if (session is null)
            {
                return _idleState;
            }

            _session = null;

            // 监视任务会读 session.Monitor.Token：必须等它收尾再 Dispose，
            // 顺带把它的异常观察掉，否则会变成未观察任务异常。
            var monitorStopped = !waitMonitor;
            try
            {
                session.Monitor.Cancel();

                if (waitMonitor)
                {
                    try
                    {
                        await session.MonitorTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        monitorStopped = true;
                    }
                    catch (TimeoutException)
                    {
                        _log.Warn("停止房间时等待监视任务退出超时");
                    }
                    catch (OperationCanceledException)
                    {
                        monitorStopped = true;
                    }
                    catch (Exception ex)
                    {
                        monitorStopped = true;
                        _log.Warn("房间监视任务异常退出", ex);
                    }
                }

                try
                {
                    await session.Forwarder.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException
                                               or InvalidOperationException or SocketException)
                {
                    _log.Warn("停止房间时关闭直连转发器失败", ex);
                }

                foreach (var mapping in session.Mappings)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(TimeSpan.FromSeconds(3));
                        await mapping.Gateway
                            .DeletePortMappingAsync(mapping.Port, cts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException
                                                   or OperationCanceledException or IOException or XmlException)
                    {
                        _log.Warn("删除 UPnP 映射失败，租约到期后会自动失效", ex);
                    }
                }
            }
            finally
            {
                // 监视任务可能还在用 Token：超时时不能 Dispose，否则它再访问会抛 ObjectDisposedException。
                if (monitorStopped)
                {
                    session.Monitor.Dispose();
                }

                // 无论清理步骤是否失败，都要把状态复位为空闲，避免页面继续停在 Active。
                _idleState = new DirectHostState
                {
                    Active = false,
                    Messages = new[]
                    {
                        message ?? "房间已关闭。",
                        "下一次开启会分配新的对外端口，公网地址变化后请重新发送邀请。",
                    },
                };

                RaiseStateChanged();
            }

            return _idleState;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<FirewallRemovalResult> RemoveFirewallRuleAsync(CancellationToken ct = default)
        => _firewall.RemoveDirectConnectRuleAsync(ct);

    public async Task<DirectJoinResult> ResolveInvitationAsync(
        string input,
        CancellationToken ct = default)
    {
        var invitation = DirectProtocol.ParseInvitation(input);

        // 本机有公网 IPv6 时优先探测 IPv6；没有则直接走 IPv4。
        var hasLocalIpv6 = CollectAddresses().Any(address => address.Kind == DirectEndpointKind.Ipv6);

        var candidates = invitation.Endpoints
            .Where(endpoint => endpoint.Kind != DirectEndpointKind.Lan)
            .Where(endpoint => hasLocalIpv6 || endpoint.Kind != DirectEndpointKind.Ipv6)
            .OrderBy(endpoint => endpoint.Kind switch
            {
                DirectEndpointKind.Ipv6 => 0,
                DirectEndpointKind.Ipv4 => 1,
                _ => 2,
            })
            .ToList();

        if (candidates.Count == 0)
        {
            return new DirectJoinResult
            {
                Invitation = invitation,
                Endpoint = null,
                Failures = new[]
                {
                    hasLocalIpv6
                        ? "邀请里没有可用的公网地址。"
                        : "本机没有公网 IPv6，而邀请只包含 IPv6 地址。",
                },
            };
        }

        var probes = await Task.WhenAll(candidates.Select(async endpoint => (
            Endpoint: endpoint,
            Online: await DirectProtocol
                .ProbeTcpAsync(endpoint.Host, endpoint.Port, ProbeTimeout, ct)
                .ConfigureAwait(false)))).ConfigureAwait(false);

        var reachable = probes.FirstOrDefault(probe => probe.Online).Endpoint;
        var failures = probes
            .Where(probe => !probe.Online)
            .Select(probe => $"{probe.Endpoint.Address}：连接超时或被拒绝")
            .ToList();

        return new DirectJoinResult
        {
            Invitation = invitation,
            Endpoint = reachable,
            Failures = failures,
        };
    }

    private async Task MonitorAsync(Session session)
    {
        var lastRenew = DateTimeOffset.UtcNow;
        var probeFailures = 0;

        while (!session.Monitor.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), session.Monitor.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (session.Monitor.IsCancellationRequested)
            {
                return;
            }

            var alive = await DirectProtocol
                .ProbeTcpAsync("127.0.0.1", session.LocalPort, TimeSpan.FromSeconds(2), session.Monitor.Token)
                .ConfigureAwait(false);

            if (!alive)
            {
                // 卡顿（GC、加载区块）会掉一次探测，连续两次失败才算世界关了。
                probeFailures++;
                if (probeFailures < 2)
                {
                    continue;
                }

                // 外部停止流程已清空 _session 时，不要再进停止流程抢 _gate，
                // 否则外部等监视任务会误判超时，收尾后还会覆盖用户主动停止的文案。
                if (!ReferenceEquals(Volatile.Read(ref _session), session))
                {
                    return;
                }

                await StopHostCoreAsync("本机世界已关闭，房间与端口映射已停止。", waitMonitor: false)
                    .ConfigureAwait(false);
                return;
            }

            probeFailures = 0;

            if (DateTimeOffset.UtcNow - lastRenew < MappingRenewInterval)
            {
                continue;
            }

            lastRenew = DateTimeOffset.UtcNow;

            foreach (var mapping in session.Mappings)
            {
                try
                {
                    await mapping.Gateway
                        .AddPortMappingAsync(
                            mapping.Port,
                            mapping.InternalClient,
                            mapping.Description,
                            (int)MappingLease.TotalSeconds,
                            session.Monitor.Token)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (IsMappingConflict(ex))
                {
                    // 718 表示映射已存在，续租时当成功。
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException
                                               or OperationCanceledException or IOException or XmlException)
                {
                    AddMessage(session, $"UPnP 续租失败：{ex.Message}");
                }
            }
        }
    }

    private static bool IsMappingConflict(Exception ex) =>
        ex.Message.Contains("ConflictInMappingEntry", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("UPnP 错误 718", StringComparison.OrdinalIgnoreCase);

    private void AddMessage(Session session, string message)
    {
        lock (session.MessageGate)
        {
            if (session.Messages.Contains(message))
            {
                return;
            }

            session.Messages.Add(message);
            if (session.Messages.Count > 24)
            {
                session.Messages.RemoveAt(0);
            }
        }

        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, State);

    private DirectHostState Snapshot(Session session)
    {
        string[] messages;
        lock (session.MessageGate)
        {
            messages = session.Messages.ToArray();
        }

        return new DirectHostState
        {
            Active = true,
            Endpoints = session.Endpoints,
            LanEndpoints = session.LanEndpoints,
            Invite = session.Invite,
            LocalPort = session.LocalPort,
            ExposedPort = session.Forwarder.Port,
            Connections = session.Forwarder.Connections,
            Messages = messages,
            StartedAt = session.StartedAt,
        };
    }

    private static IReadOnlyList<DirectAddressInfo> CollectAddresses()
    {
        var result = new List<DirectAddressInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up
                || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    var scope = DirectProtocol.ClassifyIpv4(address.ToString());
                    if (scope is not (Ipv4Scope.Private or Ipv4Scope.Public))
                    {
                        continue;
                    }

                    var display = address.ToString();
                    if (seen.Add(display))
                    {
                        result.Add(new DirectAddressInfo
                        {
                            InterfaceName = networkInterface.Name,
                            Address = display,
                            Kind = scope == Ipv4Scope.Public ? DirectEndpointKind.Ipv4 : DirectEndpointKind.Lan,
                        });
                    }
                }
                else if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    var display = address.ToString();
                    if (DirectProtocol.IsGlobalIpv6(display) && seen.Add(display))
                    {
                        result.Add(new DirectAddressInfo
                        {
                            InterfaceName = networkInterface.Name,
                            Address = display,
                            Kind = DirectEndpointKind.Ipv6,
                        });
                    }
                }
            }
        }

        return result;
    }

    private static string? FindInternalClientFor(string gatewayHost)
    {
        if (!IPAddress.TryParse(gatewayHost, out var gateway) || gateway.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork
                    || unicast.IPv4Mask is null
                    || DirectProtocol.ClassifyIpv4(unicast.Address.ToString()) is not (Ipv4Scope.Private))
                {
                    continue;
                }

                var local = unicast.Address.GetAddressBytes();
                var mask = unicast.IPv4Mask.GetAddressBytes();
                var remote = gateway.GetAddressBytes();

                if (local.Length != 4 || mask.Length != 4 || remote.Length != 4)
                {
                    continue;
                }

                var sameNetwork = true;
                for (var index = 0; index < 4; index++)
                {
                    if ((local[index] & mask[index]) != (remote[index] & mask[index]))
                    {
                        sameNetwork = false;
                        break;
                    }
                }

                if (sameNetwork)
                {
                    return unicast.Address.ToString();
                }
            }
        }

        // 拿别的网卡地址建映射会「成功」但不可达，宁可不映射。
        return null;
    }

    private static string? NormalizeLoader(string? loader)
    {
        if (string.IsNullOrWhiteSpace(loader))
        {
            return null;
        }

        var value = loader.Trim();
        if (value.Equals("原版", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value.ToLowerInvariant();
    }

    public void Dispose()
    {
        var session = _session;
        _session = null;
        if (session is null)
        {
            return;
        }

        session.Monitor.Cancel();

        try
        {
            if (!session.MonitorTask.Wait(TimeSpan.FromSeconds(2)))
            {
                _log.Warn("退出时等待房间监视任务超时");
            }
        }
        catch (AggregateException ex)
        {
            // 取消引起的 OperationCanceledException 不算错误
            if (ex.InnerExceptions.Any(inner => inner is not OperationCanceledException))
            {
                _log.Warn("房间监视任务异常退出", ex);
            }
        }

        // 退出时最多等 2 秒，超时就交给进程回收。
        try
        {
            if (!session.Forwarder.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)))
            {
                _log.Warn("退出时等待直连转发器关闭超时");
            }
        }
        catch (AggregateException ex)
        {
            _log.Warn("退出时关闭直连转发器失败", ex);
        }

        session.Monitor.Dispose();

        try
        {
            var cleanup = Task.WhenAll(session.Mappings.Select(async mapping =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await mapping.Gateway.DeletePortMappingAsync(mapping.Port, cts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }));

            // 进程马上就要退出：必须有上界等待，否则映射会残留到租约到期。
            if (!cleanup.Wait(TimeSpan.FromSeconds(3)))
            {
                _log.Warn("退出时清理 UPnP 映射超时，租约到期后会自动失效");
            }
        }
        catch (AggregateException ex)
        {
            _log.Warn("退出时清理 UPnP 映射失败", ex);
        }
    }

    private sealed record Mapping(
        UpnpGateway Gateway,
        string InternalClient,
        int Port,
        string Description);

    private sealed class Session
    {
        public required LocalTcpForwarder Forwarder { get; init; }

        public required List<Mapping> Mappings { get; init; }

        public required int LocalPort { get; init; }

        public required IReadOnlyList<DirectEndpoint> Endpoints { get; init; }

        public required IReadOnlyList<DirectEndpoint> LanEndpoints { get; init; }

        // Messages 会被监视线程写、UI 线程读，必须共用一把锁。
        public object MessageGate { get; } = new();

        public required string? Invite { get; init; }

        public required List<string> Messages { get; init; }

        public required DateTimeOffset StartedAt { get; init; }

        public required CancellationTokenSource Monitor { get; init; }

        public Task MonitorTask { get; set; } = Task.CompletedTask;
    }
}
