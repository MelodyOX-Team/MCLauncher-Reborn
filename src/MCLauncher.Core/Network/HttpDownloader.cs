using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Utils;
using Microsoft.Win32.SafeHandles;

namespace MCLauncher.Core.Network;

public sealed class HttpDownloader : IDisposable
{
    private const int BufferSize = 64 * 1024;
    private const long ProgressByteStep = 256 * 1024;
    private const int MaxAttemptsPerCandidate = 3;
    private const int MirrorConcurrency = 4;
    private const int OfficialConcurrency = 16;

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MirrorMinInterval = TimeSpan.FromMilliseconds(100);

    // 分片太小会把文件切得过碎，单个文件最多按 1 MiB 一段拆连接
    private const long MinSegmentSize = 1024 * 1024;

    // 别在 UA 里带站点链接：BMCLAPI 的 WAF 会把带链接的 UA 当爬虫回 403。
    public const string UserAgent = "MCLauncher-Reborn/6.0";

    private readonly ILogger _log;
    private readonly HttpClient _http;
    private readonly Dictionary<string, HostGate> _hostGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gateLock = new();
    private bool _disposed;

    // 同一目标文件可能被不同批次同时下载，按规范化路径串行化，避免两个流程同时写坏 .part。
    // 用引用计数管理：最后一个使用者离开时移除并释放，避免长期运行按历史文件数累积。
    private static readonly Dictionary<string, TargetLockEntry> TargetLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object TargetLocksGate = new();

    private sealed class TargetLockEntry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private static TargetLockEntry AcquireTargetLock(string key)
    {
        lock (TargetLocksGate)
        {
            if (!TargetLocks.TryGetValue(key, out var entry))
            {
                entry = new TargetLockEntry();
                TargetLocks[key] = entry;
            }

            entry.Users++;
            return entry;
        }
    }

    private static void ReleaseTargetLock(string key, TargetLockEntry entry)
    {
        lock (TargetLocksGate)
        {
            if (--entry.Users > 0)
            {
                return;
            }

            // Users 归零说明既没有持有者也没有排队者，此时释放信号量不会影响他人。
            TargetLocks.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    public HttpDownloader(ILogger log, HttpMessageHandler? handler = null)
    {
        _log = log;

        var messageHandler = handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 32,
        };

        _http = new HttpClient(messageHandler, disposeHandler: true)
        {
            // 用逐请求/逐次读取超时，整体超时会把大文件下载掐断。
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public async Task<string> RequestStringAsync(
        string url,
        HttpMethod method,
        string? content = null,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default)
    {
        if (content is null)
        {
            return await RequestContentAsync(url, method, null, headers, ct).ConfigureAwait(false);
        }

        using var stringContent = new StringContent(
            content, System.Text.Encoding.UTF8, contentType ?? "application/json");
        return await RequestContentAsync(url, method, stringContent, headers, ct).ConfigureAwait(false);
    }

    public async Task<string> RequestContentAsync(
        string url,
        HttpMethod method,
        HttpContent? content,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default)
    {
        using var gate = await EnterHostAsync(url, ct).ConfigureAwait(false);

        using var request = new HttpRequestMessage(method, url) { Content = content };

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                _ = request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HeaderTimeout);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _log.Trace($"请求失败：{method} {url} → {(int)response.StatusCode}");
            throw new HttpApiException(response.StatusCode, body, response.ReasonPhrase, url);
        }

        return body;
    }

    public async Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default)
    {
        using var gate = await EnterHostAsync(url, ct).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HeaderTimeout);

        using var response = await _http
            .GetAsync(url, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            _log.Trace($"请求失败：GET {url} → {(int)response.StatusCode}");
            throw new HttpApiException(response.StatusCode, body, response.ReasonPhrase, url);
        }

        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    // 只确认地址可达：用 HEAD 不下载正文，避免镜像稍慢时把探测拖到超时。
    public async Task<bool> ProbeAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var gate = await EnterHostAsync(url, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Head, url);

            // 与其它请求保持一致：_http.Timeout 是无限，这里必须自己兜响应头超时，否则对端不回包会挂死。
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(HeaderTimeout);

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 响应头超时按「不可达」处理，保持 ProbeAsync 只返回 bool 的契约。
            return false;
        }
    }

    public Task<string> PostFormAsync(
        IReadOnlyDictionary<string, string> form,
        string url,
        CancellationToken ct = default) =>
        RequestStringAsync(
            url,
            HttpMethod.Post,
            string.Join("&", form.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")),
            "application/x-www-form-urlencoded",
            null,
            ct);

    public Task<string> PostJsonAsync(
        string url,
        string json,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default) =>
        RequestStringAsync(url, HttpMethod.Post, json, "application/json", headers, ct);

    public async Task<string> GetStringAsync(
        IReadOnlyList<DownloadCandidate> candidates,
        CancellationToken ct = default)
    {
        Exception? lastError = null;

        foreach (var candidate in candidates)
        {
            try
            {
                return await GetStringFromCandidateAsync(candidate, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new HttpRequestException($"所有候选源均获取失败：{DescribeCandidates(candidates)}", lastError);
    }

    public async Task<string> GetStringRaceAsync(
        IReadOnlyList<DownloadCandidate> candidates,
        CancellationToken ct = default)
    {
        if (candidates.Count == 0)
        {
            throw new ArgumentException("至少需要一个候选源", nameof(candidates));
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = candidates
            .Select(candidate => GetStringFromCandidateAsync(candidate, raceCts.Token))
            .ToList();

        Exception? lastError = null;

        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);

            try
            {
                var text = await finished.ConfigureAwait(false);
                raceCts.Cancel();
                await IgnoreRemainingAsync(tasks).ConfigureAwait(false);
                return text;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new HttpRequestException($"所有候选源均获取失败：{DescribeCandidates(candidates)}", lastError);
    }

    private async Task<string> GetStringFromCandidateAsync(DownloadCandidate candidate, CancellationToken ct)
    {
        Exception? lastError = null;

        using var gate = await EnterHostAsync(candidate.Url, ct).ConfigureAwait(false);
        for (var attempt = 1; attempt <= MaxAttemptsPerCandidate; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(HeaderTimeout);

                // 用 ResponseContentRead，让上面的超时连响应体一起覆盖；
                // HeadersRead 只保护响应头，服务端正文卡住会一直挂着。
                using var response = await _http
                    .GetAsync(candidate.Url, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                response.EnsureSuccessStatusCode();

                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                _log.Trace($"已获取 {candidate.SourceName} 文本：{candidate.Url}（{text.Length} 字符）");
                return text;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                lastError = ex;
                _log.Warn($"获取文本超时（{candidate.SourceName} 第 {attempt}/{MaxAttemptsPerCandidate} 次）：{candidate.Url}");
                if (attempt < MaxAttemptsPerCandidate)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsPermanentClientError(ex))
            {
                lastError = ex;
                _log.Info($"获取文本失败（{candidate.SourceName}，HTTP {ex.StatusCode}，不再重试）：{candidate.Url}");
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _log.Warn($"获取文本失败（{candidate.SourceName} 第 {attempt}/{MaxAttemptsPerCandidate} 次）：{candidate.Url}", ex);
                if (attempt < MaxAttemptsPerCandidate)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
                }
            }
        }

        throw lastError ?? new HttpRequestException($"获取文本失败：{candidate.Url}");
    }

    private static async Task IgnoreRemainingAsync(IEnumerable<Task> tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<DownloadOutcome> DownloadAsync(
        IReadOnlyList<DownloadCandidate> candidates,
        string targetPath,
        FileChecker checker,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default,
        int maxConnections = 1)
    {
        var key = PathUtil.Normalize(targetPath);
        var entry = AcquireTargetLock(key);
        var acquired = false;

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            return await DownloadCoreAsync(candidates, targetPath, checker, progress, ct, maxConnections)
                .ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                entry.Semaphore.Release();
            }

            ReleaseTargetLock(key, entry);
        }
    }

    private async Task<DownloadOutcome> DownloadCoreAsync(
        IReadOnlyList<DownloadCandidate> candidates,
        string targetPath,
        FileChecker checker,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default,
        int maxConnections = 1)
    {
        if (checker.Check(targetPath))
        {
            var size = checker.Size >= 0 ? checker.Size : 0;
            progress?.Report(new DownloadProgress(size, checker.Size >= 0 ? size : -1));
            return DownloadOutcome.AlreadyPresent();
        }

        Exception? lastError = null;
        var attempts = 0;
        var abort = false;

        foreach (var candidate in candidates)
        {
            // 有空闲连接时先尝试把同一个文件切成多段并行下载
            if (maxConnections > 1)
            {
                attempts++;
                try
                {
                    if (await TryDownloadSegmentedAsync(
                            candidate, targetPath, checker, maxConnections, progress, ct)
                        .ConfigureAwait(false))
                    {
                        _log.Trace(
                            $"分片下载成功（{candidate.SourceName}，{maxConnections} 连接）：{targetPath}");
                        return new DownloadOutcome(true, false, attempts, candidate.SourceName, null);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (TargetFileBusyException ex)
                {
                    // 内容已经下好并校验通过，只是搬不进目标文件；换源重下没有意义，直接收工。
                    lastError = ex;
                    abort = true;
                    _log.Warn($"分片已下载完成，但目标文件无法写入：{Path.GetFileName(targetPath)}", ex);
                    break;
                }
                catch (RangeUnsupportedException)
                {
                    _log.Info(
                        $"{candidate.SourceName} 不支持分片下载，改用单连接：{Path.GetFileName(targetPath)}");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _log.Warn(
                        $"分片下载失败（{candidate.SourceName}，文件 {Path.GetFileName(targetPath)}）：{ex.Message}");
                }
            }

            using var gate = await EnterHostAsync(candidate.Url, ct).ConfigureAwait(false);

            for (var attempt = 1; attempt <= MaxAttemptsPerCandidate; attempt++)
            {
                attempts++;
                try
                {
                    await DownloadFromCandidateAsync(candidate, targetPath, checker, progress, ct).ConfigureAwait(false);
                    _log.Trace($"下载成功（{candidate.SourceName}）：{targetPath}");
                    return new DownloadOutcome(true, false, attempts, candidate.SourceName, null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (TargetFileBusyException ex)
                {
                    lastError = ex;
                    abort = true;
                    _log.Warn($"文件已下载完成，但目标文件无法写入：{Path.GetFileName(targetPath)}", ex);
                    break;
                }
                catch (HttpRequestException ex) when (IsPermanentClientError(ex))
                {
                    // 4xx 重试没用，换下一个候选源。
                    lastError = ex;
                    _log.Info(
                        $"下载失败（{candidate.SourceName}，HTTP {ex.StatusCode}，不再重试，文件 {Path.GetFileName(targetPath)}）");
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _log.Warn(
                        $"下载失败（{candidate.SourceName} 第 {attempt}/{MaxAttemptsPerCandidate} 次，文件 {Path.GetFileName(targetPath)}）",
                        ex);

                    // 校验失败多半是源文件本身不完整/被替换，同一源再下一次没意义，最多重试一次后换源。
                    var checksumFailure = ex is InvalidDataException
                                          && ex.Message.StartsWith("校验不通过", StringComparison.Ordinal);
                    if (checksumFailure && attempt >= 2)
                    {
                        break;
                    }

                    if (attempt < MaxAttemptsPerCandidate)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
                    }
                }
            }

            if (abort)
            {
                break;
            }
        }

        return DownloadOutcome.Failed(attempts, lastError?.Message ?? "无可用候选源");
    }

    // 探测服务器是否支持 Range，并拿到远端文件总长度。
    private async Task<long?> ProbeRangeAsync(
        DownloadCandidate candidate,
        FileChecker checker,
        CancellationToken ct)
    {
        using var gate = await EnterHostAsync(candidate.Url, ct).ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.Url);
        request.Headers.Range = new RangeHeaderValue(0, 0);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HeaderTimeout);

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
            .ConfigureAwait(false);

        // 回 200 说明服务器忽略了 Range，分片下载没法做。
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return null;
        }

        InspectBmclapiHashHint(response, checker);
        return response.Content.Headers.ContentRange?.Length;
    }

    // 把文件切成 maxConnections 段，每段一个连接并行写同一个 .part。
    // 返回 false 表示这个源/文件不适合分片，交给单连接流程处理。
    private async Task<bool> TryDownloadSegmentedAsync(
        DownloadCandidate candidate,
        string targetPath,
        FileChecker checker,
        int maxConnections,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        // 已知文件太小时分片只会增加请求数
        if (checker.Size >= 0 && checker.Size < MinSegmentSize * 2)
        {
            return false;
        }

        var total = await ProbeRangeAsync(candidate, checker, ct).ConfigureAwait(false);
        if (total is not > 0)
        {
            return false;
        }

        if (checker.Size >= 0 && checker.Size != total.Value)
        {
            return false;
        }

        var segmentCount = (int)Math.Min(
            maxConnections,
            Math.Max(1L, (total.Value + MinSegmentSize - 1) / MinSegmentSize));

        if (segmentCount < 2)
        {
            return false;
        }

        var partPath = targetPath + ".part";
        PathUtil.EnsureParentDirectory(targetPath);

        // 上次可能已经完整下载或下了一部分：完整且校验通过就直接复用。
        // 但 .part 是预分配过的，进程被强杀会留下「长度正确、内容有空洞」的文件，
        // 只有存在哈希时校验才能证明内容完整；Size-only 只比长度，无法识别预分配的空洞内容。
        if (File.Exists(partPath))
        {
            var hasHash = !string.IsNullOrWhiteSpace(checker.Sha1)
                          || !string.IsNullOrWhiteSpace(checker.Sha256);
            var lengthMatches = new FileInfo(partPath).Length == total.Value;

            if (hasHash && lengthMatches && checker.Check(partPath))
            {
                await CommitPartFileAsync(partPath, targetPath).ConfigureAwait(false);
                progress?.Report(new DownloadProgress(total.Value, total.Value));
                return true;
            }

            if (checker.HasConstraint && !lengthMatches)
            {
                // 有约束但长度不足，交给单连接流程续传，不能无脑删掉重下。
                return false;
            }

            // 无法验证的完整长度 .part 不可复用：Size-only/ExistenceOnly 无法识别预分配空洞，
            // 哈希存在但校验失败也不能从末尾续传，一律删掉重新分片下载。
            TryDelete(partPath);
        }

        try
        {
            using (var handle = File.OpenHandle(
                       partPath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous))
            {
                RandomAccess.SetLength(handle, total.Value);

                var reporter = new SegmentProgressReporter(progress, total.Value);
                var tasks = new Task[segmentCount];
                var baseLength = total.Value / segmentCount;
                var remainder = total.Value % segmentCount;
                long start = 0;

                for (var index = 0; index < segmentCount; index++)
                {
                    var length = baseLength + (index < remainder ? 1 : 0);
                    var segmentStart = start;
                    var segmentEnd = start + length - 1;
                    start += length;

                    tasks[index] = DownloadSegmentAsync(candidate, handle, segmentStart, segmentEnd, reporter, ct);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
                reporter.Finish();
            }

            var actualLength = new FileInfo(partPath).Length;
            if (actualLength != total.Value)
            {
                throw new InvalidDataException($"下载不完整：期望 {total.Value} 字节，实际 {actualLength} 字节");
            }

            if (!checker.Check(partPath))
            {
                throw new InvalidDataException($"校验不通过：期望 {checker}，实际 {GetLengthText(partPath)}");
            }

            await CommitPartFileAsync(partPath, targetPath).ConfigureAwait(false);
            progress?.Report(new DownloadProgress(total.Value, total.Value));
            return true;
        }
        catch (TargetFileBusyException)
        {
            // 内容已完整且校验通过，只是目标文件被占用：保留分片，下次直接复用。
            throw;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    private async Task DownloadSegmentAsync(
        DownloadCandidate candidate,
        SafeFileHandle handle,
        long start,
        long end,
        SegmentProgressReporter reporter,
        CancellationToken ct)
    {
        // 每个分片单独占一个主机连接名额
        using var gate = await EnterHostAsync(candidate.Url, ct).ConfigureAwait(false);

        var offset = start;
        Exception? lastError = null;

        for (var attempt = 1; attempt <= MaxAttemptsPerCandidate; attempt++)
        {
            try
            {
                offset = await DownloadSegmentAttemptAsync(candidate, handle, offset, end, reporter, ct)
                    .ConfigureAwait(false);

                if (offset == end + 1)
                {
                    return;
                }

                throw new InvalidDataException($"分片下载不完整：期望到 {end}，实际停在 {offset - 1}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (RangeUnsupportedException)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsPermanentClientError(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < MaxAttemptsPerCandidate)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
                }
            }
        }

        throw lastError ?? new HttpRequestException("分片下载失败");
    }

    private async Task<long> DownloadSegmentAttemptAsync(
        DownloadCandidate candidate,
        SafeFileHandle handle,
        long offset,
        long end,
        SegmentProgressReporter reporter,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.Url);
        request.Headers.Range = new RangeHeaderValue(offset, end);

        HttpResponseMessage response;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerCts.CancelAfter(HeaderTimeout);
            response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.OK)
            {
                throw new RangeUnsupportedException();
            }

            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);
            }

            var range = response.Content.Headers.ContentRange;
            if (range?.From is { } actualStart && actualStart != offset)
            {
                throw new InvalidDataException($"分片起点不一致：期望 {offset}，响应 {actualStart}");
            }

            var position = offset;

            // 记录本次尝试已计入全局进度的字节数，失败重试前回滚，避免进度虚高
            var written = 0L;
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                while (position <= end)
                {
                    var want = (int)Math.Min(BufferSize, end - position + 1);
                    var read = await ReadWithTimeoutAsync(stream, buffer.AsMemory(0, want), readCts, ct)
                        .ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), position, ct)
                        .ConfigureAwait(false);
                    position += read;
                    written += read;
                    reporter.Add(read);
                }
            }
            catch
            {
                // 重试会从上次成功的 offset 重新下载这段数据，先扣掉已上报的进度
                reporter.Rollback(written);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return position;
        }
    }

    private async Task DownloadFromCandidateAsync(
        DownloadCandidate candidate,
        string targetPath,
        FileChecker checker,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        var partPath = targetPath + ".part";
        PathUtil.EnsureParentDirectory(targetPath);

        var existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.Url);

        // 禁用压缩：Accept-Encoding 协商后 Content-Length 会变成压缩后长度，截断校验就不可靠了
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));

        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }

        HttpResponseMessage response;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerCts.CancelAfter(HeaderTimeout);
            response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }

        using (response)
        {
            // 本地分片比远端文件还长（远端换过文件）会吃到 416。
            // 但分片也可能是上一轮"已经下完、只是没搬进目标文件"的完整文件，先校验再决定丢弃。
            if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // ExistenceOnly 的 Check 恒真、Size-only 只比长度，都不能证明分片内容正确：
                // 预分配过的空洞分片长度同样正确。只有带哈希的校验通过才允许直接落盘。
                var hasHash = !string.IsNullOrWhiteSpace(checker.Sha1)
                              || !string.IsNullOrWhiteSpace(checker.Sha256);
                if (hasHash && checker.Check(partPath))
                {
                    _log.Info(
                        $"{candidate.SourceName} 回 416，但本地分片已通过校验，直接落盘：{Path.GetFileName(targetPath)}");
                    await CommitPartFileAsync(partPath, targetPath).ConfigureAwait(false);
                    progress?.Report(new DownloadProgress(
                        File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0, checker.Size));
                    return;
                }

                // 416 是正常的恢复路径：删掉分片后重下即可，不要用 Warn 制造"下载失败"的错觉。
                _log.Info($"{candidate.SourceName} 拒绝了续传范围（416），将丢弃本地分片重新下载");
                TryDelete(partPath);
                var cleared = !File.Exists(partPath);
                throw new HttpRequestException(
                    cleared
                        ? "HTTP 416：断点续传范围无效，已重置本地分片"
                        : "HTTP 416：断点续传范围无效，本地分片删除失败");
            }

            // 回 200 说明服务端根本不支持续传，已下载的分片作废，从头下。
            if (existing > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                _log.Trace($"{candidate.SourceName} 不支持断点续传，丢弃已下载的 {existing} 字节");
                existing = 0;
                TryDelete(partPath);
            }

            if (response.StatusCode is not HttpStatusCode.OK and not HttpStatusCode.PartialContent)
            {
                throw new HttpRequestException(
                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);
            }

            // 206 必须从本地已有长度接着写，否则拼出来的文件是坏的。
            if (existing > 0 && response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (range?.From is not { } from || from != existing)
                {
                    TryDelete(partPath);
                    throw new InvalidDataException(
                        $"续传起点不一致：期望 {existing}，实际 {range?.From?.ToString() ?? "未知"}");
                }

                if (range.Length is { } remoteLength && checker.Size >= 0 && remoteLength != checker.Size)
                {
                    TryDelete(partPath);
                    throw new InvalidDataException(
                        $"远端文件长度与期望不符：期望 {checker.Size}，实际 {remoteLength}");
                }
            }

            InspectBmclapiHashHint(response, checker);

            var contentLength = response.Content.Headers.ContentLength;
            var totalBytes = contentLength is { } len ? len + existing : -1;

            long received;
            await using (var httpStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                             partPath,
                             existing > 0 ? FileMode.Append : FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             BufferSize,
                             FileOptions.Asynchronous))
            {
                received = await CopyWithProgressAsync(httpStream, fileStream, existing, totalBytes, progress, ct).ConfigureAwait(false);
                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            // 对端可能在正文传完前就断开，总长已知时必须确认收全，不然截断文件会被 ExistenceOnly 当成成功。
            if (totalBytes >= 0 && received != totalBytes)
            {
                TryDelete(partPath);
                throw new InvalidDataException($"下载不完整：期望 {totalBytes} 字节，实际收到 {received} 字节");
            }

            // chunked 且没有 Content-Length 时无法确认「传完」还是「对端提前断开」，
            // 没有哈希/长度约束就不能把 ExistenceOnly 判成功。
            if (totalBytes < 0 && !checker.HasConstraint)
            {
                TryDelete(partPath);
                throw new InvalidDataException("无法确认下载完整性：远端未提供长度，且没有可校验的哈希或长度");
            }
        }

        if (!checker.Check(partPath))
        {
            var actual = GetLengthText(partPath);
            TryDelete(partPath);
            throw new InvalidDataException($"校验不通过：期望 {checker}，实际 {actual}");
        }

        await CommitPartFileAsync(partPath, targetPath).ConfigureAwait(false);
        progress?.Report(new DownloadProgress(File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0, checker.Size));
    }

    // 下载完成后的落盘：目标文件可能被游戏本体或杀毒软件占用。
    // 这里只重试"移动"本身——把它混进网络重试会导致 416 分支删掉已校验完整的分片、整文件重下。
    private static async Task CommitPartFileAsync(string partPath, string targetPath)
    {
        const int maxAttempts = 4;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(partPath, targetPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= maxAttempts)
                {
                    throw new TargetFileBusyException(
                        $"下载已完成，但目标文件无法写入（可能被其它程序占用）：{targetPath}", ex);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt)).ConfigureAwait(false);
            }
        }
    }

    // 落盘阶段的不可重试错误：内容已经下好并通过校验，换源重下没有意义。
    private sealed class TargetFileBusyException : IOException
    {
        public TargetFileBusyException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    private async Task<long> CopyWithProgressAsync(
        Stream source,
        Stream destination,
        long alreadyBytes,
        long totalBytes,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var received = alreadyBytes;
            var lastReportedBytes = alreadyBytes;
            var lastReportAt = Stopwatch.GetTimestamp();

            progress?.Report(new DownloadProgress(received, totalBytes));

            while (true)
            {
                var read = await ReadWithTimeoutAsync(source, buffer.AsMemory(0, BufferSize), readCts, ct)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                var elapsed = Stopwatch.GetElapsedTime(lastReportAt);
                if (received - lastReportedBytes >= ProgressByteStep || elapsed >= ProgressInterval)
                {
                    progress?.Report(new DownloadProgress(received, totalBytes));
                    lastReportedBytes = received;
                    lastReportAt = Stopwatch.GetTimestamp();
                }
            }

            progress?.Report(new DownloadProgress(received, totalBytes));
            return received;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<int> ReadWithTimeoutAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationTokenSource readCts,
        CancellationToken ct)
    {
        // 复用同一个 CTS：每次读之前重置截止时间，避免每个数据块都新建 CTS 与定时器。
        readCts.CancelAfter(ReadTimeout);

        try
        {
            return await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"读取超时：{ReadTimeout.TotalSeconds:0} 秒内没有收到数据");
        }
    }

    // BMCLAPI 会在 X-BMCLAPI-Hash 里回传真实 SHA-1，对不上只告警，最终以本地校验为准。
    private void InspectBmclapiHashHint(HttpResponseMessage response, FileChecker checker)
    {
        if (!response.Headers.TryGetValues("X-BMCLAPI-Hash", out var values))
        {
            return;
        }

        var hint = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(hint) || hint.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(checker.Sha1))
        {
            _log.Trace($"BMCLAPI 回传哈希：{hint}");
            return;
        }

        if (string.Equals(hint, checker.Sha1, StringComparison.OrdinalIgnoreCase))
        {
            _log.Trace($"BMCLAPI 哈希命中：{hint}");
        }
        else
        {
            _log.Warn($"BMCLAPI 回传哈希与期望不符（回传 {hint}，期望 {checker.Sha1}），将以本地校验结果为准");
        }
    }

    private async Task<IDisposable> EnterHostAsync(string url, CancellationToken ct)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "unknown";

        HostGate gate;
        lock (_gateLock)
        {
            if (!_hostGates.TryGetValue(host, out gate!))
            {
                var concurrency = DownloadSourceResolver.IsOfficialHost(host) ? OfficialConcurrency : MirrorConcurrency;
                var interval = DownloadSourceResolver.IsOfficialHost(host) ? TimeSpan.Zero : MirrorMinInterval;
                gate = new HostGate(concurrency, interval);
                _hostGates[host] = gate;
            }
        }

        return await gate.EnterAsync(ct).ConfigureAwait(false);
    }

    private static bool IsPermanentClientError(HttpRequestException exception) =>
        exception.StatusCode is { } status
        && (int)status >= 400
        && (int)status < 500
        && status is not HttpStatusCode.RequestTimeout
        && status is not HttpStatusCode.TooManyRequests;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string GetLengthText(string path)
    {
        try
        {
            return File.Exists(path) ? $"{new FileInfo(path).Length} 字节" : "文件不存在";
        }
        catch (IOException)
        {
            return "无法读取";
        }
    }

    private static string DescribeCandidates(IReadOnlyList<DownloadCandidate> candidates) =>
        string.Join("；", candidates.Select(c => c.ToString()));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
    }

    // 多个分片并发写入时汇总进度，节流规则和单连接保持一致。
    private sealed class SegmentProgressReporter
    {
        private readonly IProgress<DownloadProgress>? _progress;
        private readonly long _total;
        private readonly object _gate = new();
        private long _received;
        private long _reported;
        private long _lastTicks;

        public SegmentProgressReporter(IProgress<DownloadProgress>? progress, long total)
        {
            _progress = progress;
            _total = total;
            _lastTicks = Stopwatch.GetTimestamp();
        }

        public void Add(long bytes)
        {
            var received = Interlocked.Add(ref _received, bytes);
            if (_progress is null)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (received - _reported < ProgressByteStep
                    && Stopwatch.GetElapsedTime(_lastTicks, now) < ProgressInterval)
                {
                    return;
                }

                _reported = received;
                _lastTicks = now;

                // 在锁内上报，避免并发分片把较小的进度值后报出去
                _progress.Report(new DownloadProgress(received, _total));
            }
        }

        public void Rollback(long bytes)
        {
            if (bytes > 0)
            {
                Interlocked.Add(ref _received, -bytes);
            }
        }

        public void Finish() => _progress?.Report(new DownloadProgress(_total, _total));
    }

    private sealed class RangeUnsupportedException : Exception
    {
        public RangeUnsupportedException()
            : base("服务器忽略了 Range 请求，无法分片下载")
        {
        }
    }

    private sealed class HostGate
    {
        private readonly SemaphoreSlim _semaphore;
        private readonly long _minIntervalTicks;
        private long _nextAllowedTicks;

        public HostGate(int maxConcurrency, TimeSpan minInterval)
        {
            _semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            _minIntervalTicks = minInterval.Ticks;
        }

        public async Task<IDisposable> EnterAsync(CancellationToken ct)
        {
            // 先原子抢占限速时隙再排队等连接名额，避免持名额空等把并发卡死
            while (_minIntervalTicks > 0)
            {
                var now = DateTime.UtcNow.Ticks;
                var next = Interlocked.Read(ref _nextAllowedTicks);
                if (now >= next)
                {
                    if (Interlocked.CompareExchange(ref _nextAllowedTicks, now + _minIntervalTicks, next) == next)
                    {
                        break;
                    }

                    continue;
                }

                var wait = TimeSpan.FromTicks(Math.Min(next - now, TimeSpan.TicksPerMillisecond * 500));
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            await _semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(_semaphore);
        }

        private sealed class Releaser : IDisposable
        {
            private SemaphoreSlim? _semaphore;

            public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

            public void Dispose()
            {
                _semaphore?.Release();
                _semaphore = null;
            }
        }
    }
}
