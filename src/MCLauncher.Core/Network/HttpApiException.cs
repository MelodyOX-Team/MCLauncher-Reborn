using System.Net;

namespace MCLauncher.Core.Network;

// 微软登录链路的错误（XSTS 的 XErr、MC 的 errorMessage）只有读响应体才知道怎么回事，所以必须带上。
public sealed class HttpApiException : Exception
{
    public HttpApiException(HttpStatusCode statusCode, string? responseBody, string? reasonPhrase, string url)
        : base($"HTTP {(int)statusCode} {reasonPhrase ?? string.Empty} → {url}")
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        ReasonPhrase = reasonPhrase;
        Url = url;
    }

    public HttpStatusCode StatusCode { get; }

    public string? ResponseBody { get; }

    public string? ReasonPhrase { get; }

    public string Url { get; }
}
