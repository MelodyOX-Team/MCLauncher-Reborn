using System.Collections.Concurrent;
using System.Diagnostics;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Network;

public sealed class DownloadRequest
{
    public required string Name { get; init; }

    public required IReadOnlyList<DownloadCandidate> Candidates { get; init; }

    public required string TargetPath { get; init; }

    public FileChecker Checker { get; init; } = FileChecker.ExistenceOnly;

    public bool Optional { get; init; }
}

public readonly record struct DownloadFailure(string Name, string TargetPath, string Error);

public sealed class DownloadBatchResult
{
    public int Total { get; init; }

    public int Completed { get; init; }

    public int Skipped { get; init; }

    public int Failed { get; init; }

    public IReadOnlyList<DownloadFailure> Failures { get; init; } = Array.Empty<DownloadFailure>();

    public bool Success => Failures.Count == 0;
}

public sealed class DownloadBatch
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromMilliseconds(400);

    private const int MaxActiveFiles = 5;

    private readonly HttpDownloader _downloader;
    private readonly ILogger _log;

    public DownloadBatch(HttpDownloader downloader, ILogger log)
    {
        _downloader = downloader;
        _log = log;
    }

    public async Task<DownloadBatchResult> RunAsync(
        IReadOnlyList<DownloadRequest> requests,
        int maxParallel = 8,
        IProgress<DownloadBatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        // 同一个目标可能被好几条路径要求，并发写同一个 .part 会互相破坏，按规范化路径只留一条。
        requests = requests
            .GroupBy(request => PathUtil.Normalize(request.TargetPath), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        if (requests.Count == 0)
        {
            return new DownloadBatchResult();
        }

        var total = requests.Count;
        var totalBytes = requests.Sum(r => r.Checker.Size > 0 ? r.Checker.Size : 0);
        var connections = PlanConnections(requests, Math.Max(1, maxParallel));

        var completed = 0;
        var skipped = 0;
        var failed = 0;
        long downloadedBytes = 0;
        var failures = new ConcurrentQueue<DownloadFailure>();

        // 用字典+锁而不用 ConcurrentDictionary：后者并发枚举时可能读到已移除的空值。
        var active = new Dictionary<int, ActiveFile>();
        var activeLock = new object();
        var activeSequence = 0;

        // 上报状态必须跟着本次 RunAsync 走，不然并发两批时会互相覆盖节流时间和速度窗口。
        var reportState = new ReportState();

        Report(progress, total, 0, 0, 0, totalBytes, 0, null, null, "开始下载", force: true, reportState);

        _log.Info($"开始批量下载：共 {total} 个文件，并发 {maxParallel}");

        var multiConnection = requests
            .Select((request, index) => (request.Name, Connections: connections[index]))
            .Where(item => item.Connections > 1)
            .ToList();

        if (multiConnection.Count > 0)
        {
            _log.Info("空闲线程分配给大文件："
                      + string.Join("，", multiConnection.Select(item => $"{item.Name}×{item.Connections}")));
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, requests.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallel), CancellationToken = ct },
            async (index, token) =>
            {
                var request = requests[index];
                var fileConnections = connections[index];
                long localReported = 0;
                var slot = Interlocked.Increment(ref activeSequence);
                var entry = new ActiveFile(request.Name, request.Checker.Size);
                lock (activeLock)
                {
                    active[slot] = entry;
                }

                var fileProgress = new InlineProgress<DownloadProgress>(p =>
                {
                    if (p.TotalBytes > 0)
                    {
                        Volatile.Write(ref entry.TotalBytes, p.TotalBytes);
                    }

                    var delta = p.BytesReceived - localReported;
                    if (delta != 0)
                    {
                        localReported = p.BytesReceived;
                        Volatile.Write(ref entry.BytesReceived, p.BytesReceived);
                        Interlocked.Add(ref downloadedBytes, delta);
                    }

                    Report(progress, total, Volatile.Read(ref completed), Volatile.Read(ref skipped), Volatile.Read(ref failed),
                        totalBytes, Interlocked.Read(ref downloadedBytes), active, activeLock, request.Name, force: false,
                        reportState);
                });

                DownloadOutcome outcome;
                try
                {
                    outcome = await _downloader
                        .DownloadAsync(
                            request.Candidates,
                            request.TargetPath,
                            request.Checker,
                            fileProgress,
                            token,
                            fileConnections)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    outcome = DownloadOutcome.Failed(0, ex.Message);
                }
                finally
                {
                    lock (activeLock)
                    {
                        active.Remove(slot);
                    }
                }

                if (outcome.Success)
                {
                    if (outcome.Skipped)
                    {
                        // DownloadAsync 判「已存在」时已经通过进度回调加过一次体积，这里别再重复计。
                        Interlocked.Increment(ref skipped);
                    }
                    else
                    {
                        Interlocked.Increment(ref completed);
                    }
                }
                else if (request.Optional)
                {
                    _log.Warn($"可选文件下载失败（已忽略）：{request.Name} —— {outcome.Error}");
                    Interlocked.Increment(ref skipped);
                }
                else
                {
                    failures.Enqueue(new DownloadFailure(request.Name, request.TargetPath, outcome.Error ?? "未知错误"));
                    Interlocked.Increment(ref failed);
                }

                Report(progress, total, Volatile.Read(ref completed), Volatile.Read(ref skipped), Volatile.Read(ref failed),
                    totalBytes, Interlocked.Read(ref downloadedBytes), active, activeLock, request.Name, force: true,
                    reportState);
            }).ConfigureAwait(false);

        var result = new DownloadBatchResult
        {
            Total = total,
            Completed = completed,
            Skipped = skipped,
            Failed = failed,
            Failures = failures.ToArray(),
        };

        if (result.Success)
        {
            _log.Info($"批量下载完成：共 {total}，新下载 {completed}，已存在 {skipped}");
        }
        else
        {
            _log.Warn($"批量下载存在失败：共 {total}，失败 {failed}");
            foreach (var failure in result.Failures)
            {
                _log.Warn($"  失败文件：{failure.Name} -> {failure.TargetPath}（{failure.Error}）");
            }
        }

        return result;
    }

    // 文件数够用时一个文件占一条连接；文件数不足时把空闲连接按文件大小分给最大的文件，
    // 让一个大文件用多条连接并行下载（分片写入由 HttpDownloader 处理）。
    private static int[] PlanConnections(IReadOnlyList<DownloadRequest> requests, int maxConnections)
    {
        var connections = new int[requests.Count];
        if (requests.Count == 0)
        {
            return connections;
        }

        Array.Fill(connections, 1);

        var spare = maxConnections - requests.Count;
        if (spare <= 0)
        {
            return connections;
        }

        var sizes = requests.Select(request => Math.Max(0, request.Checker.Size)).ToArray();
        if (sizes.All(size => size == 0))
        {
            // 都不知道大小就平均分
            for (var index = 0; index < spare; index++)
            {
                connections[index % connections.Length]++;
            }

            return connections;
        }

        // 每次把下一条连接给「单个连接要扛的数据量」最大的文件，
        // 最终连接数大致和文件大小成正比，大文件优先拿到空闲线程。
        for (var index = 0; index < spare; index++)
        {
            var target = 0;
            var best = double.MinValue;

            for (var file = 0; file < connections.Length; file++)
            {
                var score = (double)sizes[file] / connections[file];
                if (score > best)
                {
                    best = score;
                    target = file;
                }
            }

            connections[target]++;
        }

        return connections;
    }

    private static IReadOnlyList<DownloadFileProgress> SnapshotActive(
        Dictionary<int, ActiveFile> active,
        object activeLock)
    {
        lock (activeLock)
        {
            if (active.Count == 0)
            {
                return Array.Empty<DownloadFileProgress>();
            }

            return active
                .OrderBy(pair => pair.Key)
                .Take(MaxActiveFiles)
                .Select(pair => new DownloadFileProgress(
                    pair.Value.Name,
                    Volatile.Read(ref pair.Value.BytesReceived),
                    Volatile.Read(ref pair.Value.TotalBytes)))
                .ToArray();
        }
    }

    private void Report(
        IProgress<DownloadBatchProgress>? progress,
        int total,
        int completed,
        int skipped,
        int failed,
        long totalBytes,
        long downloadedBytes,
        Dictionary<int, ActiveFile>? active,
        object? activeLock,
        string? current,
        bool force,
        ReportState state)
    {
        if (progress is null)
        {
            return;
        }

        lock (state.Gate)
        {
            var now = Stopwatch.GetTimestamp();

            if (!force)
            {
                var last = state.LastReportTicks;
                if (last != 0 && Stopwatch.GetElapsedTime(last, now) < ReportInterval)
                {
                    return;
                }
            }

            state.LastReportTicks = now;

            if (state.SpeedWindowTicks == 0)
            {
                state.SpeedWindowTicks = now;
                state.SpeedWindowBytes = downloadedBytes;
            }
            else
            {
                var elapsed = Stopwatch.GetElapsedTime(state.SpeedWindowTicks, now);
                if (elapsed >= SpeedWindow)
                {
                    var delta = Math.Max(0, downloadedBytes - state.SpeedWindowBytes);
                    state.LastSpeed = delta / elapsed.TotalSeconds;
                    state.SpeedWindowTicks = now;
                    state.SpeedWindowBytes = downloadedBytes;
                }
            }

            var activeFiles = active is null || activeLock is null
                ? Array.Empty<DownloadFileProgress>()
                : SnapshotActive(active, activeLock);

            progress.Report(new DownloadBatchProgress
            {
                Total = total,
                Completed = completed,
                Skipped = skipped,
                Failed = failed,
                TotalBytes = totalBytes,
                DownloadedBytes = downloadedBytes,
                Current = current,
                ActiveFiles = activeFiles,
                BytesPerSecond = state.LastSpeed,
            });
        }
    }

    private sealed class ReportState
    {
        public object Gate { get; } = new();

        public long LastReportTicks;

        public long SpeedWindowTicks;

        public long SpeedWindowBytes;

        public double LastSpeed;
    }

    private sealed class ActiveFile
    {
        public ActiveFile(string name, long totalBytes)
        {
            Name = name;
            TotalBytes = totalBytes;
        }

        public string Name { get; }

        public long TotalBytes;

        public long BytesReceived;
    }
}
