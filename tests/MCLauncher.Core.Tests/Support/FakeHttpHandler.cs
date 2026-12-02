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

    public FakeHttpHandler(
        string content,
        bool supportsRange = true,
        int failFirstRequests = 0,
        HttpStatusCode? rangeErrorStatus = null,
        long? contentRangeStart = null)
    {
        _content = Encoding.UTF8.GetBytes(content);
        _supportsRange = supportsRange;
        _failFirstRequests = failFirstRequests;
        _rangeErrorStatus = rangeErrorStatus;
        _contentRangeStart = contentRangeStart;
    }

    private readonly object _gate = new();
    private int _requestCount;

    public int RequestCount => Volatile.Read(ref _requestCount);

    public List<string?> RangeHeaders { get; } = new();

    public byte[] Content => _content;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var requestCount = Interlocked.Increment(ref _requestCount);
        lock (_gate)
        {
            RangeHeaders.Add(request.Headers.Range?.ToString());
        }

        if (requestCount <= _failFirstRequests)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                RequestMessage = request,
                ReasonPhrase = "fake failure",
            });
        }

        var from = request.Headers.Range?.Ranges.FirstOrDefault()?.From;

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
            var slice = _content[(int)rangeStart..];
            var reportedStart = _contentRangeStart ?? rangeStart;
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(slice),
            };
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(reportedStart, _content.Length - 1, _content.Length);
            return Task.FromResult(partial);
        }

        var full = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(_content),
        };
        full.Content.Headers.ContentLength = _content.Length;
        return Task.FromResult(full);
    }
}
