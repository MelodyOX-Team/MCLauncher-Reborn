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

    private Process? _process;
    private HttpClient? _localHttp;
    private CancellationTokenSource? _pollCts;
    private TerracottaState _state = new() { Phase = TerracottaPhase.Idle };
    private int _epoch;
    private int _busy;

    // 陶瓦用全局锁保证单实例：锁被占用时新进程只写入已有端口就退出。
    // 这个标志区分“自己拉起的实例”和“复用的外部实例”，决定停止时能否关闭进程。
    private bool _ownsProcess;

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
        return await StartAsync(TerracottaPhase.HostScanning, async http =>
        {
            await EnsureWaitingAsync(http, ct).ConfigureAwait(false);

            var path = await BuildActionPathAsync("/state/scanning", playerName, null, ct)
                .ConfigureAwait(false);
            await GetAsync(http, path, ct).ConfigureAwait(false);

            var final = await PollAsync(http, "host", 45, ct).ConfigureAwait(false);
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

        return await StartAsync(TerracottaPhase.GuestConnecting, async http =>
        {
            await EnsureWaitingAsync(http, ct).ConfigureAwait(false);

            var path = await BuildActionPathAsync("/state/guesting", playerName, code, ct)
                .ConfigureAwait(false);
            await GetAsync(http, path, ct).ConfigureAwait(false);

            var final = await PollAsync(http, "join", 90, ct).ConfigureAwait(false);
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
        ++_epoch;

        var owns = _ownsProcess;
        var http = _localHttp;
        var process = _process;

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
            _localHttp = null;
        }

        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;

        _process = null;
        _busy = 0;
        _ownsProcess = false;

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
                                               or System.ComponentModel.Win32Exception)
                {
                    _log.Warn("停止陶瓦进程失败", ex);
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        Publish(new TerracottaState
        {
            Phase = TerracottaPhase.Idle,
            BinaryReady = IsBinaryReady(),
        });

        return _state;
    }

    private async Task<TerracottaState> StartAsync(
        TerracottaPhase workingPhase,
        Func<HttpClient, Task<TerracottaState>> action,
        CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            throw new InvalidOperationException("陶瓦联机正在启动或运行中，请先关闭当前房间。");
        }

        var epoch = ++_epoch;

        // 每次创建/加入都换一个新的轮询令牌，旧房间的后台刷新会随旧令牌一起取消。
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = new CancellationTokenSource();

        try
        {
            if (!IsBinaryReady())
            {
                throw new InvalidOperationException("请先下载并校验陶瓦联机官方工具。");
            }

            SetPhase(workingPhase, workingPhase switch
            {
                TerracottaPhase.HostScanning => "正在扫描本机游戏端口…",
                TerracottaPhase.GuestConnecting => "正在加入房间…",
                _ => "正在准备陶瓦联机…",
            });

            // 常驻会话：返回主页后再次创建/加入时直接复用已有进程与 HTTP 连接。
            var http = await EnsureSessionAsync(ct).ConfigureAwait(false);
            if (epoch != _epoch)
            {
                throw new OperationCanceledException("启动已取消");
            }

            var ready = await action(http).ConfigureAwait(false);
            if (epoch != _epoch)
            {
                throw new OperationCanceledException("启动已取消");
            }

            Publish(ready);

            // 就绪后成员列表和难度还会继续变化，启动低频刷新直到返回主页或停止房间。
            if (ready.Phase is TerracottaPhase.HostReady or TerracottaPhase.GuestReady
                && _localHttp is { } monitorHttp
                && _pollCts is { } monitorCts)
            {
                var mode = ready.Phase == TerracottaPhase.HostReady ? "host" : "join";
                _ = MonitorReadyAsync(monitorHttp, mode, epoch, monitorCts.Token);
            }

            return ready;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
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
        finally
        {
            if (epoch == _epoch)
            {
                Interlocked.Exchange(ref _busy, 0);
            }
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

            if (epoch != _epoch)
            {
                return;
            }

            try
            {
                var body = await GetAsync(http, "/state", ct).ConfigureAwait(false);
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

    private async Task<HttpClient> EnsureSessionAsync(CancellationToken ct)
    {
        var existing = _localHttp;
        if (existing is not null && (!_ownsProcess || IsProcessAlive(_process)))
        {
            // 自己拉起的实例看进程；复用的外部实例只能探测端口，进程可能随时被对方关掉。
            if (_ownsProcess)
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
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
            }
        }

        existing?.Dispose();
        _localHttp = null;

        var http = await StartProcessAsync(ct).ConfigureAwait(false);
        _localHttp = http;
        return http;
    }

    private async Task<HttpClient> StartProcessAsync(CancellationToken ct)
    {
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
            // 旧进程的退出事件不能影响新会话。
            if (!ReferenceEquals(_process, process))
            {
                return;
            }

            // 不能用 _busy 挡：Ready 后 _busy 已经归 0，会把这个退出事件整个吞掉。
            _process = null;

            // 锁被其他实例持有（例如 HMCL 已经开了陶瓦）时，这个进程只负责把已有端口
            // 写进 port.json 然后退出，属于正常复用，不能把共享连接一起清掉。
            if (!_ownsProcess)
            {
                try { process.Dispose(); } catch { }
                return;
            }

            var http = _localHttp;
            _localHttp = null;
            http?.Dispose();

            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts = null;

            _log.Warn("陶瓦进程已退出");
            Publish(new TerracottaState
            {
                Phase = TerracottaPhase.Idle,
                Error = "陶瓦进程已退出，请重试。",
                BinaryReady = IsBinaryReady(),
            });

            try { process.Dispose(); } catch { }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("无法启动陶瓦联机工具。");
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

        _process = process;
        _log.Info($"已启动陶瓦联机工具（PID {process.Id}）");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            // 已有实例运行时，新进程只把它的端口写进 port.json 就退出；
            // 必须先读端口文件，再判断进程存活，否则会把正常复用当成启动崩溃。
            var port = await TryReadPortFileAsync(portFile, ct).ConfigureAwait(false);
            if (port is { } value && await ProbeMetaAsync(value, ct).ConfigureAwait(false))
            {
                _ownsProcess = IsProcessAlive(process);
                if (!_ownsProcess && ReferenceEquals(_process, process))
                {
                    _process = null;

                    // 复用的这个进程已经退出，句柄只能在这里释放：之后再没人持有它。
                    try { process.Dispose(); } catch { }
                }

                _log.Info($"陶瓦 HTTP 端口：{value}（{(_ownsProcess ? "新实例" : "复用已有实例")}）");
                return new HttpClient(CreateLocalHandler())
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{value}/"),
                    Timeout = TimeSpan.FromSeconds(8),
                };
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
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        var sawTarget = false;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            // 复用的外部实例没有属于我们的进程，只看 HTTP 是否还能响应。
            if (_ownsProcess && !IsProcessAlive(_process))
            {
                throw new InvalidOperationException("陶瓦进程已退出，请重试。");
            }

            string body;
            try
            {
                body = await GetAsync(http, "/state", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && ex is HttpRequestException or IOException or TaskCanceledException)
            {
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
                                               && ex is HttpRequestException or IOException or TaskCanceledException)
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
        _state = state;
        StateChanged?.Invoke(this, state);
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
        ++_epoch;
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;

        var owns = _ownsProcess;
        var http = _localHttp;
        _localHttp = null;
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

        var process = _process;
        _process = null;
        _busy = 0;
        _ownsProcess = false;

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
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        // 句柄一关，内核会把 Job 里剩下的子进程都杀掉，启动器被强杀时也靠这个。
        _job.Dispose();
    }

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
