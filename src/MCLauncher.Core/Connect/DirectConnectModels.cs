namespace MCLauncher.Core.Connect;

public enum DirectEndpointKind
{
    Lan,
    Ipv4,
    Ipv6,
}

public enum Ipv4Scope
{
    Public,
    Private,
    Cgnat,
    Reserved,
}

public enum DirectHostMode
{
    Ipv6,
    Upnp,
}

public sealed record DirectEndpoint(string Host, int Port, DirectEndpointKind Kind)
{
    public string Address => DirectProtocol.FormatAddress(Host, Port);

    public string KindText => Kind switch
    {
        DirectEndpointKind.Ipv6 => "公网 IPv6",
        DirectEndpointKind.Ipv4 => "公网 IPv4",
        _ => "局域网",
    };
}

public sealed class DirectInvitation
{
    public string Format { get; init; } = DirectProtocol.InvitationFormat;

    public int Version { get; init; } = 1;

    public required string Name { get; init; }

    public required string MinecraftVersion { get; init; }

    public string? Loader { get; init; }

    public string? LoaderVersion { get; init; }

    public required IReadOnlyList<DirectEndpoint> Endpoints { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public string LoaderText => string.IsNullOrWhiteSpace(Loader) || Loader == "原版"
        ? "原版"
        : string.IsNullOrWhiteSpace(LoaderVersion) ? DisplayLoader(Loader!) : $"{DisplayLoader(Loader!)} {LoaderVersion}";

    private static string DisplayLoader(string loader) => loader.ToLowerInvariant() switch
    {
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "optifine" => "OptiFine",
        _ => loader,
    };
}

public sealed class DirectAddressInfo
{
    public required string InterfaceName { get; init; }

    public required string Address { get; init; }

    public required DirectEndpointKind Kind { get; init; }

    public string Text => $"{InterfaceName}：{Address}（{new DirectEndpoint(Address, 0, Kind).KindText}）";
}

public sealed class UpnpGatewayInfo
{
    public required string ControlHost { get; init; }

    public string? ExternalAddress { get; init; }

    public required string Diagnosis { get; init; }

    public bool CanMap { get; init; }
}

public sealed class DirectNetworkInfo
{
    public IReadOnlyList<DirectAddressInfo> Addresses { get; init; } = Array.Empty<DirectAddressInfo>();

    public IReadOnlyList<UpnpGatewayInfo> Gateways { get; init; } = Array.Empty<UpnpGatewayInfo>();

    public IReadOnlyList<string> Messages { get; init; } = Array.Empty<string>();
}

public sealed class DirectHostRequest
{
    public required string InstanceId { get; init; }

    public required string InstanceName { get; init; }

    // 读 logs/latest.log 用，隔离实例和共享目录的路径不一样。
    public required string InstanceDirectory { get; init; }

    public required string MinecraftVersion { get; init; }

    public string? Loader { get; init; }

    public string? LoaderVersion { get; init; }

    // 不填就从 latest.log 里认「对局域网开放」的端口。
    public int? Port { get; init; }

    // Ipv6：走公网 IPv6；Upnp：在路由器上映射公网 IPv4（本机有 IPv6 时邀请也会带上）。
    public DirectHostMode Mode { get; init; } = DirectHostMode.Upnp;
}

public sealed class DirectHostState
{
    public bool Active { get; init; }

    public IReadOnlyList<DirectEndpoint> Endpoints { get; init; } = Array.Empty<DirectEndpoint>();

    // 同一局域网好友可直接连接的地址（走本地转发端口）。
    public IReadOnlyList<DirectEndpoint> LanEndpoints { get; init; } = Array.Empty<DirectEndpoint>();

    public string? Invite { get; init; }

    public int LocalPort { get; init; }

    public int ExposedPort { get; init; }

    public int Connections { get; init; }

    public IReadOnlyList<string> Messages { get; init; } = Array.Empty<string>();

    public DateTimeOffset? StartedAt { get; init; }
}

public sealed class DirectJoinResult
{
    public required DirectInvitation Invitation { get; init; }

    public DirectEndpoint? Endpoint { get; init; }

    public IReadOnlyList<string> Failures { get; init; } = Array.Empty<string>();
}
