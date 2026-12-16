using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Connect;

public enum FrpStatusKind
{
    Idle,
    Downloading,
    Starting,
    Running,
    AuthFailed,
    TunnelOffline,
    Error,
    Stopped,
}

public sealed class FrpState
{
    public FrpStatusKind Status { get; init; }

    public string? RemoteAddress { get; init; }

    public IReadOnlyDictionary<int, string> RemoteAddresses { get; init; } = new Dictionary<int, string>();

    public string Message { get; init; } = string.Empty;

    public int RunningTunnelCount { get; init; }

    public IReadOnlyList<string> Logs { get; init; } = Array.Empty<string>();
}

public sealed class FrpService : IDisposable
{
    private const string FrpcUrl =
        "https://nya.globalslb.net/natfrp/client/frpc/0.51.0-sakura-14/frpc_windows_amd64.exe";

    private const string FrpcSha256 = "b705262edad9f0de04b38f342e811e9d97d0beada75edab3f790e105dcfb5234";

    private const long FrpcSize = 14_133_248;

    private const int MaxLogLines = 300;

    private static readonly Regex AnsiPattern = new(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    private static readonly Regex AddressPattern = new(
        @"(?<host>(?:[a-z0-9-]+\.)+[a-z0-9-]+)\s*:\s*(?<port>\d{1,5})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KnownHostPattern = new(
        @"(?:[\w-]+\.)*(?:natfrp\.cloud|nyatwork\.cn|frp-hub\.com|frp\.com|frp\.net)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ContextPattern = new(
        @"需要输\s*IP\s*[:：]\s*端口|远程地址|remote address|(?:电信|联通|移动)\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger _log;
    private readonly string _directory;
    private readonly HttpDownloader _downloader;
    private readonly bool _ownsDownloader;
    private readonly string _expectedSha256;
    private readonly long _expectedSize;
    private readonly List<string> _logs = new();
    private readonly object _logLock = new();
    private readonly JobObject _job;

    private readonly object _processLock = new();

    // 同一时间只允许一次启动或停止流程修改进程集合与整体状态，避免停止后又被拉起。
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private readonly Dictionary<string, Process> _processes = new();

    private readonly Dictionary<int, string> _remoteAddresses = new();

    // 最近一次由日志解析出的具体终态，进程退出后优先保留给用户看。
    private FrpStatusKind? _lastTerminalStatus;

    private FrpState _state = new() { Status = FrpStatusKind.Idle, Message = "尚未启动" };
    private int _epoch;
    private bool _binaryVerified;

    public FrpService(
        ILogger log,
        string configDirectory,
        HttpDownloader? downloader = null,
        string? expectedSha256 = null,
        long expectedSize = 0)
    {
        _log = log;
        _directory = Path.Combine(configDirectory, "frp");
        _downloader = downloader ?? new HttpDownloader(log);
        _ownsDownloader = downloader is null;
        _expectedSha256 = expectedSha256 ?? FrpcSha256;
        _expectedSize = expectedSize > 0 ? expectedSize : FrpcSize;
        _job = new JobObject();
    }

    public FrpState State => _state;

    public event EventHandler<FrpState>? StateChanged;

    public event EventHandler<string>? LogReceived;

    public string BinaryPath => Path.Combine(_directory, "frpc.exe");

    public bool IsBinaryReady()
    {
        if (_binaryVerified) return File.Exists(BinaryPath);

        if (!File.Exists(BinaryPath)
            || !IsLikelyFrpc(BinaryPath)
            || !HashUtil.VerifySha256(BinaryPath, _expectedSha256))
        {
            return false;
        }

        _binaryVerified = true;
        return true;
    }

    public async Task EnsureBinaryAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        var path = BinaryPath;
        if (IsBinaryReady()) return;

        Directory.CreateDirectory(_directory);

        SetStateSafe(new FrpState
        {
            Status = FrpStatusKind.Downloading,
            Message = "正在下载樱花穿透官方客户端…",
            Logs = SnapshotLogs(),
        });
        log?.Invoke("正在下载樱花穿透官方客户端…");

        try
        {
            if (File.Exists(path)) TryDelete(path);
            _binaryVerified = false;

            var outcome = await _downloader
                .DownloadAsync(
                    new[] { new DownloadCandidate(FrpcUrl, "SakuraFrp 官方") },
                    path,
                    FileChecker.OfSize(_expectedSize),
                    null,
                    ct)
                .ConfigureAwait(false);

            if (!outcome.Success)
            {
                throw new InvalidDataException(outcome.Error ?? "下载没有成功");
            }

            if (!IsLikelyFrpc(path) || !HashUtil.VerifySha256(path, _expectedSha256))
            {
                TryDelete(path);
                throw new InvalidDataException("frpc 完整性校验失败（SHA-256 与固定值不符）");
            }

            _binaryVerified = true;
            log?.Invoke("frpc 下载完成");
            _log.Info($"frpc 已就绪：{path}");

            SetStateSafe(new FrpState
            {
                Status = FrpStatusKind.Idle,
                Message = "frpc 已就绪",
                Logs = SnapshotLogs(),
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(path);
            SetStateSafe(new FrpState
            {
                Status = FrpStatusKind.Error,
                Message = "frpc 下载已取消",
                Logs = SnapshotLogs(),
            });
            throw;
        }
        catch (Exception ex) when (ex is IOException or TaskCanceledException or InvalidDataException)
        {
            TryDelete(path);
            SetStateSafe(new FrpState
            {
                Status = FrpStatusKind.Error,
                Message = "frpc 下载失败",
                Logs = SnapshotLogs(),
            });
            throw new InvalidOperationException(
                $"frpc 下载失败：{ex.Message}。请检查网络后重试；也可以手动下载后放到 {_directory}", ex);
        }
    }

    public async Task<FrpState> StartAsync(
        string accessKey,
        IReadOnlyList<string> tunnelIds,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accessKey))
        {
            throw new InvalidOperationException("请填写樱花穿透的访问密钥。");
        }

        if (tunnelIds is null || tunnelIds.Count == 0)
        {
            throw new InvalidOperationException("请先勾选至少一条隧道。");
        }

        var key = accessKey.Trim();
        var ids = tunnelIds.Select(id => id.Trim())
                           .Where(id => !string.IsNullOrWhiteSpace(id))
                           .Distinct()
                           .ToList();

        if (ids.Count == 0)
        {
            throw new InvalidOperationException("没有有效的隧道 ID。");
        }

        var epoch = Interlocked.Increment(ref _epoch);

        await EnsureBinaryAsync(ct: ct).ConfigureAwait(false);
        if (epoch != Volatile.Read(ref _epoch))
        {
            throw new OperationCanceledException("启动已取消");
        }

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (epoch != Volatile.Read(ref _epoch))
            {
                throw new OperationCanceledException("启动已取消");
            }

            // 之前勾过、这次没勾的隧道停掉。
            List<string> toStop;
            lock (_processLock)
            {
                _lastTerminalStatus = null;
                toStop = _processes.Keys.Except(ids).ToList();
            }

            foreach (var id in toStop)
            {
                await StopOneAsync(id).ConfigureAwait(false);
            }

            SetStateSafe(new FrpState
            {
                Status = FrpStatusKind.Starting,
                Message = ids.Count == 1
                    ? "正在连接樱花穿透…"
                    : $"正在连接樱花穿透（{ids.Count} 条隧道）…",
                Logs = SnapshotLogs(),
            });

            ClearLogs();
            AppendLog($"批量启动命令：frpc -f {MaskKey(key)}:<隧道ID> --disable_log_color（共 {ids.Count} 条）");

            foreach (var tunnelId in ids)
            {
                if (epoch != Volatile.Read(ref _epoch))
                {
                    throw new OperationCanceledException("启动已取消");
                }

                bool alreadyRunning;
                lock (_processLock)
                {
                    alreadyRunning = _processes.ContainsKey(tunnelId);
                }

                if (alreadyRunning)
                {
                    continue;
                }

                var process = CreateProcess(key, tunnelId);

                try
                {
                    if (!process.Start())
                    {
                        process.Dispose();
                        AppendLog($"[隧道 #{tunnelId}] 无法启动 frpc 进程");
                        _log.Warn($"隧道 #{tunnelId} 无法启动 frpc 进程");
                        continue;
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    process.Dispose();
                    AppendLog($"[隧道 #{tunnelId}] 启动失败：{ex.Message}");
                    _log.Warn($"隧道 #{tunnelId} 启动失败", ex);
                    continue;
                }

                try
                {
                    _job.AssignProcess(process);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    _log.Warn("frpc 未成功挂到 Job Object，崩溃时可能残留子进程", ex);
                }

                // 先登记再读输出：进程可能秒退，Exited 早于登记会漏掉清理。
                bool stale = false;
                bool alive = false;
                lock (_processLock)
                {
                    // 进程启动与登记之间可能已经执行过 StopAsync：这里原子校验代次，拒绝登记旧进程。
                    if (epoch != Volatile.Read(ref _epoch))
                    {
                        stale = true;
                    }
                    else
                    {
                        _processes[tunnelId] = process;

                        // 登记后再确认一次：Exited 可能刚好在登记前跑过，那样字典里会留下永远清不掉的僵尸条目。
                        try
                        {
                            alive = !process.HasExited;
                        }
                        catch (InvalidOperationException)
                        {
                            // 进程对象已被回收，按已退出处理
                            alive = false;
                        }

                        if (!alive)
                        {
                            _processes.Remove(tunnelId);
                        }
                    }
                }

                if (stale)
                {
                    // 停止流程的快照看不到这个尚未登记的进程：立刻结束它，不能留下后台 frpc。
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }

                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException
                                                   or System.ComponentModel.Win32Exception)
                    {
                    }
                    finally
                    {
                        try { process.Dispose(); } catch { }
                    }

                    throw new OperationCanceledException("启动已取消");
                }

                if (!alive)
                {
                    // Exited 回调早于登记时不会被记录（那时字典里还没有它），这里补一条退出原因。
                    AppendLog($"[隧道 #{tunnelId}] frpc 启动后立即退出（code={TryReadExitCode(process)}）");
                    process.Dispose();
                    continue;
                }

                try
                {
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    // 进程在登记后瞬间退出：Exited 已负责移除和释放
                    continue;
                }

                _log.Info($"已启动樱花穿透 frpc（PID {process.Id}，隧道 #{tunnelId}）");
            }

            // 循环结束前再次校验代次：停止流程可能在最后一条隧道登记后立即开始。
            if (epoch != Volatile.Read(ref _epoch))
            {
                throw new OperationCanceledException("启动已取消");
            }

            RebuildState();
            return _state;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<FrpState> StopAsync()
    {
        Interlocked.Increment(ref _epoch);

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<string> runningIds;
            lock (_processLock)
            {
                runningIds = _processes.Keys.ToList();
                _lastTerminalStatus = null;
            }

            foreach (var id in runningIds)
            {
                await StopOneAsync(id).ConfigureAwait(false);
            }

            lock (_processLock)
            {
                _remoteAddresses.Clear();
            }

            SetStateSafe(new FrpState
            {
                Status = FrpStatusKind.Stopped,
                Message = "已停止",
                Logs = SnapshotLogs(),
            });

            return _state;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<FrpState> StopOneAsync(string tunnelId)
    {
        var key = tunnelId.Trim();

        Process? process = null;
        lock (_processLock)
        {
            _lastTerminalStatus = null;
            if (_processes.TryGetValue(key, out var tracked))
            {
                process = tracked;
                _processes.Remove(key);
                _remoteAddresses.Remove(int.TryParse(key, out var n) ? n : 0);
            }
        }

        if (process is null)
        {
            RebuildState();
            return _state;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
            _log.Warn($"停止隧道 #{key} 超时或进程已退出", ex);
        }
        finally
        {
            process.Dispose();
        }

        AppendLog($"[隧道 #{key}] 已停止");
        RebuildState();
        return _state;
    }

    private Process CreateProcess(string accessKey, string tunnelId)
    {
        var startInfo = new ProcessStartInfo(BinaryPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add($"{accessKey}:{tunnelId}");
        startInfo.ArgumentList.Add("--disable_log_color");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        // 进程回调不能挂在 epoch 上：epoch 只用来作废"本次启动尝试"，
        // 一旦再次点开始，仍在运行的旧进程就会变成既不解析状态也不回收的僵尸条目。
        // 回调带上 process 本身，旧进程晚到的输出/退出事件不能污染新进程的状态。
        process.OutputDataReceived += (_, args) => HandleLine(accessKey, tunnelId, process, args.Data);
        process.ErrorDataReceived += (_, args) => HandleLine(accessKey, tunnelId, process, args.Data);
        process.Exited += (_, _) => HandleExit(tunnelId, process);

        return process;
    }

    private void HandleLine(string accessKey, string tunnelId, Process process, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;

        // 只接受当前登记在册的那个进程的输出，避免已停止的旧进程刷新地址或状态。
        lock (_processLock)
        {
            if (!_processes.TryGetValue(tunnelId, out var current) || !ReferenceEquals(current, process))
            {
                return;
            }
        }

        var line = AnsiPattern.Replace(raw, string.Empty).Trim();
        var sanitized = line.Replace(accessKey, MaskKey(accessKey), StringComparison.Ordinal);
        AppendLog($"[隧道 #{tunnelId}] {sanitized}");

        var status = ParseStatus(line);
        var address = ParseAddress(line);
        var tunnelKey = int.TryParse(tunnelId, out var n) ? n : 0;

        if (address is not null)
        {
            lock (_processLock)
            {
                _remoteAddresses[tunnelKey] = address;
            }
        }

        if (status is not null)
        {
            AppendLog($"[隧道 #{tunnelId}] 状态变更：{status}");

            lock (_processLock)
            {
                // 复核进程仍是当前登记的实例，避免旧进程晚到的日志污染当前状态。
                if (_processes.TryGetValue(tunnelId, out var current) && ReferenceEquals(current, process))
                {
                    _lastTerminalStatus = status == FrpStatusKind.Running ? null : status;
                }
            }
        }

        RebuildState(status);
    }

    private void HandleExit(string tunnelId, Process process)
    {
        var code = TryReadExitCode(process);

        // 旧进程的退出事件可能晚到，不校验引用会把刚起的新进程误删。
        var removed = false;
        lock (_processLock)
        {
            if (_processes.TryGetValue(tunnelId, out var current) && ReferenceEquals(current, process))
            {
                _processes.Remove(tunnelId);
                removed = true;
                if (int.TryParse(tunnelId, out var n))
                {
                    _remoteAddresses.Remove(n);
                }
            }
        }

        // 被停止流程摘除的进程由 StopOneAsync 负责 Dispose 和「已停止」日志；
        // 这里再 Dispose 会让它正在等待的 WaitForExitAsync 抛 InvalidOperationException。
        if (!removed)
        {
            return;
        }

        try { process.Dispose(); } catch { }

        AppendLog($"[隧道 #{tunnelId}] frpc 已退出（code={code}）");
        _log.Info($"隧道 #{tunnelId} frpc 已退出（code={code}）");
        RebuildState();
    }

    private void RebuildState(FrpStatusKind? forceStatus = null)
    {
        // 只在锁内取快照，计算和触发事件放锁外，免得回调里再进锁死锁。
        List<Process> alive;
        Dictionary<int, string> remoteAddrs;
        FrpStatusKind? lastTerminal;
        lock (_processLock)
        {
            alive = _processes.Values.Where(p => !p.HasExited).ToList();
            remoteAddrs = new Dictionary<int, string>(_remoteAddresses);
            lastTerminal = _lastTerminalStatus;
        }

        var total = alive.Count;
        var connected = remoteAddrs.Count;

        if (total == 0)
        {
            // frpc 退出后不能把日志里已经解析出的具体终态降级成通用错误。
            var finalStatus = forceStatus
                              ?? (lastTerminal is FrpStatusKind.AuthFailed or FrpStatusKind.TunnelOffline
                                  ? lastTerminal.Value
                                  : FrpStatusKind.Error);
            var finalMessage = finalStatus switch
            {
                FrpStatusKind.AuthFailed => "访问密钥无效或已失效",
                FrpStatusKind.TunnelOffline => "某些隧道不存在或已被禁用",
                _ => connected > 0 ? "所有隧道已断开" : "frpc 进程已全部退出",
            };

            SetStateSafe(new FrpState
            {
                Status = finalStatus,
                Message = finalMessage,
                // 没有存活进程时残留的地址不该再展示给用户
                RemoteAddress = null,
                RemoteAddresses = remoteAddrs,
                RunningTunnelCount = 0,
                Logs = SnapshotLogs(),
            });
            return;
        }

        // 多隧道时字典无序，取第一个值可能把另一条隧道的地址当成这条展示/复制给好友。
        var remote = total == 1 ? remoteAddrs.Values.FirstOrDefault() : null;
        var hasConnected = remoteAddrs.Count > 0;

        // 进程还在跑的时候整体状态只能是 Starting / Running：forceStatus 来自单条日志
        // （例如某条隧道 start proxy error），拿它覆盖整体状态会让界面把「停止」禁用，
        // 而 frpc 其实仍在后台运行、只能重启启动器才能关掉。
        var status = hasConnected ? FrpStatusKind.Running : FrpStatusKind.Starting;

        var message = status switch
        {
            FrpStatusKind.AuthFailed => "访问密钥无效或已失效",
            FrpStatusKind.TunnelOffline => "某些隧道不存在或已被禁用",
            FrpStatusKind.Running => total == 1
                ? $"已连接，远程地址 {remote}"
                : $"已连接 {connected}/{total} 条隧道",
            _ => total == 1
                ? "正在连接樱花穿透…"
                : $"正在连接樱花穿透（{total} 条隧道）…",
        };

        // 单条隧道的错误不改变整体状态，但仍要让用户知道日志里有异常。
        // 只对错误类状态追加提示：proxy success 也会作为 forceStatus 传进来，不能报成错误。
        if ((forceStatus is FrpStatusKind.AuthFailed or FrpStatusKind.TunnelOffline or FrpStatusKind.Error)
            && status != FrpStatusKind.Running)
        {
            message += forceStatus switch
            {
                FrpStatusKind.AuthFailed => "（访问密钥无效或已失效，详情见日志）",
                FrpStatusKind.TunnelOffline => "（某些隧道不存在或已被禁用，详情见日志）",
                _ => "（有隧道报告错误，详情见日志）",
            };
        }

        SetStateSafe(new FrpState
        {
            Status = status,
            Message = message,
            RemoteAddress = remote,
            RemoteAddresses = remoteAddrs,
            RunningTunnelCount = total,
            Logs = SnapshotLogs(),
        });
    }

    private static FrpStatusKind? ParseStatus(string line)
    {
        if (Regex.IsMatch(line, @"invalid token|login to server failed|authorization failed|访问密钥.*(?:无效|失效)|认证失败",
                RegexOptions.IgnoreCase))
        {
            return FrpStatusKind.AuthFailed;
        }

        if (Regex.IsMatch(line, @"tunnel not exists|tunnel offline|proxy not found|隧道不存在|隧道已被禁用",
                RegexOptions.IgnoreCase))
        {
            return FrpStatusKind.TunnelOffline;
        }

        if (Regex.IsMatch(line, @"start proxy (?:error|failed)|隧道启动失败", RegexOptions.IgnoreCase))
        {
            return FrpStatusKind.Error;
        }

        if (Regex.IsMatch(line, @"\b(?:start )?proxy success\b|隧道启动成功", RegexOptions.IgnoreCase))
        {
            return FrpStatusKind.Running;
        }

        return null;
    }

    private static string? ParseAddress(string line)
    {
        var contextual = ContextPattern.IsMatch(line);

        foreach (Match match in AddressPattern.Matches(line))
        {
            var host = match.Groups["host"].Value;
            if (!int.TryParse(match.Groups["port"].Value, out var port)
                || !DirectProtocol.IsValidPort(port)
                || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.StartsWith("127.", StringComparison.Ordinal)
                || host == "0.0.0.0")
            {
                continue;
            }

            if (contextual || KnownHostPattern.IsMatch(host))
            {
                return $"{host}:{port}";
            }
        }

        return null;
    }

    private void AppendLog(string line)
    {
        var entry = $"{DateTime.Now:HH:mm:ss}  {line}";

        lock (_logLock)
        {
            _logs.Add(entry);
            if (_logs.Count > MaxLogLines)
            {
                _logs.RemoveRange(0, _logs.Count - MaxLogLines);
            }
        }

        LogReceived?.Invoke(this, entry);
    }

    private void ClearLogs()
    {
        lock (_logLock)
        {
            _logs.Clear();
        }
    }

    private IReadOnlyList<string> SnapshotLogs()
    {
        lock (_logLock)
        {
            return _logs.ToArray();
        }
    }

    private void SetStateSafe(FrpState state)
    {
        _state = state;
        StateChanged?.Invoke(this, state);
    }

    private static int? TryReadExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool IsLikelyFrpc(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1_000_000) return false;

            using var stream = File.OpenRead(path);
            var b0 = stream.ReadByte();
            var b1 = stream.ReadByte();
            return b0 == 'M' && b1 == 'Z';
        }
        catch (IOException) { return false; }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
    }

    private static string MaskKey(string key)
    {
        if (key.Length == 0) return string.Empty;
        return key.Length <= 4
            ? new string('*', key.Length)
            : $"{key[..2]}***{key[^2..]}";
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _epoch);

        List<Process> tracked;
        lock (_processLock)
        {
            tracked = _processes.Values.ToList();
            _processes.Clear();
            _remoteAddresses.Clear();
        }

        foreach (var process in tracked)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                try { process.WaitForExit(3000); } catch { }
            }
            catch { }
            finally
            {
                try { process.Dispose(); } catch { }
            }
        }

        // 句柄一关，内核自动把子进程一起杀掉。
        _job.Dispose();

        if (_ownsDownloader) _downloader.Dispose();
    }
}
