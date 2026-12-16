using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Connect;

public enum TerracottaPhase
{
    Idle,
    Downloading,
    Starting,
    Waiting,
    HostScanning,
    HostStarting,
    HostReady,
    GuestConnecting,
    GuestStarting,
    GuestReady,
    Exception,
}

public sealed record TerracottaProfile(string MachineId, string Name, string Vendor, string Kind);

public sealed record TerracottaState
{
    public TerracottaPhase Phase { get; init; }

    public string? Room { get; init; }

    public string? Url { get; init; }

    public string? StateRaw { get; init; }

    public string? Error { get; init; }

    public string? Message { get; init; }

    // guest-starting 返回的 NAT 难度：UNKNOWN / EASIEST / SIMPLE / MEDIUM / TOUGH。
    public string? Difficulty { get; init; }

    public int Index { get; init; }

    public IReadOnlyList<TerracottaProfile> Profiles { get; init; } = Array.Empty<TerracottaProfile>();

    public bool BinaryReady { get; init; }

    public bool Running { get; init; }
}

public sealed record TerracottaInstallProgress(double Fraction, double BytesPerSecond);

public sealed class TerracottaService : IDisposable
{
    private const string ToolVersion = "0.4.2";

    private const string ReleaseBase = $"https://github.com/burningtnt/Terracotta/releases/download/v{ToolVersion}";

    private const string ProcessExitedMessage = "陶瓦进程已退出，请重试。";

    // 探测成功后短暂确认进程是否继续存活：已有实例时冒出来的 Secondary
    // 引导进程只写完 port.json 就会退出，不能仅凭探测瞬间存活就认作自有实例。
    private static readonly TimeSpan ReuseConfirmWindow = TimeSpan.FromMilliseconds(500);

    // HMCL 使用的备用线路列表，按地区筛选后作为 public_nodes 传给陶瓦。
    private const string NodeListUrl = "https://terracotta.glavo.site/nodes";

    private static readonly string[] DownloadBases =
    {
        ReleaseBase,
        $"https://gitee.com/burningtnt/Terracotta/releases/download/v{ToolVersion}",
        $"https://cnb.cool/HMCL-Terracotta/Terracotta/-/releases/download/v{ToolVersion}",
        $"https://mirror.ghproxy.com/{ReleaseBase}",
    };

    private static readonly Regex RoomCodePattern =
        new(@"^U/[A-Z0-9]{4}(-[A-Z0-9]{4}){3}$", RegexOptions.Compiled);

    private static readonly HttpClient DownloadHttp = CreateDownloadClient();

    // 启动等待循环里每 500ms 探测一次端口，必须静态复用，否则会不断堆积连接与 handler。
    private static readonly HttpClient ProbeHttp = new(CreateLocalHandler())
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly ILogger _log;
    private readonly string _directory;
    private readonly JobObject _job;

    private static IReadOnlyList<string>? _publicNodes;

    private readonly object _processLock = new();

    // 同一时间只允许一次启动或停止流程修改进程集合与整体状态；
    // 停止流程持有闸门直到旧进程清理完成，等待启动的调用排队到清理结束后再执行。
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private Process? _process;
    private HttpClient? _localHttp;
    private CancellationTokenSource? _pollCts;
    private TerracottaState _state = new() { Phase = TerracottaPhase.Idle };
    private int _epoch;
    private int _busy;

    // 自有进程在当前会话中意外退出时记录失败代次，供在途启动/轮询识别并报错，
    // 避免被当成“用户返回主页”的取消而发布 Waiting 覆盖错误状态。
    private int _failedEpoch = -1;
    private string? _failedMessage;

    // 每次 Stop 入口递增，供已经排队等待生命周期闸门的启动识别“排队期间被停止”，
    // 避免停止先撤销旧代次、排队启动随后又拉起新进程。
    private int _stopGeneration;

    // 陶瓦用全局锁保证单实例：锁被占用时新进程只写入已有端口就退出。
    // 这个标志区分“自己拉起的实例”和“复用的外部实例”，决定停止时能否关闭进程。
    private bool _ownsProcess;

    // 进程已拉起但还在等待端口探测/确认复用或共享连接登记：此时 _ownsProcess 已为 true，
    // 但进程退出属于正常复用或由启动流程统一清理，不应清掉共享连接或发布进程退出错误。
    private bool _starting;

    public TerracottaService(ILogger log, string configDirectory)
    {
        _log = log;
        _directory = Path.Combine(configDirectory, "terracotta");
        _job = new JobObject();
    }

    public TerracottaState State => _state;

    public static bool IsValidRoomCode(string? roomCode) =>
        !string.IsNullOrWhiteSpace(roomCode)
        && RoomCodePattern.IsMatch(roomCode.Trim().ToUpperInvariant());

    public event EventHandler<TerracottaState>? StateChanged;

    public string ToolVersionText => ToolVersion;

    public string BinaryPath => Path.Combine(_directory, Asset.ExeName);

    private static TerracottaAsset Asset => RuntimeInformation.OSArchitecture == Architecture.Arm64
        ? new TerracottaAsset(
            "terracotta-0.4.2-windows-arm64-pkg.tar.gz",
            "terracotta-0.4.2-windows-arm64.exe",
            "acfab0a87a02dedc6dab7c05303186c8907f56f815548b693fb3324358da7d14",
            "782c2fa911488d487447694acca6b17fa68304c87023fb6814b83a167fc2845f")
        : new TerracottaAsset(
            "terracotta-0.4.2-windows-x86_64-pkg.tar.gz",
            "terracotta-0.4.2-windows-x86_64.exe",
            "07ebe139e3ca5f74576e58b1a96efe59abdfbe148d3f1a49bfdca8b6f70745f0",
            "74c10568a7fea9c1d38cf8d2d4ca90baf1517f8e5a26c63d3349db70bc449796");

    public bool IsBinaryReady()
    {
        if (!File.Exists(BinaryPath))
        {
            return false;
        }

        return Sha256OfFile(BinaryPath).Equals(Asset.ExeSha256, StringComparison.OrdinalIgnoreCase);
    }

    public async Task InstallAsync(IProgress<TerracottaInstallProgress>? progress = null, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            throw new InvalidOperationException("陶瓦工具正在安装或运行中，请稍候。");
        }

        try
        {
            if (IsBinaryReady())
            {
                Publish(new TerracottaState { Phase = TerracottaPhase.Idle, BinaryReady = true });
                return;
            }

            Directory.CreateDirectory(_directory);
            SetPhase(TerracottaPhase.Downloading, "正在下载陶瓦联机官方工具…");

            var packagePath = Path.Combine(_directory, Asset.PackageName + ".part");
            var lastError = string.Empty;

            foreach (var baseUrl in DownloadBases)
            {
                ct.ThrowIfCancellationRequested();

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        TryDelete(packagePath);

                        await DownloadAsync(new Uri(baseUrl.TrimEnd('/') + "/" + Asset.PackageName), packagePath, progress, ct)
                            .ConfigureAwait(false);

                        if (!Sha256OfFile(packagePath).Equals(Asset.PackageSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("压缩包 SHA-256 校验失败，已丢弃并换源重试");
                        }

                        await ExtractAsync(packagePath, ct).ConfigureAwait(false);

                        if (!IsBinaryReady())
                        {
                            throw new InvalidDataException("陶瓦可执行文件 SHA-256 校验失败");
                        }

                        TryDelete(packagePath);
                        _log.Info($"陶瓦联机工具已就绪：{BinaryPath}");
                        Publish(new TerracottaState { Phase = TerracottaPhase.Idle, BinaryReady = true });
                        return;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // 用户主动取消不是下载失败：清掉半成品并保留取消语义，不再尝试剩余源。
                        TryDelete(packagePath);
                        throw;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException
                                                   or InvalidDataException or TaskCanceledException
                                                   or UnauthorizedAccessException)
                    {
                        lastError = ex.Message;
                        _log.Warn($"陶瓦工具下载失败（{baseUrl}）", ex);
                        TryDelete(packagePath);
                    }
                }
            }

            throw new InvalidOperationException(
                $"陶瓦工具下载失败：{lastError}。可到 https://github.com/burningtnt/Terracotta/releases 手动下载后放到 {_directory}");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public async Task<TerracottaState> StartHostAsync(string playerName, CancellationToken ct = default)
    {
        return await StartAsync(TerracottaPhase.HostScanning, async (http, epoch, token) =>
        {
            await EnsureWaitingAsync(http, token).ConfigureAwait(false);

            var path = await BuildActionPathAsync("/state/scanning", playerName, null, token)
                .ConfigureAwait(false);
            await GetAsync(http, path, token).ConfigureAwait(false);

            var final = await PollAsync(http, "host", 45, epoch, token).ConfigureAwait(false);
            if (!IsValidRoomCode(final.Room))
            {
                throw new InvalidOperationException("陶瓦没有返回有效的房间码，请重试。");
            }

            return new TerracottaState
            {
                Phase = TerracottaPhase.HostReady,
                Room = final.Room,
                StateRaw = final.State,
                Index = final.Index,
                Profiles = final.Profiles,
                BinaryReady = true,
                Running = true,
            };
        }, ct).ConfigureAwait(false);
    }

    public async Task<TerracottaState> StartJoinAsync(
        string roomCode,
        string playerName,
        CancellationToken ct = default)
    {
        var code = (roomCode ?? string.Empty).Trim().ToUpperInvariant();
        if (!IsValidRoomCode(code))
        {
            throw new InvalidOperationException("房间码格式应为 U/XXXX-XXXX-XXXX-XXXX。");
        }

        return await StartAsync(TerracottaPhase.GuestConnecting, async (http, epoch, token) =>
        {
            await EnsureWaitingAsync(http, token).ConfigureAwait(false);

            var path = await BuildActionPathAsync("/state/guesting", playerName, code, token)
                .ConfigureAwait(false);
            await GetAsync(http, path, token).ConfigureAwait(false);

            var final = await PollAsync(http, "join", 90, epoch, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(final.Url))
            {
                throw new InvalidOperationException("陶瓦没有返回可用的本地地址，请重试。");
            }

            return new TerracottaState
            {
                Phase = TerracottaPhase.GuestReady,
                Room = code,
                Url = final.Url,
                StateRaw = final.State,
                Difficulty = final.Difficulty,
                Index = final.Index,
                Profiles = final.Profiles,
                BinaryReady = true,
                Running = true,
            };
        }, ct).ConfigureAwait(false);
    }

    // 返回陶瓦主页：只让陶瓦回到 waiting，不关闭常驻进程，方便立刻再次创建/加入。
    public async Task<TerracottaState> ReturnToWaitingAsync(CancellationToken ct = default)
    {
        var http = _localHttp;
        if (http is not null)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await GetAsync(http, "/state/ide", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                           or IOException or ObjectDisposedException)
            {
            }
        }

        var waiting = new TerracottaState
        {
            Phase = TerracottaPhase.Waiting,
            BinaryReady = IsBinaryReady(),
            Running = http is not null,
        };
        Publish(waiting);
        return waiting;
    }

    public async Task<TerracottaState> StopAsync(bool resetReused = true)
    {
        Process? process;
        bool owns;
        HttpClient? http;
        CancellationTokenSource? sessionCts;
        int epoch;

        // 先原子地使当前代次失效并摘掉会话字段：在途启动流程看到 epoch 变化/令牌取消后
        // 不再登记旧进程，也不会覆盖下面发布的 Idle 状态。
        lock (_processLock)
        {
            epoch = ++_epoch;
            _stopGeneration++;
            _starting = false;
            _failedEpoch = -1;
            _failedMessage = null;
            owns = _ownsProcess;
            http = _localHttp;
            process = _process;
            _localHttp = null;
            _process = null;
            _ownsProcess = false;
            sessionCts = _pollCts;
            _pollCts = null;
        }

        // 先取消会话令牌，让在途 Start/Poll 尽快退出并释放生命周期闸门；
        // HttpClient 等拿到闸门、确认没有在途启动后再释放，避免并发请求撞上 ObjectDisposedException。
        sessionCts?.Cancel();

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            sessionCts?.Dispose();

            if (http is not null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

                    // 复用的是其他启动器拉起的实例：只让它回到待机，不能顺手把对方的进程关掉。
                    // 启动阶段失败时 resetReused=false，避免把外部实例正在进行的房间一起重置。
                    if (owns || resetReused)
                    {
                        await GetAsync(http, owns ? "/panic?peaceful=true" : "/state/ide", cts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                               or IOException or ObjectDisposedException)
                {
                }

                http.Dispose();
            }

            if (process is not null)
            {
                if (!owns)
                {
                    // Secondary 引导进程通常已经退出，这里只释放句柄。
                    try { process.Dispose(); } catch { }
                }
                else
                {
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
                                                   or System.ComponentModel.Win32Exception or AggregateException
                                                   or NotSupportedException)
                    {
                        _log.Warn("停止陶瓦进程失败", ex);
                    }
                    finally
                    {
                        try { process.Dispose(); } catch { }
                    }
                }
            }

            // 闸门持有期间新会话无法登记；若期间又有新的 Stop 使代次变化，由它负责发布最终 Idle。
            if (epoch == Volatile.Read(ref _epoch))
            {
                Publish(new TerracottaState
                {
                    Phase = TerracottaPhase.Idle,
                    BinaryReady = IsBinaryReady(),
                });
            }

            return _state;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<TerracottaState> StartAsync(
        TerracottaPhase workingPhase,
        Func<HttpClient, int, CancellationToken, Task<TerracottaState>> action,
        CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            throw new InvalidOperationException("陶瓦联机正在启动或运行中，请先关闭当前房间。");
        }

        var enteredGate = false;
        var stopGeneration = Volatile.Read(ref _stopGeneration);
        try
        {
            // 与 StopAsync 互斥：停止清理完成前不拉起新进程；等待期间响应调用方取消。
            await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
            enteredGate = true;

            // 排队等待闸门期间若已被停止，不要再拉起新进程；由停止流程负责发布最终状态。
            if (stopGeneration != Volatile.Read(ref _stopGeneration))
            {
                throw new OperationCanceledException("启动已取消");
            }

            int epoch;
            CancellationTokenSource sessionCts;
            CancellationToken sessionToken;
            CancellationTokenSource? previousCts;

            // 每次创建/加入都换一个新的会话令牌，停止时连在途的启动/轮询一起取消。
            lock (_processLock)
            {
                // 取得闸门后再次确认没有并发的 Stop 先一步完成代次失效。
                if (stopGeneration != _stopGeneration)
                {
                    throw new OperationCanceledException("启动已取消");
                }

                epoch = ++_epoch;
                _starting = false;
                _failedEpoch = -1;
                _failedMessage = null;
                sessionCts = new CancellationTokenSource();
                sessionToken = sessionCts.Token;
                previousCts = _pollCts;
                _pollCts = sessionCts;
            }

            previousCts?.Cancel();
            previousCts?.Dispose();

            // 启动动作同时响应调用方取消和本次会话被停止。
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
            var token = linkedCts.Token;

            try
            {
                if (!IsBinaryReady())
                {
                    throw new InvalidOperationException("请先下载并校验陶瓦联机官方工具。");
                }

                if (epoch != Volatile.Read(ref _epoch))
                {
                    throw new OperationCanceledException("启动已取消");
                }

                SetPhase(workingPhase, workingPhase switch
                {
                    TerracottaPhase.HostScanning => "正在扫描本机游戏端口…",
                    TerracottaPhase.GuestConnecting => "正在加入房间…",
                    _ => "正在准备陶瓦联机…",
                });

                // 常驻会话：返回主页后再次创建/加入时直接复用已有进程与 HTTP 连接。
                var http = await EnsureSessionAsync(epoch, token).ConfigureAwait(false);
                ThrowIfSessionFailed(epoch);
                if (epoch != Volatile.Read(ref _epoch))
                {
                    throw new OperationCanceledException("启动已取消");
                }

                var ready = await action(http, epoch, token).ConfigureAwait(false);
                ThrowIfSessionFailed(epoch);
                if (epoch != Volatile.Read(ref _epoch))
                {
                    throw new OperationCanceledException("启动已取消");
                }

                Publish(ready);

                // 就绪后成员列表和难度还会继续变化，启动低频刷新直到返回主页或停止房间。
                if (ready.Phase is TerracottaPhase.HostReady or TerracottaPhase.GuestReady
                    && epoch == Volatile.Read(ref _epoch)
                    && !TryGetSessionFailure(epoch, out _)
                    && _localHttp is { } monitorHttp)
                {
                    var mode = ready.Phase == TerracottaPhase.HostReady ? "host" : "join";
                    _ = MonitorReadySafeAsync(monitorHttp, mode, epoch, sessionToken);
                }

                return ready;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (TryGetSessionFailure(epoch, out var failure))
            {
                // 自有进程意外退出：保留退出处理发布的 Idle+Error，按可显示错误抛给调用方，
                // 不能落入取消分支发布 Waiting 覆盖错误状态。
                throw new InvalidOperationException(failure, ex);
            }
            catch (OperationCanceledException) when (epoch != Volatile.Read(ref _epoch))
            {
                // 已被停止/新一轮启动取代：不发布状态，避免覆盖 StopAsync 发布的 Idle。
                throw;
            }
            catch (OperationCanceledException)
            {
                // 用户从创建/加入流程返回主页：只复位状态，保留常驻进程供下次使用。
                Publish(new TerracottaState
                {
                    Phase = TerracottaPhase.Waiting,
                    BinaryReady = IsBinaryReady(),
                    Running = _localHttp is not null,
                });
                throw;
            }
            catch (Exception ex) when (epoch != Volatile.Read(ref _epoch))
            {
                // 过期流程里的取消或对象已释放异常不再覆盖当前界面状态，按取消收尾。
                throw new OperationCanceledException("启动已取消", ex);
            }
            catch (Exception ex)
            {
                // 失败不杀进程：调用方可以直接重试或返回主页，避免反复启动/占用全局锁。
                Publish(new TerracottaState
                {
                    Phase = TerracottaPhase.Exception,
                    Error = ex.Message,
                    BinaryReady = IsBinaryReady(),
                    Running = _localHttp is not null,
                });
                throw;
            }
        }
        finally
        {
            // 启动流程结束就释放忙碌标记；被 StopAsync 取代时也由这里复位，Stop 不再直接改 _busy，
            // 避免覆盖闸门后排队等待的新启动。
            Interlocked.Exchange(ref _busy, 0);
            if (enteredGate)
            {
                _lifecycleGate.Release();
            }
        }
    }

    private async Task MonitorReadySafeAsync(
        HttpClient http,
        string mode,
        int epoch,
        CancellationToken ct)
    {
        try
        {
            await MonitorReadyAsync(http, mode, epoch, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 这是 fire-and-forget 后台刷新，异常必须在这里收住，避免变成未观察任务异常。
            _log.Warn("陶瓦房间状态刷新异常结束", ex);
        }
    }

    // 房间就绪后继续低频轮询：成员列表和网络难度在加入之后才会补齐，
    // 只读取一次会让界面停留在刚就绪时的快照（通常只有自己）。
    private async Task MonitorReadyAsync(
        HttpClient http,
        string mode,
        int epoch,
        CancellationToken ct)
    {
        var expectedState = mode == "host" ? "host-ok" : "guest-ok";
        var consecutiveFailures = 0;

        while (epoch == _epoch)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (epoch != _epoch)
            {
                return;
            }

            try
            {
                var body = await GetAsync(http, "/state", ct).ConfigureAwait(false);
                if (epoch != Volatile.Read(ref _epoch))
                {
                    return;
                }

                var parsed = ParseState(body);
                if (parsed is null)
                {
                    continue;
                }

                consecutiveFailures = 0;

                // 房间已经回到主页：同步界面并结束刷新。
                if (parsed.State == "waiting")
                {
                    Publish(new TerracottaState
                    {
                        Phase = TerracottaPhase.Waiting,
                        BinaryReady = IsBinaryReady(),
                        Running = true,
                    });
                    return;
                }

                if (parsed.State is "exception" or "fatal" or "failed")
                {
                    Publish(new TerracottaState
                    {
                        Phase = TerracottaPhase.Exception,
                        Error = "陶瓦房间已结束，请重试。",
                        BinaryReady = IsBinaryReady(),
                        Running = true,
                    });
                    return;
                }

                // 只关心本模式的就绪状态，中间状态保持当前界面继续等。
                if (parsed.State != expectedState)
                {
                    continue;
                }

                var changed = !string.Equals(parsed.Difficulty, _state.Difficulty, StringComparison.Ordinal)
                    || !SameProfiles(parsed.Profiles, _state.Profiles)
                    || (!string.IsNullOrWhiteSpace(parsed.Room) && parsed.Room != _state.Room)
                    || (mode == "join"
                        && !string.IsNullOrWhiteSpace(parsed.Url)
                        && parsed.Url != _state.Url);

                if (!changed)
                {
                    continue;
                }

                Publish(_state with
                {
                    StateRaw = parsed.State,
                    Index = parsed.Index,
                    Difficulty = parsed.Difficulty,
                    Profiles = parsed.Profiles,
                    Room = string.IsNullOrWhiteSpace(parsed.Room) ? _state.Room : parsed.Room,
                    Url = string.IsNullOrWhiteSpace(parsed.Url) ? _state.Url : parsed.Url,
                    Running = true,
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                           or ObjectDisposedException or OperationCanceledException)
            {
                if (epoch != _epoch || ++consecutiveFailures >= 5)
                {
                    _log.Warn("陶瓦房间状态刷新已停止", ex);
                    return;
                }
            }
        }
    }

    private static bool SameProfiles(
        IReadOnlyList<TerracottaProfile> left,
        IReadOnlyList<TerracottaProfile> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private async Task<HttpClient> EnsureSessionAsync(int epoch, CancellationToken ct)
    {
        HttpClient? existing;
        bool owns;
        Process? ownedProcess;
        lock (_processLock)
        {
            existing = _localHttp;
            owns = _ownsProcess;
            ownedProcess = _process;
        }

        if (existing is not null && owns && ownedProcess is not null && !IsProcessAlive(ownedProcess))
        {
            // 自有进程在 Exited 回调执行前已经退出：先走统一的退出处理，
            // 若复核发现端口上仍有外部实例，会按复用会话继续。
            await HandleOwnedProcessExitAsync(ownedProcess).ConfigureAwait(false);
            ThrowIfSessionFailed(epoch);
            ct.ThrowIfCancellationRequested();
            lock (_processLock)
            {
                existing = _localHttp;
                owns = _ownsProcess;
                ownedProcess = _process;
            }
        }

        if (existing is not null && (!owns || IsProcessAlive(ownedProcess)))
        {
            // 自己拉起的实例看进程；复用的外部实例只能探测端口，进程可能随时被对方关掉。
            if (owns)
            {
                return existing;
            }

            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await existing.GetAsync("/meta", probeCts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return existing;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                           or IOException or ObjectDisposedException)
            {
            }
        }

        ThrowIfSessionFailed(epoch);
        ct.ThrowIfCancellationRequested();
        if (epoch != Volatile.Read(ref _epoch))
        {
            throw new OperationCanceledException("启动已取消");
        }

        if (existing is not null)
        {
            lock (_processLock)
            {
                if (ReferenceEquals(_localHttp, existing))
                {
                    _localHttp = null;
                }
            }

            existing.Dispose();
        }

        var session = await StartProcessAsync(epoch, ct).ConfigureAwait(false);

        // 先尝试登记共享连接；若已确认的自有进程在登记前退出（Exited 回调已清掉所有权），
        // 需要复核端口是否仍有外部实例在服务：可能是退出稍慢的 Secondary 引导进程，不能直接误报退出。
        var needsPortRecheck = false;
        lock (_processLock)
        {
            if (epoch == _epoch
                && !ct.IsCancellationRequested
                && (session.OwnedProcess is null
                    || (_ownsProcess && ReferenceEquals(_process, session.OwnedProcess))))
            {
                _localHttp = session.Http;
                if (session.OwnedProcess is not null)
                {
                    // 共享连接登记完成后才结束“启动中”阶段，期间进程退出不会误拆会话。
                    _starting = false;
                }

                return session.Http;
            }

            needsPortRecheck = epoch == _epoch
                                && session.OwnedProcess is not null
                                && (!_ownsProcess || !ReferenceEquals(_process, session.OwnedProcess));
        }

        if (needsPortRecheck && await IsSessionServingAsync(session.Http).ConfigureAwait(false))
        {
            lock (_processLock)
            {
                if (epoch == _epoch && !ct.IsCancellationRequested)
                {
                    // 引导进程已退出但端口仍有人服务：按复用会话登记。
                    _localHttp = session.Http;
                    _ownsProcess = false;
                    _starting = false;
                    return session.Http;
                }
            }

            session.Http.Dispose();
            throw new OperationCanceledException("启动已取消");
        }

        Process? orphan = null;
        HttpClient? failedHttp = null;
        CancellationTokenSource? failedCts = null;
        var processExited = false;
        lock (_processLock)
        {
            if (epoch == _epoch
                && session.OwnedProcess is not null
                && (!_ownsProcess || !ReferenceEquals(_process, session.OwnedProcess)))
            {
                // 已确认的自有进程在登记共享连接前退出，且端口已不可访问：按进程退出错误收尾。
                _starting = false;
                _ownsProcess = false;
                _failedEpoch = epoch;
                _failedMessage = ProcessExitedMessage;
                _epoch = epoch + 1;
                failedHttp = session.Http;
                failedCts = _pollCts;
                _pollCts = null;
                _localHttp = null;
                processExited = true;
            }
            else if (epoch == _epoch
                     && session.OwnedProcess is not null
                     && _ownsProcess
                     && ReferenceEquals(_process, session.OwnedProcess))
            {
                // 调用方取消导致连接不能登记：本次刚拉起且仍登记在自己名下的进程必须清理，
                // 否则下一次启动覆盖 _process 后会变成无人跟踪的孤儿并占用单实例锁。
                // 若是 StopAsync 已递增代次并接管进程，则 epoch 不匹配，跳过以免误杀。
                _process = null;
                _ownsProcess = false;
                _starting = false;
                orphan = session.OwnedProcess;
            }
        }

        if (processExited)
        {
            failedCts?.Cancel();
            failedCts?.Dispose();
            failedHttp?.Dispose();
            Publish(new TerracottaState
            {
                Phase = TerracottaPhase.Idle,
                Error = ProcessExitedMessage,
                BinaryReady = IsBinaryReady(),
            });
            throw new InvalidOperationException(ProcessExitedMessage);
        }

        if (orphan is not null)
        {
            await TerminateProcessAsync(orphan, "清理启动已取消的陶瓦进程").ConfigureAwait(false);
        }

        // 停止流程可能已接管或新连接不能登记：直接释放 HTTP 连接。
        session.Http.Dispose();
        throw new OperationCanceledException("启动已取消");
    }

    private async Task HandleProcessExitAsync(Process process)
    {
        try
        {
            await HandleOwnedProcessExitAsync(process).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Exited 是事件回调，异常必须在这里收住，不能变成未观察任务异常。
            _log.Warn("处理陶瓦进程退出事件失败", ex);
            try { process.Dispose(); } catch { }
        }
    }

    private async Task HandleOwnedProcessExitAsync(Process process)
    {
        HttpClient? http = null;
        CancellationTokenSource? cts = null;
        int sessionEpoch = 0;
        var candidate = false;

        lock (_processLock)
        {
            // 旧进程的退出事件不能影响新会话。
            if (!ReferenceEquals(_process, process))
            {
                return;
            }

            // 不能用 _busy 挡：Ready 后 _busy 已经归 0，会把这个退出事件整个吞掉。
            _process = null;

            // 启动阶段（复用的 Secondary 引导进程会正常退出）或复用的外部实例：
            // 只释放句柄，不能把共享连接或启动流程一起清掉。
            if (_starting || !_ownsProcess)
            {
                _starting = false;
                _ownsProcess = false;
            }
            else
            {
                // 进程已退出，不再有可关闭的自有实例；但暂不拆除共享连接，
                // 先复核端口上是否仍有外部实例在服务（可能是误判为自有的 Secondary 引导进程）。
                _ownsProcess = false;
                _starting = false;
                sessionEpoch = _epoch;
                http = _localHttp;
                cts = _pollCts;
                candidate = true;
            }
        }

        try
        {
            if (!candidate)
            {
                return;
            }

            if (http is not null && await IsSessionServingAsync(http).ConfigureAwait(false))
            {
                // 引导进程退出但外部实例仍在正常服务：保持共享连接与会话令牌。
                _log.Info("陶瓦进程已退出，但本地端口仍可访问，继续使用复用会话");
                return;
            }

            // 文件哈希不在锁内计算，避免持锁做耗时 IO。
            var binaryReady = IsBinaryReady();
            HttpClient? httpToDispose = null;
            CancellationTokenSource? ctsToCancel = null;
            var failed = false;
            lock (_processLock)
            {
                // 复核期间若已被 StopAsync 或新会话接管，不能覆盖当前状态或释放对方的连接。
                if (sessionEpoch == _epoch
                    && ReferenceEquals(_localHttp, http)
                    && ReferenceEquals(_pollCts, cts))
                {
                    _localHttp = null;
                    _pollCts = null;
                    _ownsProcess = false;
                    _starting = false;
                    _failedEpoch = _epoch;
                    _failedMessage = ProcessExitedMessage;
                    _epoch = sessionEpoch + 1;
                    httpToDispose = http;
                    ctsToCancel = cts;
                    failed = true;

                    // 与代次修改在同一锁内发布状态，避免并发 Stop/新启动的较新状态被这条迟到的错误覆盖。
                    Publish(new TerracottaState
                    {
                        Phase = TerracottaPhase.Idle,
                        Error = ProcessExitedMessage,
                        BinaryReady = binaryReady,
                    });
                }
            }

            if (!failed)
            {
                return;
            }

            // 先取消会话令牌唤醒轮询，再释放 HttpClient，避免并发请求撞上未捕获的 ObjectDisposedException。
            ctsToCancel?.Cancel();
            httpToDispose?.Dispose();
            ctsToCancel?.Dispose();

            _log.Warn("陶瓦进程已退出");
        }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    private static async Task<bool> IsSessionServingAsync(HttpClient http)
    {
        if (http.BaseAddress is not { } baseAddress || baseAddress.Port <= 0)
        {
            return false;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var response = await ProbeHttp
                .GetAsync($"http://127.0.0.1:{baseAddress.Port}/meta", cts.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                       or IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    private bool TryGetSessionFailure(int epoch, out string message)
    {
        lock (_processLock)
        {
            if (_failedEpoch == epoch && _failedMessage is not null)
            {
                message = _failedMessage;
                return true;
            }
        }

        message = string.Empty;
        return false;
    }

    private void ThrowIfSessionFailed(int epoch)
    {
        if (TryGetSessionFailure(epoch, out var message))
        {
            throw new InvalidOperationException(message);
        }
    }

    private async Task TerminateProcessAsync(Process process, string logMessage)
    {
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
                                       or System.ComponentModel.Win32Exception or AggregateException
                                       or NotSupportedException)
        {
            _log.Warn(logMessage, ex);
        }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    private async Task<StartedTerracottaSession> StartProcessAsync(int epoch, CancellationToken ct)
    {
        if (epoch != Volatile.Read(ref _epoch) || ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("启动已取消");
        }

        Directory.CreateDirectory(_directory);
        var portFile = Path.Combine(_directory, "port.json");
        TryDelete(portFile);

        var startInfo = new ProcessStartInfo(BinaryPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("--hmcl2");
        startInfo.ArgumentList.Add(portFile);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += (_, _) =>
        {
            _ = HandleProcessExitAsync(process);
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("无法启动陶瓦联机工具。");
        }

        var pid = process.Id;

        // 进程一启动就登记所有权：启动阶段用户点停止也能结束它，不会变成孤儿进程。
        bool registered;
        lock (_processLock)
        {
            registered = epoch == Volatile.Read(ref _epoch) && !ct.IsCancellationRequested;
            if (registered)
            {
                _process = process;
                _ownsProcess = true;
                _starting = true;
            }
        }

        if (!registered)
        {
            // 进程启动期间停止流程已经完成了代次切换：这里自己结束刚拉起的进程并等待退出，
            // 避免紧邻重试时旧进程仍持有单实例锁。
            await TerminateProcessAsync(process, "清理未登记启动的陶瓦进程").ConfigureAwait(false);
            throw new OperationCanceledException("启动已取消");
        }

        // 挂到 Job Object：启动器崩了内核会把陶瓦一起清掉。
        try
        {
            _job.AssignProcess(process);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.Warn("陶瓦进程未成功挂到 Job Object，崩溃时可能残留子进程", ex);
        }

        _log.Info($"已启动陶瓦联机工具（PID {pid}）");

        var sessionEstablished = false;
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
            while (DateTimeOffset.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (epoch != Volatile.Read(ref _epoch))
                {
                    throw new OperationCanceledException("启动已取消");
                }

                // 已有实例运行时，新进程只把它的端口写进 port.json 就退出；
                // 必须先读端口文件，再判断进程存活，否则会把正常复用当成启动崩溃。
                var port = await TryReadPortFileAsync(portFile, ct).ConfigureAwait(false);
                if (port is { } value && await ProbeMetaAsync(value, ct).ConfigureAwait(false))
                {
                    // 探测成功瞬间进程可能仍是只写端口就退出的 Secondary 引导进程：
                    // 短暂确认它是否继续存活，退出则按复用处理，不能认作自有实例。
                    var confirmDeadline = DateTimeOffset.UtcNow + ReuseConfirmWindow;
                    var exitedDuringConfirm = false;
                    while (!exitedDuringConfirm && DateTimeOffset.UtcNow < confirmDeadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (epoch != Volatile.Read(ref _epoch))
                        {
                            throw new OperationCanceledException("启动已取消");
                        }

                        exitedDuringConfirm = !IsProcessAlive(process);
                        if (!exitedDuringConfirm)
                        {
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                    }

                    // 只判定一次进程是否已退出；无论何时判定退出，都先复核端口是否仍有人服务：
                    // 有外部实例才算复用，否则就是进程崩溃。锁内不再用新的存活判断改判，避免绕过端口复核。
                    var processExited = exitedDuringConfirm || !IsProcessAlive(process);
                    if (processExited && !await ProbeMetaAsync(value, ct).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException(ProcessExitedMessage);
                    }

                    bool ownsSession;
                    lock (_processLock)
                    {
                        if (epoch != _epoch)
                        {
                            throw new OperationCanceledException("启动已取消");
                        }

                        ownsSession = !processExited;
                        _ownsProcess = ownsSession;
                        if (!ownsSession)
                        {
                            // 复用的引导进程已退出；自有实例则保持 _starting，
                            // 直到 EnsureSessionAsync 登记共享连接后再结束启动阶段。
                            _starting = false;
                            if (ReferenceEquals(_process, process))
                            {
                                _process = null;
                            }
                        }
                    }

                    if (!ownsSession)
                    {
                        // 复用的这个进程已经退出，句柄只能在这里释放：之后再没人持有它。
                        try { process.Dispose(); } catch { }
                    }

                    sessionEstablished = true;
                    _log.Info($"陶瓦 HTTP 端口：{value}（{(ownsSession ? "新实例" : "复用已有实例")}）");
                    var http = new HttpClient(CreateLocalHandler())
                    {
                        BaseAddress = new Uri($"http://127.0.0.1:{value}/"),
                        Timeout = TimeSpan.FromSeconds(8),
                    };
                    return new StartedTerracottaSession(http, ownsSession ? process : null);
                }

                if (!IsProcessAlive(process))
                {
                    throw new InvalidOperationException(
                        "陶瓦联机工具启动后立即退出。可能已有另一个陶瓦实例在运行（如 HMCL 或残留进程），请先关闭后重试。");
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            throw new InvalidOperationException("陶瓦联机工具启动超时（120 秒），请重试。");
        }
        finally
        {
            if (!sessionEstablished)
            {
                var cleanup = false;
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                    {
                        _process = null;
                        _ownsProcess = false;
                        _starting = false;
                        cleanup = true;
                    }
                }

                // 启动失败/超时且进程仍在登记状态：结束并等待退出后释放，避免留下孤儿或仍持锁的旧进程。
                if (cleanup)
                {
                    await TerminateProcessAsync(process, "清理未完成启动的陶瓦进程").ConfigureAwait(false);
                }
            }
        }
    }

    // HMCL 的“抗干扰备用线路”：从官方节点列表拉取备用公共节点，
    // 作为重复的 public_nodes 参数交给陶瓦，由 EasyTier 在主线路不稳定时切换。
    private static async Task<IReadOnlyList<string>> GetPublicNodesAsync(CancellationToken ct)
    {
        var cached = _publicNodes;
        if (cached is not null)
        {
            return cached;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            using var request = new HttpRequestMessage(HttpMethod.Get, NodeListUrl);
            using var response = await DownloadHttp
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            var nodes = new List<string>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("url", out var urlElement))
                {
                    continue;
                }

                var url = urlElement.GetString();
                if (string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                // region 为空表示所有地区可用；非空时只取与当前系统地区一致的节点。
                if (item.TryGetProperty("region", out var regionElement)
                    && regionElement.GetString() is { Length: > 0 } nodeRegion
                    && !nodeRegion.Equals(region, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                nodes.Add(url.Trim());
            }

            _publicNodes = nodes;
            return nodes;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                       or IOException or JsonException)
        {
            // 节点列表只是备用线路，拉不到就按陶瓦内置节点工作。
            return Array.Empty<string>();
        }
    }

    private static async Task<string> BuildActionPathAsync(
        string path,
        string playerName,
        string? room,
        CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(room))
        {
            query.Add($"room={Uri.EscapeDataString(room)}");
        }

        query.Add($"player={Uri.EscapeDataString(playerName)}");

        foreach (var node in await GetPublicNodesAsync(ct).ConfigureAwait(false))
        {
            query.Add($"public_nodes={Uri.EscapeDataString(node)}");
        }

        return path + "?" + string.Join("&", query);
    }

    // 复用的实例可能正在别的房间；/state/scanning 与 /state/guesting 在非 waiting 状态会被静默忽略。
    private static async Task EnsureWaitingAsync(HttpClient http, CancellationToken ct)
    {
        var current = ParseState(await GetAsync(http, "/state", ct).ConfigureAwait(false));
        switch (current?.State)
        {
            case null:
            case "waiting":
                return;
            case "exception":
                await GetAsync(http, "/state/ide", ct).ConfigureAwait(false);
                return;
            default:
                throw new InvalidOperationException(
                    "陶瓦当前已有进行中的房间，请先在陶瓦中返回主页或关闭其他实例的房间。");
        }
    }

    private async Task<TerracottaPollResult> PollAsync(
        HttpClient http,
        string mode,
        int timeoutSeconds,
        int epoch,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        var sawTarget = false;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfSessionFailed(epoch);
            if (epoch != Volatile.Read(ref _epoch))
            {
                throw new OperationCanceledException("启动已取消");
            }

            // 复用的外部实例没有属于我们的进程，只看 HTTP 是否还能响应；
            // 自有进程即使退出回调已清空字段，也会先通过 _failedEpoch 标记被识别。
            Process? ownedProcess;
            lock (_processLock)
            {
                ownedProcess = _ownsProcess && !_starting ? _process : null;
            }

            if (ownedProcess is not null && !IsProcessAlive(ownedProcess))
            {
                await HandleOwnedProcessExitAsync(ownedProcess).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                ThrowIfSessionFailed(epoch);
                if (epoch != Volatile.Read(ref _epoch))
                {
                    throw new OperationCanceledException("启动已取消");
                }
            }

            string body;
            try
            {
                body = await GetAsync(http, "/state", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                           or TaskCanceledException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException("陶瓦请求已取消", ex, ct);
                }

                ThrowIfSessionFailed(epoch);
                // 本地 HTTP 超过 8 秒会抛 TaskCanceledException，按单次失败重试，不能整体中断
                await Task.Delay(500, ct).ConfigureAwait(false);
                continue;
            }

            var parsed = ParseState(body);
            if (parsed is not null)
            {
                var phase = parsed.State switch
                {
                    "waiting" => TerracottaPhase.Waiting,
                    "host-scanning" => TerracottaPhase.HostScanning,
                    "host-starting" => TerracottaPhase.HostStarting,
                    "host-ok" => TerracottaPhase.HostReady,
                    "guest-connecting" => TerracottaPhase.GuestConnecting,
                    "guest-starting" => TerracottaPhase.GuestStarting,
                    "guest-ok" => TerracottaPhase.GuestReady,
                    "exception" or "fatal" or "failed" => TerracottaPhase.Exception,
                    _ => _state.Phase,
                };

                if (mode == "host" && parsed.State is "host-scanning" or "host-starting" or "host-ok")
                {
                    sawTarget = true;
                }
                else if (mode == "join" && parsed.State is "guest-connecting" or "guest-starting" or "guest-ok")
                {
                    sawTarget = true;
                }

                // 已经进入创建/加入流程后又回到 waiting，说明用户点了返回主页。
                if (sawTarget && parsed.State == "waiting")
                {
                    throw new OperationCanceledException("已返回陶瓦主页");
                }

                if (parsed.State != _state.StateRaw || parsed.Index > _state.Index || phase != _state.Phase)
                {
                    Publish(_state with
                    {
                        Phase = phase,
                        StateRaw = parsed.State,
                        Index = parsed.Index,
                        Difficulty = parsed.Difficulty,
                        Profiles = parsed.Profiles,
                        Room = string.IsNullOrWhiteSpace(parsed.Room) ? _state.Room : parsed.Room,
                        Url = string.IsNullOrWhiteSpace(parsed.Url) ? _state.Url : parsed.Url,
                        Running = true,
                    });
                }

                if (parsed.State is "exception" or "fatal" or "failed")
                {
                    try
                    {
                        await GetAsync(http, "/state/ide", ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested
                                               && ex is HttpRequestException or IOException
                                                   or TaskCanceledException or ObjectDisposedException)
                    {
                    }

                    throw new InvalidOperationException($"陶瓦进入异常状态（{parsed.State}），已复位，可重试。");
                }

                if (mode == "host" && parsed.State == "host-ok" && !string.IsNullOrWhiteSpace(parsed.Room))
                {
                    return parsed;
                }

                if (mode == "join" && parsed.State == "guest-ok" && !string.IsNullOrWhiteSpace(parsed.Url))
                {
                    return parsed;
                }
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(mode == "host"
            ? "等待房间号超时，请确认游戏里已经「对局域网开放」。"
            : $"等待连接就绪超时（{timeoutSeconds} 秒），请检查房间码或重试。");
    }

    private static TerracottaPollResult? ParseState(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            var state = root.TryGetProperty("state", out var stateElement) ? stateElement.GetString() : null;
            var room = root.TryGetProperty("room", out var roomElement) ? roomElement.GetString() : null;
            var url = root.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
            var difficulty = root.TryGetProperty("difficulty", out var difficultyElement)
                ? difficultyElement.GetString()
                : null;
            var index = root.TryGetProperty("index", out var indexElement)
                        && indexElement.TryGetInt32(out var value)
                ? value
                : 0;

            var profiles = new List<TerracottaProfile>();
            if (root.TryGetProperty("profiles", out var profilesElement)
                && profilesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in profilesElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    profiles.Add(new TerracottaProfile(
                        GetString(item, "machine_id") ?? string.Empty,
                        GetString(item, "name") ?? "玩家",
                        GetString(item, "vendor") ?? string.Empty,
                        GetString(item, "kind") ?? string.Empty));
                }
            }

            return new TerracottaPollResult(state, room, url, difficulty, index, profiles);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.GetString() : null;

    private static async Task<int?> TryReadPortFileAsync(string path, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);

            if (document.RootElement.TryGetProperty("port", out var portElement)
                && portElement.TryGetInt32(out var port)
                && DirectProtocol.IsValidPort(port))
            {
                return port;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    // 锁文件里的端口可能属于已经退出的旧实例，必须确认 127.0.0.1 上真的是陶瓦。
    private static async Task<bool> ProbeMetaAsync(int port, CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));

            using var response = await ProbeHttp
                .GetAsync($"http://127.0.0.1:{port}/meta", probeCts.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private static bool IsProcessAlive(Process? process)
    {
        if (process is null)
        {
            return false;
        }

        try
        {
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<string> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}：{body[..Math.Min(body.Length, 200)]}");
        }

        return body;
    }

    private async Task DownloadAsync(
        Uri url,
        string targetPath,
        IProgress<TerracottaInstallProgress>? progress,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await DownloadHttp
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? 0;
        var received = 0L;
        var started = Stopwatch.StartNew();

        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
        {
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                if (total > 0)
                {
                    var elapsed = started.Elapsed.TotalSeconds;
                    var speed = elapsed > 0.2 ? received / elapsed : 0;
                    progress?.Report(new TerracottaInstallProgress(
                        Math.Clamp((double)received / total, 0d, 1d),
                        speed));
                }
            }
        }

        progress?.Report(new TerracottaInstallProgress(1d, 0));
    }

    private async Task ExtractAsync(string packagePath, CancellationToken ct)
    {
        var staging = Path.Combine(_directory, "extract-" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(staging);

            await using (var file = File.OpenRead(packagePath))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(gzip, staging, overwriteFiles: true, cancellationToken: ct)
                    .ConfigureAwait(false);
            }

            var extracted = Directory
                .EnumerateFiles(staging, Asset.ExeName, SearchOption.AllDirectories)
                .FirstOrDefault()
                ?? throw new InvalidDataException($"压缩包里没有找到 {Asset.ExeName}");

            File.Move(extracted, BinaryPath, overwrite: true);
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"清理陶瓦工具解压目录失败：{staging}", ex);
            }
        }
    }

    private void SetPhase(TerracottaPhase phase, string? message = null)
    {
        Publish(new TerracottaState
        {
            Phase = phase,
            Message = message,
            BinaryReady = IsBinaryReady(),
            Running = IsProcessAlive(_process),
        });
    }

    private void Publish(TerracottaState state)
    {
        // 与代次/会话字段共用同一把锁，保证并发 Stop、启动与进程退出事件的状态发布顺序一致。
        lock (_processLock)
        {
            _state = state;
            StateChanged?.Invoke(this, state);
        }
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static SocketsHttpHandler CreateLocalHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
    };

    private static HttpClient CreateDownloadClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MCLauncher-Reborn/6.0");
        return client;
    }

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
    }

    public void Dispose()
    {
        Process? process;
        bool owns;
        HttpClient? http;
        CancellationTokenSource? sessionCts;

        lock (_processLock)
        {
            ++_epoch;
            _stopGeneration++;
            _starting = false;
            _failedEpoch = -1;
            _failedMessage = null;
            owns = _ownsProcess;
            http = _localHttp;
            process = _process;
            _localHttp = null;
            _process = null;
            _ownsProcess = false;
            sessionCts = _pollCts;
            _pollCts = null;
        }

        sessionCts?.Cancel();
        sessionCts?.Dispose();

        if (http is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    // 复用的外部实例只退出房间，关闭进程交给它的所有者。
                    http.GetAsync(owns ? "/panic?peaceful=true" : "/state/ide", cts.Token)
                        .GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                }

                http.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        Interlocked.Exchange(ref _busy, 0);

        if (process is not null)
        {
            if (!owns)
            {
                try { process.Dispose(); } catch { }
            }
            else
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }

                    try
                    {
                        process.WaitForExit(3000);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                               or AggregateException or NotSupportedException)
                {
                }
                finally
                {
                    try { process.Dispose(); } catch { }
                }
            }
        }

        // 句柄一关，内核会把 Job 里剩下的子进程都杀掉，启动器被强杀时也靠这个。
        _job.Dispose();
    }

    private sealed record StartedTerracottaSession(HttpClient Http, Process? OwnedProcess);

    private sealed record TerracottaAsset(
        string PackageName,
        string ExeName,
        string PackageSha256,
        string ExeSha256);

    private sealed record TerracottaPollResult(
        string? State,
        string? Room,
        string? Url,
        string? Difficulty,
        int Index,
        IReadOnlyList<TerracottaProfile> Profiles);
}
