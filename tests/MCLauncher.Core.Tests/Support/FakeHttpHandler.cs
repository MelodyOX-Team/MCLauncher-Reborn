using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace MCLauncher.Core.Tests.Support;

internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly byte[] _content;
    private readonly bool _supportsRange;
    private readonly int _failFirstRequests;
    private readonly HttpStatusCode? _rangeErrorStatus;
    private readonly long? _contentRangeStart;
    private readonly bool _ignoreRangeAfterProbe;
    private readonly int? _shortBodyLength;
    private readonly long? _reportedTotal;
    private readonly bool _throwOnRequest;

    public FakeHttpHandler(
        string content,
        bool supportsRange = true,
        int failFirstRequests = 0,
        HttpStatusCode? rangeErrorStatus = null,
        long? contentRangeStart = null,
        int failFirstSegmentRequests = 0,
        bool ignoreRangeAfterProbe = false,
        int? shortBodyLength = null,
        long? reportedTotal = null,
        bool throwOnRequest = false)
        : this(
            Encoding.UTF8.GetBytes(content),
            supportsRange,
            failFirstRequests,
            rangeErrorStatus,
            contentRangeStart,
            failFirstSegmentRequests,
            ignoreRangeAfterProbe,
            shortBodyLength,
            reportedTotal,
            throwOnRequest)
    {
    }

    public FakeHttpHandler(
        byte[] content,
        bool supportsRange = true,
        int failFirstRequests = 0,
        HttpStatusCode? rangeErrorStatus = null,
        long? contentRangeStart = null,
        int failFirstSegmentRequests = 0,
        bool ignoreRangeAfterProbe = false,
        int? shortBodyLength = null,
        long? reportedTotal = null,
        bool throwOnRequest = false)
    {
        _content = content;
        _supportsRange = supportsRange;
        _failFirstRequests = failFirstRequests;
        _rangeErrorStatus = rangeErrorStatus;
        _contentRangeStart = contentRangeStart;
        _remainingSegmentFailures = failFirstSegmentRequests;
        _ignoreRangeAfterProbe = ignoreRangeAfterProbe;
        _shortBodyLength = shortBodyLength;
        _reportedTotal = reportedTotal;
        _throwOnRequest = throwOnRequest;
    }

    private readonly object _gate = new();
    private int _requestCount;
    private int _serviceUnavailableCount;
    private int _remainingSegmentFailures;

    public int RequestCount => Volatile.Read(ref _requestCount);

    // 记录所有 Range 请求头文本，保留旧断言用
    public List<string?> RangeHeaders { get; } = new();

    // 按请求顺序记录请求地址，意外请求时便于定位
    public List<string> RequestUrls { get; } = new();

    // 记录每次请求的 (路径, From, To)，供分片边界/覆盖断言使用；To 为 null 表示开放区间
    public List<RangeRequestRecord> RangeRecords { get; } = new();

    // 返回过 503 的次数，用于断言「重试确实发生过」
    public int ServiceUnavailableCount => Volatile.Read(ref _serviceUnavailableCount);

    public byte[] Content => _content;

    public readonly record struct RangeRequestRecord(string Path, long? From, long? To);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var requestCount = Interlocked.Increment(ref _requestCount);
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var range = request.Headers.Range;
        var firstRange = range?.Ranges.FirstOrDefault();
        var from = firstRange?.From;
        var to = firstRange?.To;

        // 探测请求固定是 bytes=0-0，剩余带 To 的才是真正的数据分片
        var isProbe = from == 0 && to == 0;
        var isSegment = from is not null && to is not null && !isProbe;

        lock (_gate)
        {
            RequestUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            RangeHeaders.Add(range?.ToString());
            RangeRecords.Add(new RangeRequestRecord(path, from, to));
        }

        if (_throwOnRequest)
        {
            // 离线用例一收到请求就明确失败并报出地址，避免回 503 被下载器当成可重试错误反复重试/切源
            throw new InvalidOperationException($"unexpected request: {request.RequestUri}");
        }

        if (requestCount <= _failFirstRequests)
        {
            return Task.FromResult(ServiceUnavailable(request));
        }

        if (isSegment && _ignoreRangeAfterProbe)
        {
            // 探测已经回了 206，但服务器随后又忽略 Range 回全量 200，触发 RangeUnsupportedException 回退
            return Task.FromResult(FullResponse(request));
        }

        if (isSegment
            && Volatile.Read(ref _remainingSegmentFailures) > 0
            && Interlocked.Decrement(ref _remainingSegmentFailures) >= 0)
        {
            return Task.FromResult(ServiceUnavailable(request));
        }

        if (from is { } start && start > 0 && _rangeErrorStatus is { } errorStatus)
        {
            return Task.FromResult(new HttpResponseMessage(errorStatus)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(Array.Empty<byte>()),
            });
        }

        if (from is { } rangeStart && rangeStart >= 0 && _supportsRange)
        {
            return Task.FromResult(RangeResponse(request, rangeStart, to));
        }

        return Task.FromResult(FullResponse(request));
    }

    private HttpResponseMessage ServiceUnavailable(HttpRequestMessage request)
    {
        Interlocked.Increment(ref _serviceUnavailableCount);
        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            RequestMessage = request,
            ReasonPhrase = "fake failure",
        };
    }

    // 严格按 bytes=From-To 返回对应片段；To 为 null 时返回到文件末尾
    private HttpResponseMessage RangeResponse(HttpRequestMessage request, long from, long? requestedTo)
    {
        var total = _content.Length;

        // 请求越界（超出本地内容范围）按空片段处理，交给下载器自行判定失败
        if (from >= total)
        {
            var empty = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            empty.Content.Headers.ContentRange = new ContentRangeHeaderValue(total - 1, total - 1, total);
            return empty;
        }

        var start = (int)from;
        var end = requestedTo is { } t ? (int)Math.Min(t, total - 1) : total - 1;
        if (end < start)
        {
            end = start;
        }

        var slice = _content[start..(end + 1)];
        var reportedStart = _contentRangeStart ?? start;
        var reportedTotal = _reportedTotal ?? total;

        var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(slice),
        };
        partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(reportedStart, end, reportedTotal);
        return partial;
    }

    private HttpResponseMessage FullResponse(HttpRequestMessage request)
    {
        // 短正文模式：声明完整 Content-Length，但只写一部分，模拟正文被截断
        var bodyBytes = _shortBodyLength is { } shortLength
            ? _content[..Math.Clamp(shortLength, 0, _content.Length)]
            : _content;

        var content = new ByteArrayContent(bodyBytes);

        // 错误长度模式：上报的 Content-Length 可以与实际正文长度不一致
        content.Headers.ContentLength = _reportedTotal ?? _content.Length;

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = content,
        };
    }
}
