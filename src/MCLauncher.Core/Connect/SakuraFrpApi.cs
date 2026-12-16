using System.Net.Http;
using System.Text.Json.Serialization;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Connect;

public sealed class SakuraFrpTunnel
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("node")]
    public int Node { get; set; }

    // 0 正常、2 封禁。
    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("status_reason")]
    public string? StatusReason { get; set; }

    [JsonPropertyName("online")]
    public bool Online { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("local_ip")]
    public string LocalIp { get; set; } = string.Empty;

    [JsonPropertyName("local_port")]
    public int LocalPort { get; set; }

    [JsonPropertyName("remote")]
    public string Remote { get; set; } = string.Empty;
}

public sealed class SakuraFrpNode
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("host")]
    public string Host { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("vip")]
    public int Vip { get; set; }

    [JsonPropertyName("flag")]
    public int Flag { get; set; }

    [JsonIgnore]
    public int Id { get; set; }

    // Flag 位：0 海外、2 可新建、3 建站、5 UDP、9 离线、10 BETA、11 公开游戏服。
    [JsonIgnore]
    public bool IsOffline => (Flag & (1 << 9)) != 0;

    [JsonIgnore]
    public bool CanCreate => (Flag & (1 << 2)) != 0 && !IsOffline;

    [JsonIgnore]
    public bool PublicGameAllowed => (Flag & 2048) != 0 || Name.Contains("多线", StringComparison.Ordinal);

    [JsonIgnore]
    public bool IsOverseas => (Flag & (1 << 0)) != 0;

    [JsonIgnore]
    public bool SupportsUdp => (Flag & (1 << 5)) != 0;

    [JsonIgnore]
    public bool WebsiteAllowed => (Flag & (1 << 3)) != 0;

    [JsonIgnore]
    public bool IsBeta => (Flag & (1 << 10)) != 0;

    public bool SupportsType(string type) => type switch
    {
        SakuraFrpTunnelTypes.Tcp => true,
        SakuraFrpTunnelTypes.Udp => SupportsUdp,
        // WOL 也要发 UDP 唤醒包，禁 UDP 的节点建不了。
        SakuraFrpTunnelTypes.Wol => SupportsUdp,
        SakuraFrpTunnelTypes.Http or SakuraFrpTunnelTypes.Https => WebsiteAllowed,
        _ => false,
    };
}

public static class SakuraFrpTunnelTypes
{
    public const string Tcp = "tcp";

    public const string Udp = "udp";

    public const string Http = "http";

    public const string Https = "https";

    public const string Wol = "wol";

    public static readonly IReadOnlyList<string> Creatable = new[] { Tcp, Udp, Http, Https, Wol };

    public static bool IsCreatable(string? type) =>
        type is not null && Creatable.Contains(type.Trim().ToLowerInvariant());

    public static bool NeedsLocalPort(string type) =>
        type is Tcp or Udp or Http or Https;

    public static bool NeedsRemoteDomain(string type) =>
        type is Http or Https;
}

public sealed record SakuraFrpTunnelRequest
{
    public required string Name { get; init; }

    public required int NodeId { get; init; }

    public required string Type { get; init; }

    public int LocalPort { get; init; }

    public string LocalIp { get; init; } = "127.0.0.1";

    public string? Remote { get; init; }

    public string? Note { get; init; }
}

public sealed class SakuraFrpCreatedTunnel
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("remote")]
    public string? Remote { get; set; }

    [JsonPropertyName("important_warning_for_ai")]
    public string? ImportantWarning { get; set; }
}

public sealed class SakuraFrpApi
{
    private const string BaseUrl = "https://api.natfrp.com/v4";

    private readonly HttpDownloader _http;
    private readonly ILogger _log;

    public SakuraFrpApi(HttpDownloader http, ILogger log)
    {
        _http = http;
        _log = log;
    }

    public async Task<IReadOnlyList<SakuraFrpTunnel>> GetTunnelsAsync(
        string token,
        CancellationToken ct = default)
    {
        var body = await SendAsync(
                () => _http.RequestStringAsync(
                    $"{BaseUrl}/tunnels", HttpMethod.Get, null, null, AuthHeaders(token), ct),
                ct)
            .ConfigureAwait(false);

        return JsonUtil.Deserialize<List<SakuraFrpTunnel>>(body) ?? new List<SakuraFrpTunnel>();
    }

    public async Task<IReadOnlyList<SakuraFrpNode>> GetNodesAsync(
        string token,
        CancellationToken ct = default)
    {
        var body = await SendAsync(
                () => _http.RequestStringAsync(
                    $"{BaseUrl}/nodes", HttpMethod.Get, null, null, AuthHeaders(token), ct),
                ct)
            .ConfigureAwait(false);

        var map = JsonUtil.Deserialize<Dictionary<string, SakuraFrpNode>>(body);
        if (map is null)
        {
            return Array.Empty<SakuraFrpNode>();
        }

        var result = new List<SakuraFrpNode>(map.Count);
        foreach (var (key, node) in map)
        {
            if (int.TryParse(key, out var id))
            {
                node.Id = id;
                result.Add(node);
            }
        }

        return result;
    }

    public async Task<SakuraFrpCreatedTunnel> CreateTunnelAsync(
        string token,
        SakuraFrpTunnelRequest request,
        CancellationToken ct = default)
    {
        var type = request.Type.Trim().ToLowerInvariant();
        if (!SakuraFrpTunnelTypes.IsCreatable(type))
        {
            throw new InvalidOperationException($"不支持的隧道类型：{request.Type}");
        }

        if (SakuraFrpTunnelTypes.NeedsLocalPort(type) && request.LocalPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "本地端口必须在 1-65535 之间");
        }

        var form = new Dictionary<string, string>
        {
            ["name"] = request.Name.Trim(),
            ["type"] = type,
            ["node"] = request.NodeId.ToString(),
        };

        if (SakuraFrpTunnelTypes.NeedsLocalPort(type))
        {
            form["local_ip"] = string.IsNullOrWhiteSpace(request.LocalIp) ? "127.0.0.1" : request.LocalIp.Trim();
            form["local_port"] = request.LocalPort.ToString();
        }

        if (SakuraFrpTunnelTypes.NeedsRemoteDomain(type) && !string.IsNullOrWhiteSpace(request.Remote))
        {
            form["remote"] = request.Remote.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.Note))
        {
            form["note"] = request.Note.Trim();
        }

        var body = await SendAsync(
                () => _http.RequestStringAsync(
                    $"{BaseUrl}/tunnels", HttpMethod.Post, FormEncode(form),
                    "application/x-www-form-urlencoded", AuthHeaders(token), ct),
                ct)
            .ConfigureAwait(false);

        var created = JsonUtil.Deserialize<SakuraFrpCreatedTunnel>(body);
        if (created is null || created.Id <= 0)
        {
            throw new InvalidOperationException("SakuraFrp 没有返回新建隧道的 ID");
        }

        if (!string.IsNullOrWhiteSpace(created.ImportantWarning))
        {
            _log.Warn($"SakuraFrp 创建隧道的提示：{created.ImportantWarning}");
        }

        _log.Info($"SakuraFrp 已创建隧道 {created.Name}（#{created.Id}），远程 {created.Remote}");
        return created;
    }

    // 服务端一次最多删 10 条。
    public async Task DeleteTunnelsAsync(
        string token,
        IReadOnlyCollection<int> ids,
        CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return;
        }

        if (ids.Count > 10)
        {
            throw new InvalidOperationException("一次最多删除 10 条隧道");
        }

        await SendAsync(
                () => _http.RequestStringAsync(
                    $"{BaseUrl}/tunnel/delete", HttpMethod.Post,
                    FormEncode(new Dictionary<string, string> { ["ids"] = string.Join(",", ids) }),
                    "application/x-www-form-urlencoded", AuthHeaders(token), ct),
                ct)
            .ConfigureAwait(false);

        _log.Info($"SakuraFrp 已删除隧道：{string.Join(",", ids)}");
    }

    private static Dictionary<string, string> AuthHeaders(string token) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {token.Trim()}",
            ["Accept"] = "application/json",
        };

    private static string FormEncode(IReadOnlyDictionary<string, string> form) =>
        string.Join("&", form.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

    private static async Task<string> SendAsync(Func<Task<string>> action, CancellationToken ct)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (HttpApiException ex)
        {
            throw new InvalidOperationException(Describe(ex), ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // 调用方没有取消，说明是 HttpDownloader 内部请求超时；
            // 转成普通失败让界面展示错误，不能让命令层当作取消静默吞掉。
            throw new InvalidOperationException("SakuraFrp 请求超时，请检查网络后重试。", ex);
        }
    }

    private static string Describe(HttpApiException ex)
    {
        var message = TryReadError(ex.ResponseBody);
        return message is null
            ? $"SakuraFrp 请求失败（HTTP {(int)ex.StatusCode}）"
            : $"SakuraFrp：{message}（HTTP {(int)ex.StatusCode}）";
    }

    private static string? TryReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            var error = JsonUtil.Deserialize<SakuraFrpError>(body);
            return string.IsNullOrWhiteSpace(error?.Msg) ? null : error!.Msg;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed class SakuraFrpError
    {
        [JsonPropertyName("code")]
        public int Code { get; set; }

        [JsonPropertyName("msg")]
        public string? Msg { get; set; }
    }
}
