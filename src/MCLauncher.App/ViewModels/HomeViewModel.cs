using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Connect;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;
using MCLauncher.Core.Utils;

namespace MCLauncher.App.ViewModels;

public sealed class HomeViewModel : ViewModelBase
{
    private const int MaxOutputChars = 60_000;

    private readonly LauncherStack _stack;
    private readonly Action _openInstallNewInstance;
    private readonly AsyncRelayCommand _launchCommand;
    private readonly AsyncRelayCommand _completeCommand;
    private readonly AsyncRelayCommand _upgradeCommand;
    private readonly StringBuilder _launchBuilder = new();
    private readonly StringBuilder _pendingLaunchOutput = new();
    private readonly DispatcherTimer _launchFlushTimer;
    private readonly AvatarService _avatars;
    private readonly DownloadFileRows _launchRows = new();
    private readonly DownloadFileRows _updateRows = new();

    private InstalledVersionInfo? _selectedVersion;
    private bool _hasNoInstances;
    private string _statusText = "就绪";
    private string _launchOutput = string.Empty;
    private bool _hasLaunchOutput;
    private string _lastStage = string.Empty;
    private bool _suppressLaunchOutput;
    private bool _launchFailed;
    private int _launchSession;
    private double _progress;
    private string _launchSpeedText = string.Empty;
    private bool _isUpdateDialogOpen;
    private bool _isUpdating;
    private double _updateProgress;
    private string _updateSpeedText = string.Empty;
    private string _updateStatus = string.Empty;
    private string _updateResult = string.Empty;
    private bool _hasUpdateResult;
    private bool _updateResultFailed;
    private bool _isCheckingUpdate;
    private bool _hasUpdateCheckResult;
    private string _bodyUpdateText = string.Empty;
    private bool _hasBodyUpdate;
    private bool _includeBodyUpdate;
    private string _loaderUpdateText = string.Empty;
    private bool _hasLoaderUpdate;
    private bool _includeLoaderUpdate;
    private ModLoaderKind? _loaderUpdateKind;
    private string? _loaderUpdateVersion;
    private string _modsUpdateText = string.Empty;
    private bool _hasModUpdates;
    private readonly ObservableCollection<ModUpdateItem> _modUpdates = new();
    private string _missingDependenciesText = string.Empty;
    private bool _hasMissingDependencies;
    private bool _includeMissingDependencies;
    private readonly ObservableCollection<MissingDependencyRow> _missingDependencies = new();
    private GameUpdateCheckRequest? _pendingUpdateRequest;
    private bool _isBusy;
    private bool _isLaunching;

    // 游戏输出在后台线程产生，先入队，UI 线程一次取走
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _incomingLaunchLines = new();
    private int _launchLinePostPending;

    private string _accountName = "未选择账号";
    private string _accountTypeText = string.Empty;
    private ImageSource? _accountAvatar;
    private readonly object _avatarLock = new();
    private CancellationTokenSource? _avatarCts;
    private string? _avatarUuid;
    private (string Host, int Port)? _pendingServer;
    private bool _windowHiddenByLaunch;
    private bool _keepVisibleForThisLaunch;

    public HomeViewModel(
        LauncherStack stack,
        Action<string?> openInstanceSettings,
        Action openAccounts,
        Action openInstallNewInstance)
    {
        _stack = stack;
        _openInstallNewInstance = openInstallNewInstance;
        _avatars = new AvatarService(stack.Config.ConfigDirectory, stack.Log);

        OpenFolderCommand = new RelayCommand(OpenGameFolder);
        SettingsCommand = new RelayCommand(() => openInstanceSettings(SelectedVersion?.Id));
        OpenAccountsCommand = new RelayCommand(openAccounts);
        RefreshCommand = new RelayCommand(Refresh);
        CloseUpdateDialogCommand = new RelayCommand(CloseUpdateDialog);
        KeepLauncherVisibleCommand = new RelayCommand(KeepLauncherVisible);
        DismissLauncherVisibilityReminderCommand = new RelayCommand(DismissLauncherVisibilityReminder);

        _launchCommand = new AsyncRelayCommand(LaunchAsync, () => !IsBusy && !IsLaunching);
        _completeCommand = new AsyncRelayCommand(
            OpenUpdateDialogAsync, () => !IsBusy && !IsLaunching && SelectedVersion is not null);
        _upgradeCommand = new AsyncRelayCommand(UpgradeAsync, () => CanUpgrade);
        LaunchCommand = _launchCommand;
        CompleteCommand = _completeCommand;
        UpgradeCommand = _upgradeCommand;

        // 输出每秒几十条，先攒着由 100ms 定时器批量刷，否则每行都要重建整串。
        _launchFlushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _launchFlushTimer.Tick += (_, _) =>
        {
            _launchFlushTimer.Stop();
            FlushLaunchOutput();
        };

        // 游戏每秒可能输出几十行：先入线程安全队列，只投递一次到 UI 线程批量取走。
        _stack.LaunchLog.LineAdded += EnqueueLaunchLine;

        _stack.Changed += (_, _) => UiThread.Post(Refresh);
        Refresh();
    }

    public event EventHandler? AccountRequired;

    public ObservableCollection<InstalledVersionInfo> Versions { get; } = new();

    public InstalledVersionInfo? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (!SetProperty(ref _selectedVersion, value))
            {
                return;
            }

            _stack.Config.Settings.SelectedInstanceId = value?.Id;
            _launchCommand.RaiseCanExecuteChanged();
            _completeCommand.RaiseCanExecuteChanged();

            if (value is not null)
            {
                StatusText = $"已选择 {value.Display}";
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasNoInstances
    {
        get => _hasNoInstances;
        private set
        {
            if (SetProperty(ref _hasNoInstances, value))
            {
                OnPropertyChanged(nameof(PrimaryActionText));
            }
        }
    }

    public string PrimaryActionText => HasNoInstances ? "安装新实例" : "启动游戏";

    public string LaunchOutput
    {
        get => _launchOutput;
        private set => SetProperty(ref _launchOutput, value);
    }

    public bool HasLaunchOutput
    {
        get => _hasLaunchOutput;
        private set => SetProperty(ref _hasLaunchOutput, value);
    }

    public bool IsLaunchFailed
    {
        get => _launchFailed;
        private set => SetProperty(ref _launchFailed, value);
    }

    public string AccountName
    {
        get => _accountName;
        private set => SetProperty(ref _accountName, value);
    }

    public string AccountTypeText
    {
        get => _accountTypeText;
        private set => SetProperty(ref _accountTypeText, value);
    }

    public ImageSource? AccountAvatar
    {
        get => _accountAvatar;
        private set => SetProperty(ref _accountAvatar, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public string LaunchSpeedText
    {
        get => _launchSpeedText;
        private set => SetProperty(ref _launchSpeedText, value);
    }

    public ObservableCollection<InstallFileItem> LaunchFiles => _launchRows.Items;

    public bool IsUpdateDialogOpen
    {
        get => _isUpdateDialogOpen;
        private set => SetProperty(ref _isUpdateDialogOpen, value);
    }

    public bool IsUpdating
    {
        get => _isUpdating;
        private set
        {
            if (SetProperty(ref _isUpdating, value))
            {
                RefreshUpgradeState();
            }
        }
    }

    public double UpdateProgress
    {
        get => _updateProgress;
        private set => SetProperty(ref _updateProgress, value);
    }

    public string UpdateSpeedText
    {
        get => _updateSpeedText;
        private set => SetProperty(ref _updateSpeedText, value);
    }

    public ObservableCollection<InstallFileItem> UpdateFiles => _updateRows.Items;

    public string UpdateStatus
    {
        get => _updateStatus;
        private set => SetProperty(ref _updateStatus, value);
    }

    public string UpdateResult
    {
        get => _updateResult;
        private set
        {
            if (SetProperty(ref _updateResult, value))
            {
                HasUpdateResult = !string.IsNullOrEmpty(value);
            }
        }
    }

    public bool HasUpdateResult
    {
        get => _hasUpdateResult;
        private set => SetProperty(ref _hasUpdateResult, value);
    }

    public bool UpdateResultFailed
    {
        get => _updateResultFailed;
        private set => SetProperty(ref _updateResultFailed, value);
    }

    public bool IsCheckingUpdate
    {
        get => _isCheckingUpdate;
        private set
        {
            if (SetProperty(ref _isCheckingUpdate, value))
            {
                RefreshUpgradeState();
            }
        }
    }

    public bool HasUpdateCheckResult
    {
        get => _hasUpdateCheckResult;
        private set => SetProperty(ref _hasUpdateCheckResult, value);
    }

    public string BodyUpdateText
    {
        get => _bodyUpdateText;
        private set => SetProperty(ref _bodyUpdateText, value);
    }

    public bool HasBodyUpdate
    {
        get => _hasBodyUpdate;
        private set => SetProperty(ref _hasBodyUpdate, value);
    }

    public bool IncludeBodyUpdate
    {
        get => _includeBodyUpdate;
        set
        {
            if (SetProperty(ref _includeBodyUpdate, value))
            {
                RefreshUpgradeState();
            }
        }
    }

    public string LoaderUpdateText
    {
        get => _loaderUpdateText;
        private set => SetProperty(ref _loaderUpdateText, value);
    }

    public bool HasLoaderUpdate
    {
        get => _hasLoaderUpdate;
        private set => SetProperty(ref _hasLoaderUpdate, value);
    }

    public bool IncludeLoaderUpdate
    {
        get => _includeLoaderUpdate;
        set
        {
            if (SetProperty(ref _includeLoaderUpdate, value))
            {
                RefreshUpgradeState();
            }
        }
    }

    public ObservableCollection<ModUpdateItem> ModUpdates => _modUpdates;

    public string ModsUpdateText
    {
        get => _modsUpdateText;
        private set => SetProperty(ref _modsUpdateText, value);
    }

    public bool HasModUpdates
    {
        get => _hasModUpdates;
        private set => SetProperty(ref _hasModUpdates, value);
    }

    public ObservableCollection<MissingDependencyRow> MissingDependencies => _missingDependencies;

    public string MissingDependenciesText
    {
        get => _missingDependenciesText;
        private set => SetProperty(ref _missingDependenciesText, value);
    }

    public bool HasMissingDependencies
    {
        get => _hasMissingDependencies;
        private set => SetProperty(ref _hasMissingDependencies, value);
    }

    public bool IncludeMissingDependencies
    {
        get => _includeMissingDependencies;
        set
        {
            if (SetProperty(ref _includeMissingDependencies, value))
            {
                RefreshUpgradeState();
            }
        }
    }

    public bool CanUpgrade =>
        !IsUpdating
        && !IsCheckingUpdate
        && !IsLaunching
        && ((_hasBodyUpdate && _includeBodyUpdate)
            || (_hasLoaderUpdate && _includeLoaderUpdate)
            || _modUpdates.Any(item => item.IsSelected)
            || (_hasMissingDependencies
                && _includeMissingDependencies
                && _missingDependencies.Any(item => item.IsSelected)));

    public bool IsUpdateBusy => IsUpdating || IsCheckingUpdate;

    private void RefreshUpgradeState()
    {
        OnPropertyChanged(nameof(CanUpgrade));
        OnPropertyChanged(nameof(IsUpdateBusy));
        _upgradeCommand.RaiseCanExecuteChanged();
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
            {
                return;
            }

            _launchCommand.RaiseCanExecuteChanged();
            _completeCommand.RaiseCanExecuteChanged();
        }
    }

    // 从点击启动一直保持到游戏窗口出现（或启动失败），期间禁止更新游戏等会替换文件的操作。
    public bool IsLaunching
    {
        get => _isLaunching;
        private set
        {
            if (!SetProperty(ref _isLaunching, value))
            {
                return;
            }

            _launchCommand.RaiseCanExecuteChanged();
            _completeCommand.RaiseCanExecuteChanged();
            _upgradeCommand.RaiseCanExecuteChanged();
        }
    }

    public ICommand OpenFolderCommand { get; }

    public ICommand LaunchCommand { get; }

    public ICommand CompleteCommand { get; }

    public ICommand SettingsCommand { get; }

    public ICommand CloseUpdateDialogCommand { get; }

    public ICommand UpgradeCommand { get; }

    public ICommand OpenAccountsCommand { get; }

    public ICommand KeepLauncherVisibleCommand { get; }

    public ICommand DismissLauncherVisibilityReminderCommand { get; }

    // 启动游戏时如果「游戏启动后」不是保持可见，提示用户联机需要启动器保持运行。
    public bool ShowLauncherVisibilityReminder =>
        !_stack.Config.Settings.HideLauncherVisibilityReminder
        && _stack.Config.Settings.LauncherVisibility != LauncherVisibilityMode.KeepVisible;

    public ICommand RefreshCommand { get; }

    public void Refresh()
    {
        // 以设置为准：实例改过名的话旧 SelectedVersion.Id 已经不存在。
        var previous = _stack.Config.Settings.SelectedInstanceId ?? SelectedVersion?.Id;

        Versions.Clear();
        foreach (var version in _stack.GetInstalledVersions())
        {
            version.Icon = LoaderIcons.ForInstance(
                _stack.Instances.Load(_stack.GameRoot, version.Id).IconPath,
                version.LoaderName);
            Versions.Add(version);
        }

        SelectedVersion = Versions.FirstOrDefault(v => v.Id == previous) ?? Versions.FirstOrDefault();

        HasNoInstances = Versions.Count == 0;

        var account = _stack.Accounts.Selected;
        AccountName = account?.Name ?? "未选择账号";
        AccountTypeText = account is null
            ? "启动时自动创建账号"
            : account.IsMicrosoft ? "微软账户"
            : account.IsExternal ? "外置登录"
            : "离线模式";
        UpdateAccountAvatar(account);

        if (Versions.Count == 0)
        {
            StatusText = "还没有实例，点右下角「安装新实例」开始。";
        }
    }

    public void RelaunchSelected()
    {
        if (_launchCommand.CanExecute(null))
        {
            _launchCommand.Execute(null);
        }
    }

    public void SelectAndLaunch(string versionId) => SelectAndLaunch(versionId, server: null);

    public void SelectAndLaunchServer(string versionId, string host, int port) =>
        SelectAndLaunch(versionId, (host, port));

    private void SelectAndLaunch(string versionId, (string Host, int Port)? server)
    {
        _pendingServer = server;
        Refresh();

        var target = Versions.FirstOrDefault(v =>
            string.Equals(v.Id, versionId, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            _pendingServer = null;
            StatusText = $"找不到实例 {versionId}，可能已被删除。";
            return;
        }

        SelectedVersion = target;
        if (_launchCommand.CanExecute(null))
        {
            _launchCommand.Execute(null);
        }
        else
        {
            _pendingServer = null;
        }
    }

    private void UpdateAccountAvatar(Account? account)
    {
        if (string.Equals(_avatarUuid, account?.Uuid, StringComparison.Ordinal))
        {
            return;
        }

        _avatarUuid = account?.Uuid;
        CancelAvatarLoad();

        if (account is null)
        {
            AccountAvatar = AvatarService.DefaultHeadFor(string.Empty);
            return;
        }

        var cached = account.IsExternal && !string.IsNullOrWhiteSpace(account.AuthServer)
            ? _avatars.TryGetCachedExternalHead(account.AuthServer!, account.Uuid)
            : account.IsMicrosoft
                ? _avatars.TryGetCachedHead(account.Uuid)
                : _avatars.TryGetCachedPremiumHead(account.Name);

        AccountAvatar = cached ?? AvatarService.DefaultHeadFor(account.Uuid);
        if (cached is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_avatarLock)
        {
            _avatarCts = cts;
        }

        if (account.IsMicrosoft || account.IsExternal)
        {
            _ = LoadAccountAvatarAsync(account, cts);
        }
        else
        {
            _ = LoadOfflineAccountAvatarAsync(account, cts);
        }
    }

    // 取消旧头像加载：先与后台收尾互斥地摘下引用，再取消；后台任务可能刚好释放了 CTS。
    private void CancelAvatarLoad()
    {
        CancellationTokenSource? previous;
        lock (_avatarLock)
        {
            previous = _avatarCts;
            _avatarCts = null;
        }

        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task LoadOfflineAccountAvatarAsync(Account account, CancellationTokenSource cts)
    {
        try
        {
            var image = await _avatars
                .TryLoadPremiumHeadByNameAsync(account.Name, cts.Token)
                .ConfigureAwait(false);

            if (image is null)
            {
                return;
            }

            UiThread.Post(() =>
            {
                if (!cts.IsCancellationRequested && string.Equals(_avatarUuid, account.Uuid, StringComparison.Ordinal))
                {
                    AccountAvatar = image;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("加载离线账号的正版头像失败", ex);
        }
        finally
        {
            lock (_avatarLock)
            {
                if (ReferenceEquals(_avatarCts, cts))
                {
                    _avatarCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private async Task LoadAccountAvatarAsync(Account account, CancellationTokenSource cts)
    {
        try
        {
            var image = account.IsExternal && !string.IsNullOrWhiteSpace(account.AuthServer)
                ? await _avatars.LoadExternalHeadAsync(account.AuthServer!, account.Uuid, cts.Token).ConfigureAwait(false)
                : await _avatars.LoadMicrosoftHeadAsync(account.Uuid, cts.Token).ConfigureAwait(false);

            if (image is null)
            {
                return;
            }

            UiThread.Post(() =>
            {
                if (!cts.IsCancellationRequested && string.Equals(_avatarUuid, account.Uuid, StringComparison.Ordinal))
                {
                    AccountAvatar = image;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("加载账号头像失败", ex);
        }
        finally
        {
            lock (_avatarLock)
            {
                if (ReferenceEquals(_avatarCts, cts))
                {
                    _avatarCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private (LaunchOptions Options, string? JavaPath, bool JavaIsExplicit) BuildLaunchOptions(
        InstalledVersionInfo version,
        (string Host, int Port)? server)
    {
        var settings = _stack.Config.Settings;
        var instance = _stack.Instances.Load(_stack.GameRoot, version.Id);

        var mode = instance.WindowMode ?? settings.WindowMode;

        // 实例尺寸只在实例明确选择窗口化且宽高有效时生效；
        // 跟随全局 / 全屏 / 最大化一律使用全局默认尺寸，避免旧配置残留覆盖全局分辨率。
        var width = settings.DefaultWidth;
        var height = settings.DefaultHeight;
        if (instance.WindowMode == GameWindowMode.Windowed
            && instance.Width > 0
            && instance.Height > 0)
        {
            width = instance.Width.Value;
            height = instance.Height.Value;
        }

        // 最大化其实是按主屏分辨率窗口化启动。
        if (mode == GameWindowMode.Maximized)
        {
            var screen = DisplayMetrics.PrimaryScreenSize();
            if (screen.Width > 0 && screen.Height > 0)
            {
                width = screen.Width;
                height = screen.Height;
            }
        }

        var instanceJavaPath = string.IsNullOrWhiteSpace(instance.JavaPath) ? null : instance.JavaPath;
        var javaPath = instanceJavaPath ?? (string.IsNullOrWhiteSpace(settings.JavaPath) ? null : settings.JavaPath);

        var quickPlay = ResolveQuickPlay(settings, server);

        var options = new LaunchOptions
        {
            MaxMemoryMb = instance.MaxMemoryMb ?? settings.MaxMemoryMb,
            MinMemoryMb = instance.MinMemoryMb ?? settings.MinMemoryMb,
            Width = width,
            Height = height,
            WindowMode = mode,
            ExtraJvmArgs = string.IsNullOrWhiteSpace(instance.ExtraJvmArgs)
                ? settings.ExtraJvmArgs
                : instance.ExtraJvmArgs,
            ExtraGameArgs = string.IsNullOrWhiteSpace(instance.ExtraGameArgs)
                ? settings.ExtraGameArgs
                : instance.ExtraGameArgs,
            ServerIp = quickPlay.Host,
            ServerPort = quickPlay.Port,
            QuickPlayMode = quickPlay.Mode,
            QuickPlayWorld = quickPlay.World,
            QuickPlayRealmsId = quickPlay.RealmsId,
            WorkingDirectory = settings.LaunchWorkingDirectory,
            EnvironmentVariables = EnvironmentVariables.Parse(settings.EnvironmentVariablesText),
            ProcessPriority = settings.ProcessPriority,
            WrapperCommand = settings.WrapperCommand,
            GameVersion = version.VersionText,
            CompleteBeforeLaunch = !settings.SkipIntegrityCheck,
            LauncherName = "MCLauncher-Reborn",
            LauncherVersion = "6.0",
            VersionType = string.IsNullOrWhiteSpace(instance.VersionType)
                ? settings.VersionType
                : instance.VersionType,
            ForceVersionTypeDisplay = instance.ForceVersionTypeDisplay == true,
        };

        return (options, javaPath, instanceJavaPath is not null);
    }

    private (QuickPlayMode Mode, string? Host, int Port, string? World, string? RealmsId) ResolveQuickPlay(
        AppSettings settings,
        (string Host, int Port)? server)
    {
        if (server is not null)
        {
            return (QuickPlayMode.Multiplayer, server.Value.Host, server.Value.Port, null, null);
        }

        switch (settings.QuickPlayMode)
        {
            case QuickPlayMode.Multiplayer:
                if (string.IsNullOrWhiteSpace(settings.QuickPlayServer))
                {
                    return (QuickPlayMode.None, null, 25565, null, null);
                }

                if (DirectProtocol.TryParseAddress(settings.QuickPlayServer!, out var host, out var port))
                {
                    return (QuickPlayMode.Multiplayer, host, port, null, null);
                }

                _stack.Log.Warn($"快速游玩的服务器地址无效，已忽略：{settings.QuickPlayServer}");
                return (QuickPlayMode.None, null, 25565, null, null);

            case QuickPlayMode.Singleplayer when !string.IsNullOrWhiteSpace(settings.QuickPlayWorld):
                return (QuickPlayMode.Singleplayer, null, 25565, settings.QuickPlayWorld!.Trim(), null);

            case QuickPlayMode.Realms when !string.IsNullOrWhiteSpace(settings.QuickPlayRealmsId):
                return (QuickPlayMode.Realms, null, 25565, null, settings.QuickPlayRealmsId!.Trim());

            default:
                return (QuickPlayMode.None, null, 25565, null, null);
        }
    }

    private string ResolveLaunchDirectory(InstalledVersionInfo version)
    {
        var settings = _stack.Config.Settings;
        if (!string.IsNullOrWhiteSpace(settings.LaunchWorkingDirectory))
        {
            var value = settings.LaunchWorkingDirectory!.Trim();
            return Path.IsPathRooted(value) ? value : Path.Combine(_stack.GameRoot, value);
        }

        return _stack.GetInstanceDirectory(version.Id, _stack.IsIsolated(version.Id));
    }

    private void OnCommandOutput(string line)
    {
        _stack.LaunchLog.Append(line);
        _stack.Log.Info($"[命令] {line}");
    }

    private async Task<JavaInfo?> EnsureJavaAsync(
        InstalledVersionInfo version,
        string? configuredPath,
        bool explicitChoice)
    {
        // 版本解析和 Java 探测都会做磁盘 IO，探测还会等 java -version 最长 15 秒，不能占 UI 线程。
        var required = await Task.Run(
            () => _stack.Repository.Resolve(_stack.GameRoot, version.Id).RequiredJavaMajor);

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var configured = await Task.Run(() => _stack.Java.Probe(configuredPath!));

            if (configured is null && explicitChoice)
            {
                throw new InvalidOperationException($"指定的 Java 不可用：{configuredPath}");
            }

            if (configured is not null && explicitChoice)
            {
                // 实例里手选的 Java 一律尊重，版本不匹配只记一笔，方便查崩溃。
                if (configured.MajorVersion != required)
                {
                    var warning =
                        $"实例指定的 Java {configured.MajorVersion} 与 {version.Id} 要求的 Java {required} 不一致，仍按指定值启动。";
                    _stack.Log.Warn(warning);
                    AppendLaunchLine(warning);
                }

                return configured;
            }

            if (configured is null)
            {
                var missing = $"设置里的 Java 已不可用：{configuredPath}，改为按版本自动选择。";
                _stack.Log.Warn(missing);
                AppendLaunchLine(missing);
                StatusText = missing;
            }
            else if (_stack.Java.SelectBest(required, new[] { configured }) is not null)
            {
                return configured;
            }
            else
            {
                // 全局设置的 Java 只是偏好：拿 25 跑 1.7.10 会直接崩，必须按版本换。
                var message =
                    $"已配置的 Java {configured.MajorVersion} 不适用于 {version.Id}（需要 Java {required}），改为自动选择。";
                _stack.Log.Info(message);
                AppendLaunchLine(message);
                StatusText = message;
            }
        }

        var available = await Task.Run(() => _stack.Java.SelectBest(required));
        if (available is not null)
        {
            return available;
        }

        StatusText = $"未找到合适的 Java {required}，正在准备下载 Zulu JDK {required}…";
        AppendLaunchLine($"未找到可用的 Java {required}（64 位），将自动下载官方 Zulu JDK {required}。");
        _stack.Log.Info($"没有可用的 Java {required}，开始从 Azul 下载 Zulu JDK");

        try
        {
            var info = await _stack.ZuluJava.EnsureAsync(
                required,
                new Progress<JavaRuntimeProgress>(OnJavaProgress));

            AppendLaunchLine($"Java {info.MajorVersion} 已就绪：{info.Path}");
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"缺少 Java {required}，自动下载失败：{ex.Message}", ex);
        }
    }

    private void OnJavaProgress(JavaRuntimeProgress progress)
    {
        Progress = progress.Fraction;
        LaunchSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
        _launchRows.Update(progress.ActiveFiles);
        StatusText = progress.Stage;

        if (!string.Equals(_lastStage, progress.Stage, StringComparison.Ordinal))
        {
            _lastStage = progress.Stage;
            AppendLaunchLine(progress.Stage);
        }
    }

    private async Task LaunchAsync()
    {
        var version = SelectedVersion;
        if (version is null)
        {
            _openInstallNewInstance();
            return;
        }

        var server = _pendingServer;
        _pendingServer = null;

        var account = _stack.Accounts.Selected;
        if (account is null)
        {
            AccountRequired?.Invoke(this, EventArgs.Empty);
            StatusText = "尚未添加账号，请先添加账号后再启动。";
            return;
        }

        var launchedAt = DateTime.Now;
        var instanceDirectory = _stack.GetInstanceDirectory(version.Id, _stack.IsIsolated(version.Id));

        IsBusy = true;
        IsLaunching = true;
        _keepVisibleForThisLaunch = false;
        Progress = 0;
        LaunchSpeedText = string.Empty;
        _launchRows.Clear();
        IsLaunchFailed = false;
        var session = ++_launchSession;
        ResetLaunchOutput();
        HasLaunchOutput = true;
        _suppressLaunchOutput = false;
        _lastStage = string.Empty;
        StatusText = $"正在准备启动 {version.Display} …";
        AppendLaunchLine($"开始启动 {version.Id}");
        _stack.LaunchLog.Clear();

        GameProcess? process = null;

        try
        {
            if (account.IsDisabled)
            {
                throw new InvalidOperationException(
                    $"账号「{account.Name}」已失效（{account.DisabledReason ?? "需要重新登录"}），"
                    + "请到「账号」页重新登录或切换账号。");
            }

            // 外置登录的 token 可能被服务器注销，微软的也快过期了，启动前都刷一遍。
            if (account.IsMicrosoft || account.IsExternal)
            {
                StatusText = account.IsExternal ? "正在验证外置登录…" : "正在验证微软账号…";
                AppendLaunchLine(StatusText);

                try
                {
                    account = await _stack.AccountHealth.PrepareForLaunchAsync(account);
                }
                catch (AccountUnavailableException)
                {
                    _stack.RaiseChanged();
                    throw;
                }
            }

            _stack.Config.Save();

            // 原版基底可能被误删，起之前先补齐继承链。
            StatusText = "正在检查实例依赖…";
            var repaired = await _stack.EnsureInheritanceChainAsync(
                version.Id,
                new Progress<InstallProgress>(OnInstallProgress));

            if (repaired.Count > 0)
            {
                AppendLaunchLine($"已自动补装缺失的基础版本：{string.Join("、", repaired)}");
            }

            var (options, javaPath, javaIsExplicit) = BuildLaunchOptions(version, server);
            var java = await EnsureJavaAsync(version, javaPath, javaIsExplicit);

            var preLaunch = _stack.Config.Settings.PreLaunchCommand;
            if (!string.IsNullOrWhiteSpace(preLaunch))
            {
                var commandDirectory = ResolveLaunchDirectory(version);
                Directory.CreateDirectory(commandDirectory);

                StatusText = "正在执行启动前命令…";
                AppendLaunchLine($"执行启动前命令：{preLaunch}");
                var exitCode = await ShellCommand.RunAsync(preLaunch!, commandDirectory, OnCommandOutput);
                if (exitCode != 0)
                {
                    throw new InvalidOperationException($"启动前命令执行失败（退出码 {exitCode}）");
                }
            }

            var request = new GameLaunchRequest
            {
                GameRoot = _stack.GameRoot,
                VersionId = version.Id,
                Account = account,
                Options = options,
                Isolated = _stack.IsIsolated(version.Id),
                JavaOverride = java,
                AuthlibCacheDirectory = _stack.Config.ConfigDirectory,
                ConfigDirectory = _stack.Config.ConfigDirectory,
            };

            process = await _stack.LaunchService.LaunchAsync(
                request,
                _stack.LaunchLog,
                new Progress<InstallProgress>(OnInstallProgress));

            Progress = 1;
            LaunchSpeedText = string.Empty;
            _launchRows.Clear();
            StatusText = "等待游戏窗口出现…";
            AppendLaunchLine($"游戏已启动（PID {process.Id}），等待游戏窗口出现…");

            _suppressLaunchOutput = true;
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"启动 {version.Id} 失败", ex);
            StatusText = "启动失败：" + ex.Message;
            AppendLaunchLine(StatusText);
            Progress = 0;
            LaunchSpeedText = string.Empty;
            _launchRows.Clear();
            IsLaunchFailed = true;
        }
        finally
        {
            IsBusy = false;
        }

        // 先盯退出，否则等窗口出现那段时间崩了会漏掉分析。
        if (process is not null)
        {
            _ = WatchExitAsync(process, version, instanceDirectory, launchedAt);
        }

        try
        {
            await HideLaunchPanelAsync(session, process);
        }
        finally
        {
            // 游戏窗口出现/启动失败/被新一次启动接管后才允许更新游戏
            if (session == _launchSession)
            {
                IsLaunching = false;
            }
        }
    }

    private async Task HideLaunchPanelAsync(int session, GameProcess? process)
    {
        // 启动失败（process 为空）时保留面板和输出，等用户手动关闭或下次启动再清理；
        // 3 秒后自动清空会让人来不及看失败原因。
        if (process is null)
        {
            return;
        }

        var appeared = await WaitForGameWindowAsync(process, session);
        if (session != _launchSession)
        {
            return;
        }

        if (appeared)
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        if (session != _launchSession)
        {
            return;
        }

        HasLaunchOutput = false;
        IsLaunchFailed = false;
        Progress = 0;
        LaunchSpeedText = string.Empty;
        _launchRows.Clear();
        ResetLaunchOutput();

        // 游戏要是在这 3 秒里退了就别再隐藏/关闭，否则崩溃诊断界面会被盖掉。
        if (appeared && process is not null && !process.HasExited)
        {
            ApplyLauncherVisibility();
        }
    }

    private async Task<bool> WaitForGameWindowAsync(GameProcess process, int session)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);

        while (DateTime.UtcNow < deadline)
        {
            if (session != _launchSession || process.HasExited)
            {
                return false;
            }

            if (process.MainWindowHandle != IntPtr.Zero)
            {
                StatusText = "游戏窗口已出现，启动完成";
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300));
        }

        _stack.Log.Warn("等待游戏窗口出现超时（5 分钟），自动收起启动面板");
        StatusText = "等待游戏窗口超时，详情请看启动日志";
        return false;
    }

    private async Task OpenUpdateDialogAsync()
    {
        var version = SelectedVersion;
        if (version is null)
        {
            return;
        }

        _pendingUpdateRequest = new GameUpdateCheckRequest
        {
            GameRoot = _stack.GameRoot,
            InstanceId = version.Id,
            InstanceDirectory = _stack.GetInstanceDirectory(
                version.Id, _stack.IsIsolated(version.Id)),
            BaseVersionId = version.BaseVersionId,
            LoaderName = version.HasLoader ? version.LoaderName : null,
            LoaderVersion = version.LoaderVersion,
        };

        IsUpdateDialogOpen = true;
        HasUpdateCheckResult = false;
        _hasBodyUpdate = false;
        _hasLoaderUpdate = false;
        _hasModUpdates = false;
        _modUpdates.Clear();
        _missingDependencies.Clear();
        _hasMissingDependencies = false;
        _includeMissingDependencies = false;
        MissingDependenciesText = string.Empty;
        BodyUpdateText = string.Empty;
        LoaderUpdateText = string.Empty;
        ModsUpdateText = string.Empty;
        UpdateProgress = 0;
        UpdateSpeedText = string.Empty;
        _updateRows.Clear();
        UpdateResult = string.Empty;
        UpdateResultFailed = false;
        UpdateStatus = "正在检查更新…";
        IsCheckingUpdate = true;
        IsBusy = true;

        try
        {
            var result = await _stack.GameUpdates.CheckAsync(
                _pendingUpdateRequest,
                _stack.Config.Settings.DefaultContentSource,
                new Progress<string>(message => UpdateStatus = message));

            ApplyUpdateCheckResult(result);
            UpdateStatus = "检查完成，勾选要升级的项目后点「一键升级」。";
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"检查 {version.Id} 的更新失败", ex);
            UpdateStatus = "检查失败：" + ex.Message;
        }
        finally
        {
            IsCheckingUpdate = false;
            IsBusy = false;
        }
    }

    private void ApplyUpdateCheckResult(GameUpdateCheckResult result)
    {
        HasBodyUpdate = result.Body.MissingCount > 0;
        BodyUpdateText = HasBodyUpdate
            ? $"发现 {result.Body.MissingCount} 个缺失或损坏的文件，可一键修复"
            : "文件完整，无需修复";
        IncludeBodyUpdate = HasBodyUpdate;

        var loader = result.Loader;
        HasLoaderUpdate = loader.HasUpdate;
        _loaderUpdateKind = loader.Kind;
        _loaderUpdateVersion = loader.LatestVersion;

        var loaderText = string.IsNullOrWhiteSpace(loader.CurrentVersion)
            ? loader.Name
            : $"{loader.Name} {loader.CurrentVersion}";
        LoaderUpdateText = loader.HasUpdate
            ? $"已安装 {loaderText}，可升级到 {loader.LatestVersion}"
            : string.Equals(loader.Name, "原版", StringComparison.Ordinal)
                ? "当前为原版，没有可自动升级的加载器"
                : string.IsNullOrWhiteSpace(loader.UnavailableReason)
                    ? $"已安装 {loaderText}，已是最新"
                    : $"已安装 {loaderText}，{loader.UnavailableReason}";
        IncludeLoaderUpdate = HasLoaderUpdate;

        _modUpdates.Clear();
        foreach (var update in result.Mods.Updates)
        {
            _modUpdates.Add(new ModUpdateItem(update, RefreshUpgradeState));
        }

        HasModUpdates = _modUpdates.Count > 0;
        ModsUpdateText = result.ModsCheckFailed
            ? "模组检查失败，可稍后重新检查"
            : result.Mods.Checked == 0
                ? "没有安装模组"
                : result.Mods.Updates.Count == 0
                    ? $"检查 {result.Mods.Checked} 个模组，全部已是最新"
                    : $"检查 {result.Mods.Checked} 个模组，{result.Mods.Updates.Count} 个可更新";

        _missingDependencies.Clear();
        foreach (var dependency in result.MissingDependencies)
        {
            _missingDependencies.Add(new MissingDependencyRow(dependency, RefreshUpgradeState));
        }

        HasMissingDependencies = _missingDependencies.Count > 0;
        IncludeMissingDependencies = HasMissingDependencies;
        MissingDependenciesText = result.DependenciesCheckFailed
            ? "前置模组检查失败，可稍后重新检查"
            : !result.DependenciesChecked
                ? "没有可检查的模组或缺少游戏版本，已跳过前置检查"
                : _missingDependencies.Count == 0
                    ? "必需的前置模组都已安装"
                    : $"发现 {_missingDependencies.Count} 个必需的前置模组尚未安装";

        HasUpdateCheckResult = true;
        RefreshUpgradeState();
    }

    private async Task UpgradeAsync()
    {
        var request = _pendingUpdateRequest;
        if (request is null || !CanUpgrade)
        {
            return;
        }

        var progress = new Progress<InstallProgress>(OnUpdateProgress);
        var completed = new List<string>();
        var failures = new List<string>();

        IsUpdating = true;
        IsBusy = true;
        UpdateProgress = 0;
        UpdateSpeedText = string.Empty;
        _updateRows.Clear();
        UpdateResult = string.Empty;
        UpdateResultFailed = false;

        try
        {
            if (_hasBodyUpdate && IncludeBodyUpdate)
            {
                UpdateStatus = "正在修复游戏本体文件…";
                var report = await _stack.GameUpdates.RepairBodyAsync(
                    request, _stack.BuildInstallOptions(), progress);

                if (report.Success)
                {
                    completed.Add($"本体文件修复 {report.Downloaded} 个");

                    // natives 失败不影响本次修复结果，用提示而不是"升级失败"来展示。
                    if (report.Failures.Count > 0)
                    {
                        completed.Add(
                            $"{report.Failures.Count} 个 natives 解压失败（游戏可能缺少 DLL，可稍后重试修复）");
                    }
                }
                else
                {
                    failures.Add($"本体仍有 {report.Failed} 个文件未能下载");
                }
            }

            if (_hasLoaderUpdate && IncludeLoaderUpdate
                && _loaderUpdateKind is { } kind && _loaderUpdateVersion is { } targetVersion)
            {
                var loaderName = ModLoaderService.DisplayName(kind);
                UpdateStatus = $"正在原地升级 {loaderName} 到 {targetVersion}…";
                await _stack.GameUpdates.UpgradeLoaderAsync(
                    request, kind, targetVersion, _stack.BuildInstallOptions(), progress);

                completed.Add($"{loaderName} 已升级到 {targetVersion}");
            }

            var selectedMods = _modUpdates
                .Where(item => item.IsSelected)
                .Select(item => item.Update)
                .ToList();

            if (selectedMods.Count > 0)
            {
                UpdateStatus = $"正在更新 {selectedMods.Count} 个模组…";
                var succeeded = await _stack.GameUpdates.UpgradeModsAsync(
                    request.InstanceDirectory, selectedMods, progress);

                completed.Add($"模组更新 {succeeded}/{selectedMods.Count} 个");

                if (succeeded < selectedMods.Count)
                {
                    failures.Add($"{selectedMods.Count - succeeded} 个模组更新失败");
                }
            }

            var selectedDependencyRows = _missingDependencies
                .Where(item => item.IsSelected)
                .ToList();

            if (selectedDependencyRows.Count > 0)
            {
                UpdateStatus = $"正在安装 {selectedDependencyRows.Count} 个缺失的前置模组…";
                var selectedDependencies = selectedDependencyRows
                    .Select(item => item.Dependency)
                    .ToList();

                var failed = await _stack.GameUpdates.InstallMissingDependenciesAsync(
                    request.InstanceDirectory, selectedDependencies, progress);

                var succeeded = selectedDependencies.Count - failed.Count;

                foreach (var row in selectedDependencyRows)
                {
                    if (!failed.Contains(row.Dependency))
                    {
                        _missingDependencies.Remove(row);
                    }
                }

                HasMissingDependencies = _missingDependencies.Count > 0;
                MissingDependenciesText = HasMissingDependencies
                    ? $"发现 {_missingDependencies.Count} 个必需的前置模组尚未安装"
                    : "必需的前置模组都已安装";

                completed.Add($"前置模组安装 {succeeded}/{selectedDependencies.Count} 个");

                if (failed.Count > 0)
                {
                    failures.Add($"{failed.Count} 个前置模组安装失败");
                }
            }

            UpdateProgress = 1;
            UpdateSpeedText = string.Empty;
            UpdateResultFailed = failures.Count > 0;
            UpdateResult = failures.Count > 0
                ? "部分升级失败：" + string.Join("；", failures)
                : completed.Count == 0
                    ? "没有勾选可升级的项目。"
                    : "升级完成：" + string.Join("；", completed);
            UpdateStatus = UpdateResultFailed ? "部分升级失败" : "升级完成";
            StatusText = UpdateResult;

            if (failures.Count == 0)
            {
                HasUpdateCheckResult = false;
                _hasBodyUpdate = false;
                _hasLoaderUpdate = false;
                _hasModUpdates = false;
                _modUpdates.Clear();
                _missingDependencies.Clear();
                _hasMissingDependencies = false;
                _includeMissingDependencies = false;
                BodyUpdateText = string.Empty;
                LoaderUpdateText = string.Empty;
                ModsUpdateText = string.Empty;
                MissingDependenciesText = string.Empty;
                RefreshUpgradeState();
            }

            _stack.RaiseChanged();
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"升级 {request.InstanceId} 失败", ex);
            UpdateStatus = "升级中断";
            UpdateResultFailed = true;
            UpdateResult = "升级失败：" + ex.Message;
            StatusText = UpdateResult;
        }
        finally
        {
            UpdateSpeedText = string.Empty;
            _updateRows.Clear();
            IsUpdating = false;
            IsBusy = false;
        }
    }

    private void CloseUpdateDialog()
    {
        if (IsUpdating || IsCheckingUpdate)
        {
            return;
        }

        IsUpdateDialogOpen = false;
    }

    private void OnUpdateProgress(InstallProgress progress)
    {
        UpdateProgress = progress.Fraction;
        UpdateSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
        _updateRows.Update(progress.ActiveFiles);
        UpdateStatus = progress.Total > 0
            ? $"{progress.Stage} {progress.Completed}/{progress.Total}"
            : progress.Stage;
    }

    private void OnInstallProgress(InstallProgress progress)
    {
        Progress = progress.Fraction;
        LaunchSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
        _launchRows.Update(progress.ActiveFiles);
        StatusText = progress.Total > 0
            ? $"{progress.Stage} {progress.Completed}/{progress.Total}"
            : progress.Stage;

        if (!string.Equals(_lastStage, progress.Stage, StringComparison.Ordinal))
        {
            _lastStage = progress.Stage;
            AppendLaunchLine($"{progress.Stage}…");
        }
    }

    private void EnqueueLaunchLine(string line)
    {
        _incomingLaunchLines.Enqueue(line);

        // 队列里已有待处理行时不再重复投递，避免每行都切一次 UI 线程
        if (Interlocked.Exchange(ref _launchLinePostPending, 1) == 0)
        {
            UiThread.Post(DrainLaunchLines);
        }
    }

    private void DrainLaunchLines()
    {
        Interlocked.Exchange(ref _launchLinePostPending, 0);

        while (_incomingLaunchLines.TryDequeue(out var line))
        {
            AppendLaunchLine(line);
        }
    }

    private void AppendLaunchLine(string? line)
    {
        if (_suppressLaunchOutput || string.IsNullOrEmpty(line))
        {
            return;
        }

        _pendingLaunchOutput.AppendLine(line);
        if (!_launchFlushTimer.IsEnabled)
        {
            _launchFlushTimer.Start();
        }
    }

    private void FlushLaunchOutput()
    {
        if (_pendingLaunchOutput.Length == 0)
        {
            return;
        }

        _launchBuilder.Append(_pendingLaunchOutput);
        _pendingLaunchOutput.Clear();

        if (_launchBuilder.Length > MaxOutputChars)
        {
            _launchBuilder.Remove(0, _launchBuilder.Length - MaxOutputChars);
        }

        LaunchOutput = _launchBuilder.ToString();
    }

    private void ResetLaunchOutput()
    {
        _launchFlushTimer.Stop();
        _pendingLaunchOutput.Clear();
        _launchBuilder.Clear();

        // 上一次启动遗留的输出不能混进新会话
        while (_incomingLaunchLines.TryDequeue(out _))
        {
        }

        Interlocked.Exchange(ref _launchLinePostPending, 0);
        LaunchOutput = string.Empty;
    }

    private async Task WatchExitAsync(
        GameProcess process,
        InstalledVersionInfo version,
        string instanceDirectory,
        DateTime launchedAt)
    {
        try
        {
            var exitCode = await process.WaitForExitAsync();
            _stack.Log.Info($"游戏进程已退出：{exitCode}");

            // 强制显示版本类型时生成的临时客户端副本到此不再需要，避免长期占用空间。
            VersionTypePatchService.CleanupTransientCopies(_stack.Config.ConfigDirectory, version.Id, _stack.Log);

            // 读崩溃报告再拼整段日志很慢，别放 UI 线程。
            var crash = await Task.Run(() => AnalyzeCrash(exitCode, instanceDirectory, launchedAt));

            var postLaunch = _stack.Config.Settings.PostLaunchCommand;
            var commandDirectory = ResolveLaunchDirectory(version);

            // 隐藏模式下选「退出启动器」的，等结束后命令跑完再退；崩溃时留着窗口。
            var exitAfterGame = crash is null
                && _windowHiddenByLaunch
                && _stack.Config.Settings.LauncherVisibility == LauncherVisibilityMode.Hide;

            UiThread.Post(() =>
            {
                StatusText = crash is null
                    ? GameLauncher.DescribeExitCode(exitCode)
                    : $"{crash.Title}（退出码 {exitCode}）";
                AppendLaunchLine(StatusText);

                RestoreLauncherWindow(force: crash is not null);

                if (crash is not null)
                {
                    _stack.NotifyGameCrashed(new GameCrashedEventArgs
                    {
                        Report = crash,
                        InstanceId = version.Id,
                        InstanceName = version.Display,
                        InstanceDirectory = instanceDirectory,
                    });
                }
            });

            if (!string.IsNullOrWhiteSpace(postLaunch))
            {
                try
                {
                    _stack.LaunchLog.Append($"执行结束后命令：{postLaunch}");
                    var commandExit = await ShellCommand.RunAsync(postLaunch!, commandDirectory, OnCommandOutput);
                    _stack.LaunchLog.Append($"结束后命令已结束（退出码 {commandExit}）");
                }
                catch (Exception ex)
                {
                    _stack.Log.Warn($"执行结束后命令失败：{postLaunch}", ex);
                }
            }

            if (exitAfterGame)
            {
                UiThread.Post(() =>
                {
                    _stack.Log.Info("游戏已结束，按设置退出启动器");
                    Application.Current?.Shutdown();
                });
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("等待游戏进程退出时出错", ex);
        }
        finally
        {
            process.Dispose();
        }
    }

    // 别在进程刚起时就调，否则启动器会比游戏窗口先消失
    private void ApplyLauncherVisibility()
    {
        var window = Application.Current?.MainWindow;
        if (window is null || _keepVisibleForThisLaunch)
        {
            return;
        }

        switch (_stack.Config.Settings.LauncherVisibility)
        {
            case LauncherVisibilityMode.Hide:
            case LauncherVisibilityMode.HideAndReopen:
                _windowHiddenByLaunch = true;
                window.Hide();
                break;

            case LauncherVisibilityMode.Close:
                _stack.Log.Info("游戏已启动，按设置退出启动器");
                Application.Current!.Shutdown();
                break;
        }
    }

    // 启动面板上的快捷操作：立即改设置，并确保这一次启动完成后不隐藏/关闭启动器。
    private void KeepLauncherVisible()
    {
        _keepVisibleForThisLaunch = true;
        _stack.Config.Settings.LauncherVisibility = LauncherVisibilityMode.KeepVisible;
        _stack.Config.Save();
        _stack.Log.Info("已按联机提示将「游戏启动后」改为保持启动器可见");
        OnPropertyChanged(nameof(ShowLauncherVisibilityReminder));
    }

    private void DismissLauncherVisibilityReminder()
    {
        _stack.Config.Settings.HideLauncherVisibilityReminder = true;
        _stack.Config.Save();
        OnPropertyChanged(nameof(ShowLauncherVisibilityReminder));
    }

    private void RestoreLauncherWindow(bool force)
    {
        var window = Application.Current?.MainWindow;
        if (window is null || !_windowHiddenByLaunch)
        {
            return;
        }

        if (!force && _stack.Config.Settings.LauncherVisibility != LauncherVisibilityMode.HideAndReopen)
        {
            return;
        }

        _windowHiddenByLaunch = false;
        window.Show();
        window.Activate();
    }

    private CrashReport? AnalyzeCrash(int exitCode, string instanceDirectory, DateTime launchedAt)
    {
        try
        {
            return CrashAnalyzer.Analyze(new CrashAnalysisRequest
            {
                GameDirectory = instanceDirectory,
                ExitCode = exitCode,
                LaunchedAt = launchedAt,
                StandardOutput = _stack.LaunchLog.Join(),
            });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("分析游戏崩溃失败", ex);
            return null;
        }
    }

    private void OpenGameFolder()
    {
        var version = SelectedVersion;
        var folder = version is not null && _stack.IsIsolated(version.Id)
            ? _stack.GetInstanceDirectory(version.Id, isolated: true)
            : _stack.GameRoot;

        try
        {
            Directory.CreateDirectory(folder);

            // 交给外壳打开，比 explorer.exe 拼接参数稳，也能把窗口带到前台。
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });

            StatusText = $"已打开 {folder}";
            _stack.Log.Info($"已打开游戏目录：{folder}");
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开游戏目录失败：{folder}", ex);
            StatusText = "打开目录失败：" + ex.Message;
        }
    }
}

public sealed class ModUpdateItem : ViewModelBase
{
    private readonly Action _onSelectionChanged;
    private bool _isSelected = true;

    public ModUpdateItem(ResourceUpdateInfo update, Action onSelectionChanged)
    {
        Update = update;
        _onSelectionChanged = onSelectionChanged;
    }

    public ResourceUpdateInfo Update { get; }

    public string Title => Update.Resource.Title;

    public string VersionText =>
        $"{Update.CurrentVersionText ?? "未知版本"} → {Update.LatestVersionText}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged();
            }
        }
    }
}
