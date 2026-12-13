using System.IO;
using System.Windows;
using MCLauncher.App.Shell;
using MCLauncher.App.ViewModels;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Logging;
using MCLauncher.Core.Services;
using MCLauncher.Core.Utils;

namespace MCLauncher.App;

public partial class App : Application
{
    public static ServiceContainer Services { get; } = new();

    public static LauncherStack? Stack { get; private set; }

    // 主窗口关闭时已保存过配置，OnExit 不再重复落盘。
    internal static bool ConfigSavedOnExit { get; set; }

    // 批量落盘，退出前要关掉才会把最后一批写完。
    private static FileLogSink? _fileSink;

    // 两个实例同时写配置和账号文件会互相覆盖。
    private static Mutex? _instanceMutex;

    // 启动阶段取消源：页面关闭回调可能在 Dispose 之后触发，必须保留引用并做保护。
    private CancellationTokenSource? _startupCts;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Default.Error("后台任务未观察的异常", args.Exception);
            args.SetObserved();
        };

        var log = Log.Default;

        SplashWindow? splash = null;

        var splashClosed = false;

        CancellationTokenSource? startupCts = null;

        try
        {
            if (!TryAcquireSingleInstance())
            {
                MessageBox.Show(
                    "启动器已经在运行。为避免两个实例同时改写配置和账号文件，本次启动将退出。",
                    "MCLauncher-Reborn",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown();
                return;
            }

            // 拿到互斥体后立刻改为显式退出：后续任何启动失败都不能留下无窗口的残留进程。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 日志目录可能是只读盘 / 无权限（便携版放 Program Files），必须放进统一失败处理。
            _fileSink = new FileLogSink(GetLogDirectory());
            Log.Default.AttachSink(_fileSink);

            AsyncCommandErrors.Handler = exception => log.Error("界面命令执行失败", exception);

            log.Info("================ MCLauncher-Reborn 启动 ================");
            log.Info($"运行目录：{AppContext.BaseDirectory}");

            var store = new JsonConfigStore(GetConfigDirectory(), log);
            var config = new ConfigService(store, log);
            config.Load();

            // 主题要在建窗口之前定下来，否则深色系统会先闪一下浅色
            ThemeService.Initialize(config.Settings.Theme);

            config.EnsureKnownGameFolders(AppContext.BaseDirectory);
            ApplyFirstRunGameWindowSize(config, log);

            // 启动器目录已有 bgskin 就自动切目录模式，不会主动创建。
            var backgroundFolder = BackgroundPicker.FolderPath(AppContext.BaseDirectory);
            if (!config.Settings.BackgroundModeConfigured
                && config.Settings.BackgroundMode == BackgroundMode.None
                && Directory.Exists(backgroundFolder))
            {
                config.Settings.BackgroundMode = BackgroundMode.Folder;
                config.Settings.BackgroundModeConfigured = true;
                log.Info($"检测到 bgskin 目录，背景图切换为目录模式：{backgroundFolder}");
            }

            Services.RegisterSingleton<ILogger>(log);
            Services.RegisterSingleton<IConfigStore>(store);
            Services.RegisterSingleton(config);

            var stack = LauncherStack.Create(config, log);
            Stack = stack;
            Services.RegisterSingleton(stack);

            // 上次自更新留下的 .old，此时旧进程已退出。
            LauncherUpdater.CleanupLeftovers(log);
            var updater = new LauncherUpdater(stack.Downloader, log, AppContext.BaseDirectory);

            // 账号页与初始化向导必须共用同一个实例，否则会重复订阅 stack.Changed。
            var accounts = new AccountsViewModel(stack);
            var setup = new SetupViewModel(stack, needsSetup: !config.Settings.SetupCompleted, accounts);
            config.Save();

            var account = stack.Accounts.Selected;
            log.Info(account is null ? "尚未添加账号，等待初始化设置" : $"当前账号：{account}");

            _ = PrefetchManifestAsync(stack, log);

            var pageFactory = new PageFactory(stack, accounts);
            var homePage = pageFactory.Create(PageFactory.HomePageId);
            var crashOverlay = new CrashOverlayViewModel(stack);

            // 先建回调再建外壳：拖放安装要回写外壳状态栏。
            ShellViewModel? shellViewModelRef = null;
            var dropInstall = new DropInstallViewModel(stack, message =>
            {
                if (shellViewModelRef is not null)
                {
                    shellViewModelRef.StatusText = message;
                }
            });

            var shellViewModel = new ShellViewModel(
                PageFactory.NavItems,
                pageFactory.Create,
                homePage,
                config.Settings.WindowWidth,
                config.Settings.WindowHeight,
                crashOverlay,
                setup,
                dropInstall,
                pageFactory.OpenModpackFromDrop,
                updater);
            shellViewModelRef = shellViewModel;

            crashOverlay.RestartAction = () =>
            {
                shellViewModel.NavigateTo(PageFactory.HomePageId);
                if (homePage is HomeViewModel home)
                {
                    home.RelaunchSelected();
                }
            };

            if (homePage is HomeViewModel launchHome)
            {
                launchHome.AccountRequired += (_, _) => setup.OpenAddAccountForLaunch();
            }

            stack.GameCrashed += (_, args) => crashOverlay.Show(args);

            pageFactory.AttachNavigator(shellViewModel.NavigateTo);
            pageFactory.AttachPageNavigator(shellViewModel.NavigateToPage);
            Services.RegisterSingleton(shellViewModel);

            var window = new MainWindow { DataContext = shellViewModel };

            // 启动页一关进程就会退出，启动阶段先改成 OnExplicitShutdown。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            splash = new SplashWindow();
            splash.Show();

            startupCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _startupCts = startupCts;
            splash.SkipClicked += (_, _) => CancelStartupQuietly(startupCts);
            splash.Closing += (_, _) =>
            {
                splashClosed = true;
                CancelStartupQuietly(startupCts);
            };

            var launcherInfo = new LauncherInfoService(stack.Downloader, log);

            var noticeTask = launcherInfo.FetchNoticeAsync(startupCts.Token);
            var updateTask = launcherInfo.CheckUpdateAsync(startupCts.Token);
            var backgroundTask = BackgroundPicker.PreloadNetworkAsync(
                config.Settings, stack.Downloader, log, startupCts.Token);

            // 不能连着 SetStatus，窗口渲染时只会剩下最后一句。
            var startupStages = new (string Label, Task Task)[]
            {
                ("获取公告", noticeTask),
                ("检查更新", updateTask),
                ("加载背景图", backgroundTask),
            };
            await TrackStartupStagesAsync(splash, startupStages);

            splash.SetStatus("正在准备主界面…");
            await Task.WhenAll(noticeTask, updateTask, backgroundTask);

            if (splashClosed)
            {
                log.Info("启动页已被用户关闭，启动器退出");
                Shutdown();
                return;
            }

            ApplyStartupContent(shellViewModel, noticeTask.Result, updateTask.Result, log);

            // 启动阶段只用预取结果，没拿到就保持默认底图，别让主窗口先默认后换图。
            var prefetchedBackground = backgroundTask.Result;
            BackgroundPicker.Apply(
                window,
                config.Settings,
                AppContext.BaseDirectory,
                stack.Downloader,
                log,
                prefetchedBackground,
                allowNetworkLoad: false);

            // 预取失败/超时 / 用户跳过时启动阶段不会联网，窗口显示后再允许一次，
            // 否则弱网用户整个会话都停在默认底图。
            if (prefetchedBackground is null
                && config.Settings.BackgroundMode == BackgroundMode.Network
                && !string.IsNullOrWhiteSpace(config.Settings.BackgroundUrl))
            {
                window.Loaded += (_, _) => BackgroundPicker.Apply(
                    window,
                    config.Settings,
                    AppContext.BaseDirectory,
                    stack.Downloader,
                    log,
                    preloadedNetworkImage: null,
                    allowNetworkLoad: true);
            }

            // Width/Height 绑定受 DataContext 赋值时序影响，这里直接赋值并钳到最小尺寸。
            window.Width = Math.Max(shellViewModel.InitialWidth, window.MinWidth);
            window.Height = Math.Max(shellViewModel.InitialHeight, window.MinHeight);

            log.Info("外壳已创建，准备显示窗口");
            window.Show();
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            splash.Close();
            log.Info($"窗口已显示：{window.ActualWidth}x{window.ActualHeight}");
        }
        catch (OperationCanceledException) when (splashClosed)
        {
            log.Info("启动页已被用户关闭，启动器退出");
            Shutdown();
        }
        catch (Exception ex)
        {
            log.Error("启动失败", ex);

            // 日志目录不可写时（本次失败的常见原因）文件日志也是空的，至少往 %TEMP% 留一份。
            WriteEmergencyLog(ex);

            // 关闭启动页会再次触发 Closing→Cancel；这里绝不能让它的异常挡住 Shutdown。
            try
            {
                splash?.Close();
            }
            catch (Exception closeEx)
            {
                log.Warn("关闭启动页失败", closeEx);
            }

            MessageBox.Show(
                $"启动器启动失败：{ex.Message}{Environment.NewLine}{Environment.NewLine}详情见日志：{GetLogDirectory()}",
                "MCLauncher-Reborn",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
        finally
        {
            if (ReferenceEquals(_startupCts, startupCts))
            {
                _startupCts = null;
            }

            try
            {
                startupCts?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static void WriteEmergencyLog(Exception ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "MCLauncher-Reborn-startup-error.log");
            File.AppendAllText(
                path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 启动失败：{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // 应急日志本身失败（临时目录不可用等）不能再抛，否则会盖掉真正的启动错误。
        }
    }

    private static void CancelStartupQuietly(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CancelStartupQuietly(_startupCts);

        try
        {
            if (!ConfigSavedOnExit
                && Services.TryResolve<ConfigService>(out var config) && config is not null)
            {
                config.Save();
            }

            Stack?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Default.Error("退出清理失败", ex);
        }
        finally
        {
            Log.Default.Info("================ MCLauncher-Reborn 退出 ================");

            _fileSink?.Dispose();
            _fileSink = null;

            _instanceMutex?.Dispose();
            _instanceMutex = null;

            base.OnExit(e);
        }
    }

    // 互斥体按配置目录派生，便携版放不同目录可以各开一个。
    private static bool TryAcquireSingleInstance()
    {
        var key = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(GetConfigDirectory())))[..16];

        Mutex mutex;
        bool createdNew;
        try
        {
            // Global：多用户 / 远程桌面会话也不能同时写同一份配置与账号文件。
            mutex = new Mutex(initiallyOwned: true, $"Global\\MCLauncher-Reborn-{key}", out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // 没有跨会话权限时退回当前会话内互斥，至少挡住同一用户的重复启动。
            mutex = new Mutex(initiallyOwned: true, $"Local\\MCLauncher-Reborn-{key}", out createdNew);
        }

        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }

        _instanceMutex = mutex;
        return true;
    }

    private static void OnDispatcherUnhandledException(
        object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Default.Error("界面线程未处理的异常", e.Exception);
        MessageBox.Show(
            $"启动器遇到未处理的错误：{e.Exception.Message}"
            + $"{Environment.NewLine}{Environment.NewLine}详情见日志：{GetLogDirectory()}",
            "MCLauncher-Reborn",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static async Task TrackStartupStagesAsync(
        SplashWindow splash,
        IReadOnlyList<(string Label, Task Task)> stages)
    {
        var pending = stages.ToList();
        splash.SetStatus(FormatPendingStages(pending));

        while (pending.Count > 0)
        {
            await Task.WhenAny(pending.Select(stage => stage.Task));

            // 几个阶段可能同时结束。
            pending.RemoveAll(stage => stage.Task.IsCompleted);
            if (pending.Count == 0)
            {
                break;
            }

            splash.SetStatus(FormatPendingStages(pending));
        }
    }

    private static string FormatPendingStages(IReadOnlyList<(string Label, Task Task)> pending) =>
        pending.Count == 1
            ? $"正在{pending[0].Label}…"
            : $"正在{string.Join("、", pending.Select(stage => stage.Label))}…";

    private static void ApplyStartupContent(
        ShellViewModel shell,
        LauncherNotice? notice,
        LauncherUpdate? update,
        ILogger log)
    {
        // 停用公告把 notice.json 的 enabled 设成 false。
        if (notice is not null)
        {
            shell.ShowNotice(notice.Title, notice.Message ?? string.Empty, notice.Url);
            log.Info($"已显示启动公告：{notice.Id}");
        }

        var current = CurrentVersion();
        if (update is null || !LauncherInfoService.IsNewerVersion(update.Version, current))
        {
            return;
        }

        shell.ShowUpdate($"发现新版本 {update.Version}", "点击此处下载并更新到最新版本", update.Url, update);

        log.Info($"发现启动器新版本：{update.Version}（当前 {current}）");
    }

    private static string CurrentVersion()
    {
        var version = typeof(App).Assembly.GetName().Version;
        if (version is null)
        {
            return "0.0.0";
        }

        // 四段版本要带 Revision，否则 6.0.0.1 会被当成 6.0.0 反复提示更新。
        return version.Revision > 0
            ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
            : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static async Task PrefetchManifestAsync(LauncherStack stack, ILogger log)
    {
        try
        {
            await stack.Manifests.GetAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Warn("预热版本清单失败（不影响使用）", ex);
        }
    }

    public static void RefreshBackground()
    {
        if (Current?.MainWindow is not MainWindow window
            || Stack is null
            || !Services.TryResolve<ConfigService>(out var config)
            || config is null)
        {
            return;
        }

        BackgroundPicker.Apply(window, config.Settings, AppContext.BaseDirectory, Stack.Downloader, Log.Default);
    }

    private static string GetConfigDirectory() =>
        LauncherPaths.EnsureConfigDirectory(AppContext.BaseDirectory, Log.Default);

    private static void ApplyFirstRunGameWindowSize(ConfigService config, ILogger log)
    {
        if (!config.IsFirstRun)
        {
            return;
        }

        var (screenWidth, screenHeight) = DisplayMetrics.PrimaryScreenSize();
        var (width, height) = DefaultWindowSize.Choose(screenWidth, screenHeight);

        config.Settings.DefaultWidth = width;
        config.Settings.DefaultHeight = height;

        log.Info(screenWidth > 0 && screenHeight > 0
            ? $"首次使用：按显示器 {screenWidth}x{screenHeight} 自动设定游戏窗口 {width}x{height}"
            : $"首次使用：取不到显示器分辨率，游戏窗口使用 {width}x{height}");
    }

    private static string GetLogDirectory() => Path.Combine(GetConfigDirectory(), "logs");
}
