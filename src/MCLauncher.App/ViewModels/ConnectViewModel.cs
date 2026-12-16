using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Connect;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;

namespace MCLauncher.App.ViewModels;

public enum ConnectMethod
{
    Choose,
    Direct,
    Frp,
    Terracotta,
}

public sealed class ConnectViewModel : ViewModelBase
{
    private readonly LauncherStack _stack;
    private readonly Action<string, string, int> _launchServer;

    private readonly AsyncRelayCommand _refreshNetworkCommand;
    private readonly AsyncRelayCommand _detectPortCommand;
    private readonly AsyncRelayCommand _startDirectCommand;
    private readonly AsyncRelayCommand _stopDirectCommand;
    private readonly AsyncRelayCommand _removeFirewallCommand;
    private readonly AsyncRelayCommand _joinDirectCommand;
    private readonly AsyncRelayCommand _startFrpCommand;
    private readonly AsyncRelayCommand _stopFrpCommand;
    private readonly AsyncRelayCommand _installFrpCommand;
    private readonly AsyncRelayCommand _installTcCommand;
    private readonly AsyncRelayCommand _startTcHostCommand;
    private readonly AsyncRelayCommand _joinTcCommand;
    private readonly AsyncRelayCommand _stopTcCommand;
    private readonly AsyncRelayCommand _returnTcCommand;
    private readonly RelayCommand _joinAddressCommand;

    private ConnectMethod _method = ConnectMethod.Choose;
    private InstalledVersionInfo? _selectedInstance;
    private bool _suppressPortDetect;

    private string _lanPortText = string.Empty;
    private bool _directUseIpv6 = true;
    private bool _directModeInitialized;
    private bool _isDirectHosting;
    private bool _directLanOnly;
    private string _directInvite = string.Empty;
    private string _directAddressText = string.Empty;
    private string _directStatus = "先在游戏里选择「对局域网开放」，再开启房间。";
    private string _directConnectionsText = string.Empty;

    private string _frpAccessKey = string.Empty;
    private string _frpStatusText = "尚未启动";
    private string _frpRemoteAddress = string.Empty;
    private bool _isFrpRunning;
    private bool _isFrpInstalling;
    private bool _frpBinaryReady;

    private readonly AsyncRelayCommand _loadFrpTunnelsCommand;
    private readonly AsyncRelayCommand _openTunnelEditorCommand;
    private readonly AsyncRelayCommand _createTunnelCommand;
    private readonly AsyncRelayCommand<FrpTunnelItem> _deleteTunnelCommand;
    private readonly RelayCommand _scanLocalPortsCommand;
    private readonly RelayCommand _closeTunnelEditorCommand;
    private readonly Dictionary<int, string> _frpNodeNames = new();

    private string _frpTunnelStatus = "填写访问密钥后点「刷新隧道」。";
    private bool _isFrpBusy;
    private bool _isTunnelEditorOpen;
    private string _newTunnelName = "Minecraft";
    private string _newTunnelPort = string.Empty;
    private string _newTunnelRemote = string.Empty;
    private string _newTunnelNote = string.Empty;
    private string _createTunnelStatus = string.Empty;
    private FrpNodeOption? _selectedTunnelNode;
    private TunnelTypeOption? _selectedTunnelType;
    private LocalPortOption? _selectedLocalPort;
    private FrpTunnelItem? _selectedTunnel;

    private string _tcStatusText = "尚未检测陶瓦联机工具。";
    private string _tcRoom = string.Empty;
    private string _tcUrl = string.Empty;
    private string _tcJoinCode = string.Empty;
    private string _tcDifficulty = string.Empty;
    private bool _tcBinaryReady;
    private bool _isTcInstalling;
    private bool _isTcRunning;
    private bool _isTcBusy;
    private bool _tcShowGuestInput;
    private double _tcInstallProgress;
    private string _tcSpeedText = string.Empty;
    private TerracottaPhase _tcPhase = TerracottaPhase.Idle;

    private string _joinInviteText = string.Empty;
    private string _joinAddressText = string.Empty;
    private string _joinStatusText = string.Empty;

    private string _networkStatus = "尚未扫描网络。";
    private int _networkRefreshVersion;

    public ConnectViewModel(LauncherStack stack, Action<string, string, int> launchServer)
    {
        _stack = stack;
        _launchServer = launchServer;

        _frpAccessKey = stack.Config.Settings.FrpAccessKey ?? string.Empty;
        _frpBinaryReady = stack.Frp.IsBinaryReady();

        _refreshNetworkCommand = new AsyncRelayCommand(
            () => RefreshNetworkAsync(force: true),
            () => true,
            ex => NetworkStatus = "扫描网络失败：" + ex.Message);
        _detectPortCommand = new AsyncRelayCommand(
            () => DetectPortAsync(silent: false),
            () => SelectedInstance is not null,
            ex => DirectStatus = "检测端口失败：" + ex.Message);
        _startDirectCommand = new AsyncRelayCommand(
            StartDirectAsync,
            () => !IsDirectHosting && SelectedInstance is not null,
            ex => DirectStatus = ex.Message);
        _stopDirectCommand = new AsyncRelayCommand(
            StopDirectAsync,
            () => IsDirectHosting,
            ex => DirectStatus = ex.Message);
        _removeFirewallCommand = new AsyncRelayCommand(
            RemoveFirewallRuleAsync,
            () => !IsDirectHosting,
            ex => DirectStatus = "移除防火墙策略失败：" + ex.Message);
        _joinDirectCommand = new AsyncRelayCommand(
            JoinDirectAsync,
            () => !string.IsNullOrWhiteSpace(JoinInviteText),
            ex => JoinStatusText = ex.Message);

        _startFrpCommand = new AsyncRelayCommand(
            StartFrpAsync,
            () => !IsFrpRunning
                  && !IsFrpInstalling
                  && !string.IsNullOrWhiteSpace(FrpAccessKey)
                  && FrpTunnels.Any(t => t.IsSelected),
            ex => FrpStatusText = ex.Message);
        _stopFrpCommand = new AsyncRelayCommand(
            StopFrpAsync,
            () => IsFrpRunning,
            ex => FrpStatusText = ex.Message);
        _installFrpCommand = new AsyncRelayCommand(
            InstallFrpAsync,
            () => !IsFrpRunning && !IsFrpInstalling,
            ex => FrpStatusText = ex.Message);
        _loadFrpTunnelsCommand = new AsyncRelayCommand(
            LoadFrpTunnelsAsync,
            () => !IsFrpBusy && !string.IsNullOrWhiteSpace(FrpAccessKey),
            ex => FrpTunnelStatus = ex.Message);
        _openTunnelEditorCommand = new AsyncRelayCommand(
            OpenTunnelEditorAsync,
            () => !IsFrpBusy && !string.IsNullOrWhiteSpace(FrpAccessKey),
            ex => FrpTunnelStatus = ex.Message);
        _createTunnelCommand = new AsyncRelayCommand(
            CreateTunnelAsync,
            () => !IsFrpBusy
                  && IsTunnelEditorOpen
                  && !string.IsNullOrWhiteSpace(NewTunnelName)
                  && SelectedTunnelNode is not null
                  && SelectedTunnelType is not null
                  && (!SelectedTunnelType.NeedsPort || !string.IsNullOrWhiteSpace(NewTunnelPort)),
            ex => CreateTunnelStatus = ex.Message);
        _deleteTunnelCommand = new AsyncRelayCommand<FrpTunnelItem>(
            DeleteTunnelAsync,
            _ => !IsFrpBusy);
        _scanLocalPortsCommand = new RelayCommand(ScanLocalPorts);
        _closeTunnelEditorCommand = new RelayCommand(() => IsTunnelEditorOpen = false);

        _installTcCommand = new AsyncRelayCommand(
            InstallTerracottaAsync,
            () => !IsTcInstalling && !IsTcRunning,
            ex => TcStatusText = ex.Message);
        _startTcHostCommand = new AsyncRelayCommand(
            StartTerracottaHostAsync,
            () => TcBinaryReady && TcShowModes && !IsTcBusy,
            ex => TcStatusText = ex.Message);
        _joinTcCommand = new AsyncRelayCommand(
            JoinTerracottaAsync,
            () => TcBinaryReady && TcShowModes && !IsTcBusy && !string.IsNullOrWhiteSpace(TcJoinCode),
            ex => TcStatusText = ex.Message);
        _stopTcCommand = new AsyncRelayCommand(
            StopTerracottaAsync,
            () => IsTcRunning || IsTcBusy,
            ex => TcStatusText = ex.Message);
        _returnTcCommand = new AsyncRelayCommand(
            ReturnTerracottaAsync,
            () => TcShowProgress || TcShowHostReady || TcShowGuestReady,
            ex => TcStatusText = ex.Message);
        _joinAddressCommand = new RelayCommand(
            JoinByAddress,
            () => SelectedInstance is not null && !string.IsNullOrWhiteSpace(JoinAddressText));

        ShowTcGuestInputCommand = new RelayCommand(() =>
        {
            _tcShowGuestInput = true;
            OnPropertyChanged(nameof(TcShowGuestInput));
        });
        HideTcGuestInputCommand = new RelayCommand(() =>
        {
            _tcShowGuestInput = false;
            OnPropertyChanged(nameof(TcShowGuestInput));
        });

        ShowDirectCommand = new RelayCommand(() => SwitchMethod(ConnectMethod.Direct));
        ShowFrpCommand = new RelayCommand(() => SwitchMethod(ConnectMethod.Frp));
        ShowTerracottaCommand = new RelayCommand(() => SwitchMethod(ConnectMethod.Terracotta));
        BackCommand = new RelayCommand(() => SwitchMethod(ConnectMethod.Choose));
        CopyDirectInviteCommand = new RelayCommand(() => Copy(DirectInvite));
        CopyDirectAddressCommand = new RelayCommand(() => Copy(DirectAddressText));
        CopyFrpAddressCommand = new RelayCommand(() => Copy(FrpRemoteAddress));
        CopyTcRoomCommand = new RelayCommand(() => Copy(TcRoom));
        CopyTcUrlCommand = new RelayCommand(() => Copy(TcUrl));

        _stack.DirectConnect.StateChanged += (_, state) => UiThread.Post(() => ApplyDirectState(state));
        _stack.Frp.StateChanged += (_, state) => UiThread.Post(() => ApplyFrpState(state));
        _stack.Frp.LogReceived += (_, line) => UiThread.Post(() => AppendFrpLog(line));
        _stack.Terracotta.StateChanged += (_, state) => UiThread.Post(() => ApplyTerracottaState(state));
        _stack.Changed += (_, _) => UiThread.Post(RefreshInstances);

        RefreshInstances();
        ApplyDirectState(_stack.DirectConnect.State);
        ApplyFrpState(_stack.Frp.State);
    }

    public bool IsChoosePage => _method == ConnectMethod.Choose;

    public bool IsDirectPage => _method == ConnectMethod.Direct;

    // 联机期间启动器必须保持运行：游戏启动后「退出启动器 / 隐藏启动器」都会影响联机。
    public bool ShowLauncherVisibilityReminder =>
        !_stack.Config.Settings.HideLauncherVisibilityReminder
        && _stack.Config.Settings.LauncherVisibility != LauncherVisibilityMode.KeepVisible;

    public string LauncherVisibilityReminderText =>
        _stack.Config.Settings.LauncherVisibility switch
        {
            LauncherVisibilityMode.Close =>
                "当前「游戏启动后」设置为「退出启动器」：游戏启动后启动器会退出，联机连接将中断。请到 设置 → 游戏启动后 改为「保持启动器可见」。",
            LauncherVisibilityMode.Hide =>
                "当前「游戏启动后」设置为「隐藏启动器」：联机期间启动器会隐藏。请到 设置 → 游戏启动后 改为「保持启动器可见」，方便查看房间状态和关闭联机。",
            LauncherVisibilityMode.HideAndReopen =>
                "当前「游戏启动后」设置为「隐藏，游戏结束后重新打开」：联机期间启动器会隐藏。请到 设置 → 游戏启动后 改为「保持启动器可见」，方便查看房间状态。",
            _ => string.Empty,
        };

    public void RefreshLauncherVisibilityReminder()
    {
        OnPropertyChanged(nameof(ShowLauncherVisibilityReminder));
        OnPropertyChanged(nameof(LauncherVisibilityReminderText));
    }

    public bool IsFrpPage => _method == ConnectMethod.Frp;

    public bool IsTerracottaPage => _method == ConnectMethod.Terracotta;

    public bool IsMethodPage => _method != ConnectMethod.Choose;

    public string HeaderTitle => _method switch
    {
        ConnectMethod.Direct => "好友直连",
        ConnectMethod.Frp => "樱花穿透",
        ConnectMethod.Terracotta => "陶瓦联机",
        _ => "联机",
    };

    public string HeaderSubtitle => _method switch
    {
        ConnectMethod.Direct => "公网 IPv6 / 路由器 UPnP / 同一局域网，不需要第三方账号。",
        ConnectMethod.Frp => "用樱花穿透官方 frpc 把本地世界映射到公网，需要自备访问密钥。",
        ConnectMethod.Terracotta => "独立开源联机工具（AGPL-3.0），用房间码和好友互联。",
        _ => "选择一种联机方式，按指引与好友一起游玩。",
    };

    public ICommand ShowDirectCommand { get; }

    public ICommand ShowFrpCommand { get; }

    public ICommand ShowTerracottaCommand { get; }

    public ICommand BackCommand { get; }

    public ObservableCollection<InstalledVersionInfo> Instances { get; } = new();

    public InstalledVersionInfo? SelectedInstance
    {
        get => _selectedInstance;
        set
        {
            if (!SetProperty(ref _selectedInstance, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedInstanceSummary));
            OnPropertyChanged(nameof(FrpLocalPortHint));
            RaiseCommandStates();

            // 列表刷新会重建实例对象；Id 没变时不要重新探测端口，否则会覆盖用户手填的端口。
            if (!_suppressPortDetect)
            {
                _ = DetectPortAsync(silent: true);
            }
        }
    }

    public string SelectedInstanceSummary => SelectedInstance is null
        ? "还没有选择实例。"
        : SelectedInstance.Subtitle;

    public string LanPortText
    {
        get => _lanPortText;
        set
        {
            if (SetProperty(ref _lanPortText, value))
            {
                OnPropertyChanged(nameof(FrpLocalPortHint));
            }
        }
    }

    // 好友直连的两个模式：公网 IPv6，或路由器 UPnP 映射出公网 IPv4。
    public bool IsDirectIpv6Mode
    {
        get => _directUseIpv6;
        set
        {
            if (SetProperty(ref _directUseIpv6, value))
            {
                OnPropertyChanged(nameof(IsDirectUpnpMode));
                OnPropertyChanged(nameof(DirectModeHint));
            }
        }
    }

    public bool IsDirectUpnpMode
    {
        get => !_directUseIpv6;
        set
        {
            if (value)
            {
                IsDirectIpv6Mode = false;
            }
        }
    }

    public string DirectModeHint => _directUseIpv6
        ? "IPv6 直连：邀请只包含本机公网 IPv6，好友网络也需要支持 IPv6。"
        : "UPnP 映射：自动在路由器上映射公网 IPv4；映射失败时请改用 IPv6 或樱花穿透 / 陶瓦联机。";

    public bool IsDirectHosting
    {
        get => _isDirectHosting;
        private set
        {
            if (SetProperty(ref _isDirectHosting, value))
            {
                OnPropertyChanged(nameof(DirectShowInvite));
                RaiseCommandStates();
            }
        }
    }

    // 没有拿到任何公网地址（IPv6 / UPnP 映射都不可用）时，房间只能同一局域网联机。
    public bool DirectLanOnly
    {
        get => _directLanOnly;
        private set
        {
            if (SetProperty(ref _directLanOnly, value))
            {
                OnPropertyChanged(nameof(DirectShowInvite));
            }
        }
    }

    public bool DirectShowInvite => IsDirectHosting && !DirectLanOnly;

    public string DirectInvite
    {
        get => _directInvite;
        private set => SetProperty(ref _directInvite, value);
    }

    public string DirectAddressText
    {
        get => _directAddressText;
        private set => SetProperty(ref _directAddressText, value);
    }

    public string DirectStatus
    {
        get => _directStatus;
        private set => SetProperty(ref _directStatus, value);
    }

    public string DirectConnectionsText
    {
        get => _directConnectionsText;
        private set => SetProperty(ref _directConnectionsText, value);
    }

    public ObservableCollection<string> DirectMessages { get; } = new();

    public ICommand RefreshNetworkCommand => _refreshNetworkCommand;

    public ICommand DetectPortCommand => _detectPortCommand;

    public ICommand StartDirectCommand => _startDirectCommand;

    public ICommand StopDirectCommand => _stopDirectCommand;

    public ICommand RemoveFirewallCommand => _removeFirewallCommand;

    public ICommand CopyDirectInviteCommand { get; }

    public ICommand CopyDirectAddressCommand { get; }

    public string NetworkStatus
    {
        get => _networkStatus;
        private set => SetProperty(ref _networkStatus, value);
    }

    public ObservableCollection<string> NetworkLines { get; } = new();

    public string FrpAccessKey
    {
        get => _frpAccessKey;
        set
        {
            if (SetProperty(ref _frpAccessKey, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string FrpStatusText
    {
        get => _frpStatusText;
        private set => SetProperty(ref _frpStatusText, value);
    }

    public string FrpRemoteAddress
    {
        get => _frpRemoteAddress;
        private set => SetProperty(ref _frpRemoteAddress, value);
    }

    public bool IsFrpRunning
    {
        get => _isFrpRunning;
        private set
        {
            if (SetProperty(ref _isFrpRunning, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool FrpBinaryReady
    {
        get => _frpBinaryReady;
        private set
        {
            if (SetProperty(ref _frpBinaryReady, value))
            {
                OnPropertyChanged(nameof(FrpPreparationHint));
            }
        }
    }

    public bool IsFrpInstalling
    {
        get => _isFrpInstalling;
        private set
        {
            if (SetProperty(ref _isFrpInstalling, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string FrpPreparationHint => FrpBinaryReady
        ? "frpc 已就绪，可以直接启动穿透。"
        : "frpc 尚未下载：启动穿透时会自动下载，也可以先点「下载 / 校验 frpc」准备好。";

    public string FrpLocalPortHint => string.IsNullOrWhiteSpace(LanPortText)
        ? "选择账号里的隧道后会直接启动；隧道本地端口要设成游戏里「对局域网开放」显示的端口。"
        : $"已检测到局域网端口 {LanPortText}：隧道本地端口应设为它。";

    public ObservableCollection<string> FrpLogs { get; } = new();

    public ICommand StartFrpCommand => _startFrpCommand;

    public ICommand StopFrpCommand => _stopFrpCommand;

    public ICommand InstallFrpCommand => _installFrpCommand;

    public ICommand CopyFrpAddressCommand { get; }

    public ObservableCollection<FrpTunnelItem> FrpTunnels { get; } = new();

    public ObservableCollection<FrpNodeOption> FrpNodes { get; } = new();

    public ObservableCollection<TunnelTypeOption> AvailableTunnelTypes { get; } = new();

    public ObservableCollection<LocalPortOption> FrpLocalPorts { get; } = new();

    public string FrpTunnelStatus
    {
        get => _frpTunnelStatus;
        private set => SetProperty(ref _frpTunnelStatus, value);
    }

    public bool IsFrpBusy
    {
        get => _isFrpBusy;
        private set
        {
            if (SetProperty(ref _isFrpBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool IsTunnelEditorOpen
    {
        get => _isTunnelEditorOpen;
        private set
        {
            if (SetProperty(ref _isTunnelEditorOpen, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string NewTunnelName
    {
        get => _newTunnelName;
        set
        {
            if (SetProperty(ref _newTunnelName, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string NewTunnelPort
    {
        get => _newTunnelPort;
        set
        {
            if (SetProperty(ref _newTunnelPort, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string NewTunnelNote
    {
        get => _newTunnelNote;
        set => SetProperty(ref _newTunnelNote, value);
    }

    public string NewTunnelRemote
    {
        get => _newTunnelRemote;
        set => SetProperty(ref _newTunnelRemote, value);
    }

    public TunnelTypeOption? SelectedTunnelType
    {
        get => _selectedTunnelType;
        set
        {
            if (!SetProperty(ref _selectedTunnelType, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsTunnelPortVisible));
            OnPropertyChanged(nameof(IsTunnelDomainVisible));
            RaiseCommandStates();
        }
    }

    public bool IsTunnelPortVisible => SelectedTunnelType?.NeedsPort ?? true;

    public bool IsTunnelDomainVisible => SelectedTunnelType?.NeedsDomain ?? false;

    public string TunnelNodeCapabilityHint
    {
        get
        {
            var node = SelectedTunnelNode;
            if (node is null)
            {
                return string.Empty;
            }

            var hints = new List<string>();
            if (!node.SupportsUdp)
            {
                hints.Add("该节点禁 UDP，无法创建 UDP / WOL 隧道");
            }

            if (!node.WebsiteAllowed)
            {
                hints.Add("该节点不支持建站，无法创建 HTTP / HTTPS 隧道");
            }

            return hints.Count == 0 ? string.Empty : string.Join("；", hints) + "。";
        }
    }

    public string CreateTunnelStatus
    {
        get => _createTunnelStatus;
        private set => SetProperty(ref _createTunnelStatus, value);
    }

    public FrpNodeOption? SelectedTunnelNode
    {
        get => _selectedTunnelNode;
        set
        {
            if (!SetProperty(ref _selectedTunnelNode, value))
            {
                return;
            }

            OnPropertyChanged(nameof(TunnelNodeCapabilityHint));
            SyncTunnelTypes();
            RaiseCommandStates();
        }
    }

    public ICommand LoadFrpTunnelsCommand => _loadFrpTunnelsCommand;

    public ICommand OpenTunnelEditorCommand => _openTunnelEditorCommand;

    public ICommand CreateTunnelCommand => _createTunnelCommand;

    public ICommand DeleteTunnelCommand => _deleteTunnelCommand;

    public LocalPortOption? SelectedLocalPort
    {
        get => _selectedLocalPort;
        set
        {
            if (SetProperty(ref _selectedLocalPort, value) && value is not null)
            {
                NewTunnelPort = value.Port.ToString();
            }
        }
    }

    public ICommand ScanLocalPortsCommand => _scanLocalPortsCommand;

    public ICommand CloseTunnelEditorCommand => _closeTunnelEditorCommand;

    // 这个只是 ListBox 高亮；真正要穿透哪几条看每条的 IsSelected。
    public FrpTunnelItem? SelectedTunnel
    {
        get => _selectedTunnel;
        set
        {
            if (SetProperty(ref _selectedTunnel, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string TcStatusText
    {
        get => _tcStatusText;
        private set => SetProperty(ref _tcStatusText, value);
    }

    public string TcRoom
    {
        get => _tcRoom;
        private set => SetProperty(ref _tcRoom, value);
    }

    public string TcUrl
    {
        get => _tcUrl;
        private set => SetProperty(ref _tcUrl, value);
    }

    public string TcJoinCode
    {
        get => _tcJoinCode;
        set
        {
            if (SetProperty(ref _tcJoinCode, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool TcBinaryReady
    {
        get => _tcBinaryReady;
        private set
        {
            if (SetProperty(ref _tcBinaryReady, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool IsTcInstalling
    {
        get => _isTcInstalling;
        private set
        {
            if (SetProperty(ref _isTcInstalling, value))
            {
                OnPropertyChanged(nameof(IsTcSpeedVisible));
                RaiseCommandStates();
            }
        }
    }

    public bool IsTcRunning
    {
        get => _isTcRunning;
        private set
        {
            if (SetProperty(ref _isTcRunning, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool IsTcBusy
    {
        get => _isTcBusy;
        private set
        {
            if (SetProperty(ref _isTcBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public double TcInstallProgress
    {
        get => _tcInstallProgress;
        private set => SetProperty(ref _tcInstallProgress, value);
    }

    public string TcSpeedText
    {
        get => _tcSpeedText;
        private set
        {
            if (SetProperty(ref _tcSpeedText, value))
            {
                OnPropertyChanged(nameof(IsTcSpeedVisible));
            }
        }
    }

    public bool IsTcSpeedVisible => IsTcInstalling && !string.IsNullOrWhiteSpace(TcSpeedText);

    public bool TcShowModes => _tcPhase is TerracottaPhase.Idle or TerracottaPhase.Waiting;

    public bool TcShowModePicker => TcBinaryReady && TcShowModes;

    // 进入陶瓦后先只看两个入口；点「加入房间」才展开房客输入框。
    public bool TcShowGuestInput => _tcShowGuestInput;

    public ObservableCollection<string> TcProfiles { get; } = new();

    public bool TcHasProfiles => TcProfiles.Count > 0;

    public bool TcShowProgress => _tcPhase is TerracottaPhase.Starting
        or TerracottaPhase.HostScanning or TerracottaPhase.HostStarting
        or TerracottaPhase.GuestConnecting or TerracottaPhase.GuestStarting;

    public bool TcShowHostReady => _tcPhase == TerracottaPhase.HostReady;

    public bool TcShowGuestReady => _tcPhase == TerracottaPhase.GuestReady;

    public bool TcShowError => _tcPhase == TerracottaPhase.Exception;

    // 陶瓦在 guest-starting 阶段会返回 UNKNOWN，此时没有对应文案，
    // 只按原始值判断会留下一个空白提示框。
    public bool TcShowDifficulty => !string.IsNullOrWhiteSpace(TcDifficultyText);

    public bool TcDifficultyWarning => _tcDifficulty is "MEDIUM" or "TOUGH";

    public string TcDifficultyText => _tcDifficulty switch
    {
        "EASIEST" => "当前网络状态极佳，连接成功率很高。",
        "SIMPLE" => "当前网络状态良好，连接成功率较高。",
        "MEDIUM" => "当前网络状态中等：已启用抗干扰备用线路，连接可能失败。",
        "TOUGH" => "当前网络状态极差：已启用抗干扰备用线路，连接可能失败。",
        _ => string.Empty,
    };

    public ICommand ReturnTcCommand => _returnTcCommand;

    public ICommand ShowTcGuestInputCommand { get; }

    public ICommand HideTcGuestInputCommand { get; }

    public ICommand InstallTcCommand => _installTcCommand;

    public ICommand StartTcHostCommand => _startTcHostCommand;

    public ICommand JoinTcCommand => _joinTcCommand;

    public ICommand StopTcCommand => _stopTcCommand;

    public ICommand CopyTcRoomCommand { get; }

    public ICommand CopyTcUrlCommand { get; }

    public string JoinInviteText
    {
        get => _joinInviteText;
        set
        {
            if (SetProperty(ref _joinInviteText, value))
            {
                _joinDirectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string JoinAddressText
    {
        get => _joinAddressText;
        set
        {
            if (SetProperty(ref _joinAddressText, value))
            {
                _joinAddressCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string JoinStatusText
    {
        get => _joinStatusText;
        private set => SetProperty(ref _joinStatusText, value);
    }

    public ICommand JoinDirectCommand => _joinDirectCommand;

    public ICommand JoinAddressCommand => _joinAddressCommand;

    private void SwitchMethod(ConnectMethod method)
    {
        if (_method == method)
        {
            return;
        }

        _method = method;
        OnPropertyChanged(nameof(IsChoosePage));
        OnPropertyChanged(nameof(IsDirectPage));
        OnPropertyChanged(nameof(IsFrpPage));
        OnPropertyChanged(nameof(IsTerracottaPage));
        OnPropertyChanged(nameof(IsMethodPage));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));

        if (method != ConnectMethod.Frp)
        {
            IsTunnelEditorOpen = false;
        }

        if (method == ConnectMethod.Direct)
        {
            _ = RefreshNetworkAsync(force: false);
            _ = DetectPortAsync(silent: true);
        }
        else if (method == ConnectMethod.Frp)
        {
            _ = DetectPortAsync(silent: true);

            if (FrpTunnels.Count == 0
                && !IsFrpBusy
                && !string.IsNullOrWhiteSpace(FrpAccessKey))
            {
                _ = LoadFrpTunnelsAsync();
            }
        }
        else if (method == ConnectMethod.Terracotta)
        {
            _ = CheckTerracottaBinaryAsync();
        }
    }

    private void RefreshInstances()
    {
        var previousId = SelectedInstance?.Id ?? _stack.Config.Settings.SelectedInstanceId;
        var all = _stack.GetInstalledVersions();

        _suppressPortDetect = true;
        try
        {
            Instances.Clear();
            foreach (var info in all)
            {
                Instances.Add(info);
            }

            SelectedInstance = Instances.Count == 0
                ? null
                : Instances.FirstOrDefault(item =>
                      string.Equals(item.Id, previousId, StringComparison.OrdinalIgnoreCase))
                  ?? Instances.FirstOrDefault(item =>
                      string.Equals(item.Id, _stack.Config.Settings.SelectedInstanceId, StringComparison.OrdinalIgnoreCase))
                  ?? Instances[0];
        }
        finally
        {
            _suppressPortDetect = false;
        }

        // 只有真正切换了实例才重新探测端口
        if (!string.Equals(previousId, SelectedInstance?.Id, StringComparison.OrdinalIgnoreCase))
        {
            _ = DetectPortAsync(silent: true);
        }
    }

    private async Task RefreshNetworkAsync(bool force)
    {
        // 扫描可能等待数秒，期间再次进入直连页或点刷新时用代次丢弃旧结果，避免列表重复叠加。
        var version = ++_networkRefreshVersion;
        NetworkStatus = "正在扫描本机地址与 UPnP 网关…";
        NetworkLines.Clear();

        try
        {
            var network = await _stack.DirectConnect.InspectNetworkAsync(force).ConfigureAwait(true);
            if (version != _networkRefreshVersion)
            {
                return;
            }

            // 第一次进直连页时按本机网络选默认模式；之后尊重用户的手动选择。
            if (!_directModeInitialized)
            {
                _directModeInitialized = true;
                _directUseIpv6 = network.Addresses.Any(address => address.Kind == DirectEndpointKind.Ipv6);
                OnPropertyChanged(nameof(IsDirectIpv6Mode));
                OnPropertyChanged(nameof(IsDirectUpnpMode));
                OnPropertyChanged(nameof(DirectModeHint));
            }

            foreach (var address in network.Addresses)
            {
                NetworkLines.Add(address.Text);
            }

            foreach (var gateway in network.Gateways)
            {
                var external = string.IsNullOrWhiteSpace(gateway.ExternalAddress) ? "未知" : gateway.ExternalAddress;
                NetworkLines.Add($"UPnP 网关 {gateway.ControlHost}：WAN {external}");
            }

            foreach (var message in network.Messages)
            {
                NetworkLines.Add(message);
            }

            NetworkStatus = network.Addresses.Count == 0
                ? "没有发现可用的本机地址。"
                : $"已发现 {network.Addresses.Count} 个本机地址、{network.Gateways.Count} 个 UPnP 网关。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (version == _networkRefreshVersion)
            {
                NetworkStatus = "扫描网络失败：" + ex.Message;
            }
        }
    }

    private async Task DetectPortAsync(bool silent)
    {
        var instance = SelectedInstance;
        if (instance is null)
        {
            LanPortText = string.Empty;
            return;
        }

        try
        {
            var directory = _stack.GetInstanceDirectory(instance.Id, _stack.IsIsolated(instance.Id));
            var port = await _stack.DirectConnect.DetectLanPortAsync(directory).ConfigureAwait(true);

            // 探测期间可能已经切到别的实例，旧实例的端口不能写进新实例的输入框。
            if (SelectedInstance?.Id != instance.Id)
            {
                return;
            }

            if (port is { } value)
            {
                LanPortText = value.ToString();
                if (!silent)
                {
                    DirectStatus = $"已从游戏日志里检测到局域网端口 {value}。";
                }
            }
            else
            {
                if (!silent)
                {
                    DirectStatus = "日志里没有找到局域网端口。请先在游戏里「对局域网开放」，再刷新或手动填写。";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!silent)
            {
                DirectStatus = "读取游戏日志失败：" + ex.Message;
            }
        }
    }

    private async Task StartDirectAsync()
    {
        var instance = SelectedInstance;
        if (instance is null)
        {
            DirectStatus = "请先选择要联机的实例。";
            return;
        }

        int? port = null;
        if (!string.IsNullOrWhiteSpace(LanPortText))
        {
            if (!int.TryParse(LanPortText.Trim(), out var parsed) || !DirectProtocol.IsValidPort(parsed))
            {
                DirectStatus = "端口必须是 1–65535 的整数。";
                return;
            }

            port = parsed;
        }

        var directory = _stack.GetInstanceDirectory(instance.Id, _stack.IsIsolated(instance.Id));
        DirectStatus = "正在开启房间…";

        var state = await _stack.DirectConnect.StartHostAsync(new DirectHostRequest
        {
            InstanceId = instance.Id,
            InstanceName = instance.Display,
            InstanceDirectory = directory,
            MinecraftVersion = instance.VersionText,
            Loader = instance.LoaderName,
            LoaderVersion = instance.LoaderVersion,
            Port = port,
            Mode = _directUseIpv6 ? DirectHostMode.Ipv6 : DirectHostMode.Upnp,
        }).ConfigureAwait(true);

        ApplyDirectState(state);
    }

    private async Task StopDirectAsync()
    {
        DirectStatus = "正在关闭房间…";
        var state = await _stack.DirectConnect.StopHostAsync().ConfigureAwait(true);
        ApplyDirectState(state);
    }

    private async Task RemoveFirewallRuleAsync()
    {
        if (MessageBox.Show(
                "移除本启动器添加的 Windows 防火墙入站规则？移除后外网好友可能无法连接。",
                "移除防火墙策略",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        DirectStatus = "正在移除防火墙策略…";
        var result = await _stack.DirectConnect.RemoveFirewallRuleAsync().ConfigureAwait(true);
        DirectStatus = result.Message;
    }

    private void ApplyDirectState(DirectHostState state)
    {
        IsDirectHosting = state.Active;
        DirectLanOnly = state.Active && state.Endpoints.Count == 0;
        DirectInvite = state.Invite ?? string.Empty;
        DirectAddressText = state.Active
            ? string.Join(Environment.NewLine, state.Endpoints
                .Concat(state.LanEndpoints)
                .Select(endpoint => endpoint.Address)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            : string.Empty;
        DirectConnectionsText = state.Active ? $"已连接 {state.Connections} 个" : string.Empty;

        DirectMessages.Clear();
        foreach (var message in state.Messages)
        {
            DirectMessages.Add(message);
        }

        if (state.Active)
        {
            if (state.Endpoints.Count == 0)
            {
                DirectStatus = $"房间已开启，但未获取到公网地址：只有同一局域网内能加入（游戏端口 {state.LocalPort}）。";
            }
            else
            {
                var kinds = string.Join(" + ", state.Endpoints
                    .Select(endpoint => endpoint.KindText)
                    .Distinct(StringComparer.Ordinal));
                DirectStatus = $"房间已开启（{kinds}）：游戏端口 {state.LocalPort}，对外端口 {state.ExposedPort}。";
            }
        }
        else if (state.Messages.Count > 0)
        {
            DirectStatus = state.Messages[0];
        }
    }

    private async Task JoinDirectAsync()
    {
        JoinStatusText = "正在解析邀请并探测地址…";

        DirectJoinResult result;
        try
        {
            result = await _stack.DirectConnect.ResolveInvitationAsync(JoinInviteText).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            JoinStatusText = "邀请无效：" + ex.Message;
            return;
        }

        if (result.Endpoint is null)
        {
            JoinStatusText = "没有可达的好友地址。请确认房主已开启房间，并检查双方网络。"
                             + (result.Failures.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, result.Failures) : string.Empty);
            return;
        }

        var instance = FindMatchingInstance(result.Invitation);
        if (instance is null)
        {
            JoinStatusText = $"没有找到与房主匹配的实例（Minecraft {result.Invitation.MinecraftVersion}，"
                             + $"{result.Invitation.LoaderText}）。请先安装同版本实例。";
            return;
        }

        var endpoint = result.Endpoint;
        LaunchJoin(instance, endpoint.Host, endpoint.Port, $"联机 · {result.Invitation.Name}");
        JoinStatusText = $"正在启动 {instance.Display} 并加入 {endpoint.Address}…";
    }

    private InstalledVersionInfo? FindMatchingInstance(DirectInvitation invitation)
    {
        IEnumerable<InstalledVersionInfo> candidates = Instances.Where(item =>
            string.Equals(item.VersionText, invitation.MinecraftVersion, StringComparison.OrdinalIgnoreCase)
            && LoaderMatches(item, invitation));

        var preferred = SelectedInstance;
        if (preferred is not null && candidates.Contains(preferred))
        {
            return preferred;
        }

        return candidates.FirstOrDefault();
    }

    private static bool LoaderMatches(InstalledVersionInfo instance, DirectInvitation invitation)
    {
        var loader = instance.LoaderName.Equals("原版", StringComparison.OrdinalIgnoreCase)
            ? null
            : instance.LoaderName.ToLowerInvariant();

        return string.Equals(loader, invitation.Loader, StringComparison.OrdinalIgnoreCase);
    }

    private async Task StartFrpAsync()
    {
        var selected = FrpTunnels.Where(t => t.IsSelected && t.Status != 2).ToList();
        if (selected.Count == 0)
        {
            FrpStatusText = "请先勾选至少一条正常状态的隧道。";
            return;
        }

        _stack.Config.Settings.FrpAccessKey = FrpAccessKey.Trim();
        _stack.Config.Save();

        FrpLogs.Clear();
        FrpStatusText = "正在准备 frpc…";

        var ids = selected.Select(t => t.Id.ToString()).ToList();
        await _stack.Frp.StartAsync(FrpAccessKey, ids).ConfigureAwait(true);
        ApplyFrpState(_stack.Frp.State);
    }

    private async Task StopFrpAsync()
    {
        FrpStatusText = "正在停止 frpc…";
        var state = await _stack.Frp.StopAsync().ConfigureAwait(true);
        ApplyFrpState(state);
    }

    private void ApplyFrpState(FrpState state)
    {
        IsFrpInstalling = state.Status == FrpStatusKind.Downloading;
        IsFrpRunning = state.Status is FrpStatusKind.Starting or FrpStatusKind.Running;
        FrpBinaryReady = _stack.Frp.IsBinaryReady();
        FrpRemoteAddress = state.RemoteAddress ?? string.Empty;
        FrpStatusText = state.Message;
    }

    private async Task InstallFrpAsync()
    {
        FrpLogs.Clear();
        FrpStatusText = "正在下载 / 校验 frpc…";
        IsFrpInstalling = true;

        try
        {
            await _stack.Frp
                .EnsureBinaryAsync(line => UiThread.Post(() => AppendFrpLog(line)))
                .ConfigureAwait(true);

            FrpBinaryReady = _stack.Frp.IsBinaryReady();
            FrpStatusText = FrpBinaryReady ? "frpc 已就绪" : "frpc 校验失败，请重试";
        }
        finally
        {
            IsFrpInstalling = false;
        }
    }

    private async Task LoadFrpTunnelsAsync()
    {
        var token = FrpAccessKey.Trim();
        if (token.Length == 0)
        {
            FrpTunnelStatus = "请先填写访问密钥。";
            return;
        }

        IsFrpBusy = true;
        FrpTunnelStatus = "正在读取隧道列表…";

        try
        {
            var nodes = await _stack.SakuraFrp.GetNodesAsync(token).ConfigureAwait(true);
            if (!IsFrpTokenCurrent(token))
            {
                FrpTunnelStatus = "访问密钥已变更，请重新刷新隧道列表。";
                return;
            }

            ApplyNodes(nodes);

            var tunnels = await _stack.SakuraFrp.GetTunnelsAsync(token).ConfigureAwait(true);
            if (!IsFrpTokenCurrent(token))
            {
                FrpTunnelStatus = "访问密钥已变更，请重新刷新隧道列表。";
                return;
            }

            ApplyTunnels(tunnels);

            // 密钥能通才落盘；上面已确认输入框仍是这次的 token。
            _stack.Config.Settings.FrpAccessKey = token;
            _stack.Config.Save();

            FrpTunnelStatus = tunnels.Count == 0
                ? "已连接，账号下还没有隧道。点「新建隧道」创建一条。"
                : $"已连接，共 {tunnels.Count} 条隧道。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FrpTunnelStatus = ex.Message;
        }
        finally
        {
            IsFrpBusy = false;
        }
    }

    // 两次网络请求期间用户可能改了访问密钥，只有输入框仍是本次 token 时才应用结果。
    private bool IsFrpTokenCurrent(string token) =>
        string.Equals(FrpAccessKey.Trim(), token, StringComparison.Ordinal);

    private void ApplyNodes(IReadOnlyList<SakuraFrpNode> nodes)
    {
        var selectedId = SelectedTunnelNode?.Id;

        _frpNodeNames.Clear();
        FrpNodes.Clear();

        foreach (var node in nodes.Where(n => n.CanCreate).OrderBy(n => n.Name, StringComparer.Ordinal))
        {
            _frpNodeNames[node.Id] = node.Name;
            FrpNodes.Add(new FrpNodeOption(node));
        }

        SelectedTunnelNode = FrpNodes.FirstOrDefault(n => n.Id == selectedId)
                             ?? FrpNodes.FirstOrDefault(n => n.PublicGameAllowed)
                             ?? FrpNodes.FirstOrDefault();
    }

    private void SyncTunnelTypes()
    {
        var node = SelectedTunnelNode;
        var previous = SelectedTunnelType?.Type;

        AvailableTunnelTypes.Clear();
        if (node is null)
        {
            SelectedTunnelType = null;
            return;
        }

        foreach (var option in TunnelTypeOption.All.Where(option => node.Supports(option.Type)))
        {
            AvailableTunnelTypes.Add(option);
        }

        SelectedTunnelType = AvailableTunnelTypes.FirstOrDefault(option => option.Type == previous)
                             ?? AvailableTunnelTypes.FirstOrDefault();
    }

    private async Task OpenTunnelEditorAsync()
    {
        var token = FrpAccessKey.Trim();
        if (token.Length == 0)
        {
            FrpTunnelStatus = "请先填写访问密钥。";
            return;
        }

        IsTunnelEditorOpen = true;
        CreateTunnelStatus = string.Empty;
        ScanLocalPorts();

        if (FrpNodes.Count > 0)
        {
            return;
        }

        IsFrpBusy = true;
        try
        {
            var nodes = await _stack.SakuraFrp.GetNodesAsync(token).ConfigureAwait(true);
            if (!IsFrpTokenCurrent(token))
            {
                CreateTunnelStatus = "访问密钥已变更，请重新刷新隧道列表。";
                return;
            }

            ApplyNodes(nodes);
            if (FrpNodes.Count == 0)
            {
                CreateTunnelStatus = "这个账号当前没有可用节点，请稍后再试。";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CreateTunnelStatus = ex.Message;
        }
        finally
        {
            IsFrpBusy = false;
        }
    }

    private void ScanLocalPorts()
    {
        FrpLocalPorts.Clear();
        foreach (var port in LocalPortScanner.GetListeningTcpPorts())
        {
            FrpLocalPorts.Add(new LocalPortOption(port));
        }

        var lanPort = int.TryParse(LanPortText.Trim(), out var lan) ? lan : 0;
        var typedPort = int.TryParse(NewTunnelPort.Trim(), out var typed) ? typed : 0;

        SelectedLocalPort = (lanPort > 0 ? FrpLocalPorts.FirstOrDefault(p => p.Port == lanPort) : null)
                            ?? (typedPort > 0 ? FrpLocalPorts.FirstOrDefault(p => p.Port == typedPort) : null)
                            ?? FrpLocalPorts.FirstOrDefault(p => p.Port == 25565)
                            ?? FrpLocalPorts.FirstOrDefault();
    }

    private async Task CreateTunnelAsync()
    {
        var token = FrpAccessKey.Trim();
        if (token.Length == 0)
        {
            CreateTunnelStatus = "请先填写访问密钥。";
            return;
        }

        var node = SelectedTunnelNode;
        if (node is null)
        {
            CreateTunnelStatus = "请先选择节点。";
            return;
        }

        var kind = SelectedTunnelType;
        if (kind is null)
        {
            CreateTunnelStatus = "请先选择隧道类型。";
            return;
        }

        if (!node.Supports(kind.Type))
        {
            CreateTunnelStatus = $"节点「{node.Name}」不支持创建 {kind.Display}。";
            return;
        }

        var port = 0;
        if (kind.NeedsPort
            && (!int.TryParse(NewTunnelPort.Trim(), out port) || port is < 1 or > 65535))
        {
            CreateTunnelStatus = "本地端口必须是 1-65535 之间的数字。";
            return;
        }

        IsFrpBusy = true;
        CreateTunnelStatus = "正在创建隧道…";

        try
        {
            var created = await _stack.SakuraFrp
                .CreateTunnelAsync(
                    token,
                    new SakuraFrpTunnelRequest
                    {
                        Name = NewTunnelName.Trim(),
                        NodeId = node.Id,
                        Type = kind.Type,
                        LocalPort = port,
                        Remote = NewTunnelRemote.Trim(),
                        Note = NewTunnelNote.Trim(),
                    })
                .ConfigureAwait(true);

            IsTunnelEditorOpen = false;
            NewTunnelNote = string.Empty;
            NewTunnelRemote = string.Empty;

            await LoadFrpTunnelsAsync().ConfigureAwait(true);
            if (FrpTunnels.FirstOrDefault(t => t.Id == created.Id) is { } newItem) newItem.IsSelected = true;
            FrpTunnelStatus = $"已创建 {kind.Display}「{created.Name}」（#{created.Id}），远程地址 {created.Remote ?? "由服务端分配"}。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CreateTunnelStatus = ex.Message;
        }
        finally
        {
            IsFrpBusy = false;
        }
    }

    private async Task DeleteTunnelAsync(FrpTunnelItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (MessageBox.Show(
                $"删除隧道「{item.Name}」（#{item.Id}）？删除后无法恢复。",
                "删除隧道",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        IsFrpBusy = true;

        try
        {
            await _stack.SakuraFrp
                .DeleteTunnelsAsync(FrpAccessKey.Trim(), new[] { item.Id })
                .ConfigureAwait(true);

            await _stack.Frp.StopOneAsync(item.Id.ToString()).ConfigureAwait(true);

            await LoadFrpTunnelsAsync().ConfigureAwait(true);
            FrpTunnelStatus = $"已删除隧道「{item.Name}」。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FrpTunnelStatus = ex.Message;
        }
        finally
        {
            IsFrpBusy = false;
        }
    }

    private void ApplyTunnels(IReadOnlyList<SakuraFrpTunnel> tunnels)
    {
        var prevSelected = FrpTunnels
            .Where(t => t.IsSelected)
            .ToDictionary(t => t.Id, _ => true);

        FrpTunnels.Clear();
        foreach (var tunnel in tunnels.OrderBy(t => t.Id))
        {
            var item = FrpTunnelItem.From(tunnel, _frpNodeNames,
                isSelected: prevSelected.TryGetValue(tunnel.Id, out _));
            item.SelectionChanged += () => _startFrpCommand.RaiseCanExecuteChanged();
            FrpTunnels.Add(item);
        }

        if (SelectedTunnel is { } oldSel)
        {
            SelectedTunnel = FrpTunnels.FirstOrDefault(t => t.Id == oldSel.Id) ?? FrpTunnels.FirstOrDefault();
        }
        else
        {
            SelectedTunnel = FrpTunnels.FirstOrDefault();
        }
    }

    private void AppendFrpLog(string line)
    {
        FrpLogs.Add(line);
        while (FrpLogs.Count > 200)
        {
            FrpLogs.RemoveAt(0);
        }
    }

    private async Task CheckTerracottaBinaryAsync()
    {
        TcStatusText = "正在校验陶瓦联机工具…";

        try
        {
            var ready = await Task.Run(() => _stack.Terracotta.IsBinaryReady()).ConfigureAwait(true);
            TcBinaryReady = ready;
            TcStatusText = ready
                ? "选择一种模式：房主创建房间，房客输入房间码加入。"
                : "尚未下载陶瓦联机官方工具（独立开源项目，AGPL-3.0）。";
        }
        catch (Exception ex)
        {
            // 这是 fire-and-forget 调用，异常漏出去会让状态栏永远停在「正在校验…」。
            _stack.Log.Warn("校验陶瓦联机工具失败", ex);
            TcBinaryReady = false;
            TcStatusText = "校验陶瓦联机工具失败：" + ex.Message;
        }
        finally
        {
            RaiseTerracottaViewState();
        }
    }

    private async Task InstallTerracottaAsync()
    {
        IsTcInstalling = true;
        TcInstallProgress = 0;
        TcSpeedText = string.Empty;
        TcStatusText = "正在下载陶瓦联机官方工具…";

        var progress = new Progress<TerracottaInstallProgress>(value =>
        {
            TcInstallProgress = value.Fraction;
            TcSpeedText = FormatSpeed(value.BytesPerSecond);
        });

        try
        {
            await _stack.Terracotta.InstallAsync(progress).ConfigureAwait(true);
            TcBinaryReady = true;
            TcStatusText = "陶瓦联机工具已下载并通过 SHA-256 校验。";
            RaiseTerracottaViewState();
        }
        finally
        {
            IsTcInstalling = false;
            TcSpeedText = string.Empty;
        }
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024)
        {
            return string.Empty;
        }

        return bytesPerSecond < 1024 * 1024
            ? $"{bytesPerSecond / 1024:0} KB/s"
            : $"{bytesPerSecond / 1024 / 1024:0.0} MB/s";
    }

    private async Task StartTerracottaHostAsync()
    {
        IsTcBusy = true;
        TcRoom = string.Empty;
        TcUrl = string.Empty;
        TcStatusText = "正在创建陶瓦房间…";

        try
        {
            var playerName = ResolvePlayerName();
            var state = await _stack.Terracotta.StartHostAsync(playerName).ConfigureAwait(true);
            ApplyTerracottaState(state);

            if (!string.IsNullOrWhiteSpace(state.Room))
            {
                TcStatusText = $"房间已创建：{state.Room}。把房间码发给好友；房主要保持游戏和启动器运行。";
            }
        }
        finally
        {
            IsTcBusy = false;
        }
    }

    private async Task JoinTerracottaAsync()
    {
        IsTcBusy = true;
        TcRoom = string.Empty;
        TcUrl = string.Empty;
        TcStatusText = "正在加入陶瓦房间…";

        try
        {
            var playerName = ResolvePlayerName();
            var state = await _stack.Terracotta.StartJoinAsync(TcJoinCode, playerName).ConfigureAwait(true);
            ApplyTerracottaState(state);

            // 陶瓦房间本身就是一个虚拟局域网，游戏会把它识别为局域网世界。
            // 这里不写服务器列表、也不自动启动游戏，由玩家在游戏里双击进入。
            TcStatusText = string.IsNullOrWhiteSpace(state.Url)
                ? "已加入陶瓦房间。打开游戏，在「局域网世界」中双击陶瓦联机大厅进入。"
                : $"已加入陶瓦房间（{state.Url}）。打开游戏，在「局域网世界」中双击陶瓦联机大厅进入。";
        }
        finally
        {
            IsTcBusy = false;
        }
    }

    private async Task ReturnTerracottaAsync()
    {
        TcStatusText = "正在返回陶瓦主页…";
        await _stack.Terracotta.ReturnToWaitingAsync().ConfigureAwait(true);
        ApplyTerracottaState(_stack.Terracotta.State);
    }

    private async Task StopTerracottaAsync()
    {
        TcStatusText = "正在退出陶瓦联机…";
        var state = await _stack.Terracotta.StopAsync().ConfigureAwait(true);
        ApplyTerracottaState(state);
        TcStatusText = "已退出陶瓦联机。";
    }

    private void ApplyTerracottaState(TerracottaState state)
    {
        _tcPhase = state.Phase;
        _tcDifficulty = state.Difficulty ?? string.Empty;

        if (state.Phase is TerracottaPhase.Idle or TerracottaPhase.Waiting)
        {
            _tcShowGuestInput = false;
            OnPropertyChanged(nameof(TcShowGuestInput));
        }

        TcProfiles.Clear();
        foreach (var profile in state.Profiles)
        {
            var kind = profile.Kind.ToUpperInvariant() switch
            {
                "HOST" => "房主",
                "GUEST" => "房客",
                _ => "本机",
            };
            TcProfiles.Add($"{profile.Name}（{kind}）");
        }

        OnPropertyChanged(nameof(TcHasProfiles));

        IsTcRunning = state.Phase is TerracottaPhase.HostScanning or TerracottaPhase.HostStarting
            or TerracottaPhase.HostReady or TerracottaPhase.GuestConnecting
            or TerracottaPhase.GuestStarting or TerracottaPhase.GuestReady;

        // 空闲/停止时房间码与地址已经失效，继续留在界面上会被复制到不存在的房间
        if (state.Phase == TerracottaPhase.Idle)
        {
            TcRoom = string.Empty;
            TcUrl = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(state.Room))
        {
            TcRoom = state.Room;
        }

        if (!string.IsNullOrWhiteSpace(state.Url))
        {
            TcUrl = state.Url;
        }

        if (!string.IsNullOrWhiteSpace(state.Error))
        {
            TcStatusText = "陶瓦联机失败：" + state.Error;
        }
        else
        {
            TcStatusText = state.Phase switch
            {
                TerracottaPhase.Waiting => "选择一种模式开始联机。",
                TerracottaPhase.HostScanning => "正在扫描本机游戏端口…请确认已进入存档并「对局域网开放」。",
                TerracottaPhase.HostStarting => "正在创建房间…",
                TerracottaPhase.HostReady => "房间已创建，把房间码发给好友。",
                TerracottaPhase.GuestConnecting => "正在加入房间…",
                TerracottaPhase.GuestStarting => "正在建立连接…",
                TerracottaPhase.GuestReady => "已加入房间。打开游戏，在「局域网世界」中双击陶瓦联机大厅进入。",
                TerracottaPhase.Exception => "联机失败，请重试。",
                _ => state.Message ?? "选择一种模式开始联机。",
            };
        }

        RaiseTerracottaViewState();
    }

    private void RaiseTerracottaViewState()
    {
        OnPropertyChanged(nameof(TcShowModes));
        OnPropertyChanged(nameof(TcShowModePicker));
        OnPropertyChanged(nameof(TcShowProgress));
        OnPropertyChanged(nameof(TcShowHostReady));
        OnPropertyChanged(nameof(TcShowGuestReady));
        OnPropertyChanged(nameof(TcShowError));
        OnPropertyChanged(nameof(TcShowDifficulty));
        OnPropertyChanged(nameof(TcDifficultyWarning));
        OnPropertyChanged(nameof(TcDifficultyText));
        _startTcHostCommand.RaiseCanExecuteChanged();
        _joinTcCommand.RaiseCanExecuteChanged();
        _returnTcCommand.RaiseCanExecuteChanged();
        _stopTcCommand.RaiseCanExecuteChanged();
    }

    private string ResolvePlayerName()
    {
        // 直接使用当前账号名作为陶瓦昵称，不再单独提供设置项。
        var name = _stack.Accounts.Selected?.Name;
        return string.IsNullOrWhiteSpace(name) ? "MCLauncher" : name.Trim();
    }

    private void JoinByAddress()
    {
        if (!DirectProtocol.TryParseAddress(JoinAddressText, out var host, out var port))
        {
            JoinStatusText = "地址格式无效，请填写 host 或 host:port，例如 1.2.3.4:25565。";
            return;
        }

        var instance = SelectedInstance;
        if (instance is null)
        {
            JoinStatusText = "请先选择实例。";
            return;
        }

        LaunchJoin(instance, host, port, $"联机 · {instance.Display}");
        JoinStatusText = $"正在启动 {instance.Display} 并加入 {DirectProtocol.FormatAddress(host, port)}…";
    }

    private void LaunchJoin(InstalledVersionInfo instance, string host, int port, string serverName)
    {
        var directory = _stack.GetInstanceDirectory(instance.Id, _stack.IsIsolated(instance.Id));
        var address = DirectProtocol.FormatAddress(host, port);

        try
        {
            var servers = _stack.ServerList.Load(directory).ToList();
            var existing = servers.FirstOrDefault(server =>
                string.Equals(server.Address, address, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                servers.Insert(0, new MinecraftServerEntry { Name = serverName, Address = address });
            }
            else
            {
                existing.Name = serverName;
            }

            _stack.ServerList.Save(directory, servers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _stack.Log.Warn("写入服务器列表失败", ex);
        }

        _launchServer(instance.Id, host, port);
    }

    private void Copy(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _stack.Log.Warn("写入剪贴板失败", ex);
        }
    }

    private void RaiseCommandStates()
    {
        _refreshNetworkCommand.RaiseCanExecuteChanged();
        _detectPortCommand.RaiseCanExecuteChanged();
        _startDirectCommand.RaiseCanExecuteChanged();
        _stopDirectCommand.RaiseCanExecuteChanged();
        _removeFirewallCommand.RaiseCanExecuteChanged();
        _joinDirectCommand.RaiseCanExecuteChanged();
        _startFrpCommand.RaiseCanExecuteChanged();
        _stopFrpCommand.RaiseCanExecuteChanged();
        _installFrpCommand.RaiseCanExecuteChanged();
        _installTcCommand.RaiseCanExecuteChanged();
        _startTcHostCommand.RaiseCanExecuteChanged();
        _joinTcCommand.RaiseCanExecuteChanged();
        _stopTcCommand.RaiseCanExecuteChanged();
        _returnTcCommand.RaiseCanExecuteChanged();
        _joinAddressCommand.RaiseCanExecuteChanged();
        _loadFrpTunnelsCommand.RaiseCanExecuteChanged();
        _openTunnelEditorCommand.RaiseCanExecuteChanged();
        _createTunnelCommand.RaiseCanExecuteChanged();
        _deleteTunnelCommand.RaiseCanExecuteChanged();
    }
}

public class FrpTunnelItem : ViewModelBase
{
    public required int Id { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    public required string NodeName { get; init; }

    public required string LocalAddress { get; init; }

    public required string Remote { get; init; }

    public bool Online { get; init; }

    // 0 正常、2 封禁
    public int Status { get; init; }

    public string? StatusReason { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                SelectionChanged?.Invoke();
            }
        }
    }

    private bool _isSelected;

    public event Action? SelectionChanged;

    public string Title => $"{Name}  #{Id}";

    public string Detail =>
        $"{Type.ToUpperInvariant()} · 节点 {NodeName} · 本地 {LocalAddress}"
        + (string.IsNullOrWhiteSpace(Remote) ? string.Empty : $" → {Remote}");

    public string StateText => Status == 2
        ? string.IsNullOrWhiteSpace(StatusReason) ? "已封禁" : $"已封禁：{StatusReason}"
        : Online ? "在线" : "离线";

    public static FrpTunnelItem From(SakuraFrpTunnel tunnel, IReadOnlyDictionary<int, string> nodeNames, bool isSelected = false) => new()
    {
        Id = tunnel.Id,
        Name = tunnel.Name,
        Type = tunnel.Type,
        NodeName = nodeNames.TryGetValue(tunnel.Node, out var name) ? name : $"#{tunnel.Node}",
        LocalAddress = $"{tunnel.LocalIp}:{tunnel.LocalPort}",
        Remote = tunnel.Remote,
        Online = tunnel.Online,
        Status = tunnel.Status,
        StatusReason = tunnel.StatusReason,
        IsSelected = isSelected,
    };
}

public sealed class FrpNodeOption
{
    public FrpNodeOption(SakuraFrpNode node)
    {
        Id = node.Id;
        Name = node.Name;
        Host = node.Host;
        PublicGameAllowed = node.PublicGameAllowed;
        WebsiteAllowed = node.WebsiteAllowed;
        SupportsUdp = node.SupportsUdp;
        IsBeta = node.IsBeta;
    }

    public int Id { get; }

    public string Name { get; }

    public string Host { get; }

    public bool PublicGameAllowed { get; }

    public bool WebsiteAllowed { get; }

    public bool SupportsUdp { get; }

    public bool IsBeta { get; }

    public bool Supports(string type) => type switch
    {
        SakuraFrpTunnelTypes.Tcp => true,
        SakuraFrpTunnelTypes.Udp => SupportsUdp,
        // WOL 靠 UDP 发唤醒包，禁 UDP 的节点同样建不了。
        SakuraFrpTunnelTypes.Wol => SupportsUdp,
        SakuraFrpTunnelTypes.Http or SakuraFrpTunnelTypes.Https => WebsiteAllowed,
        _ => false,
    };

    public string Tags
    {
        get
        {
            var tags = new List<string>();
            if (WebsiteAllowed) tags.Add("可建站");
            if (PublicGameAllowed) tags.Add("公开游戏");
            if (!SupportsUdp) tags.Add("禁UDP");
            if (IsBeta) tags.Add("BETA");
            return string.Join(" / ", tags);
        }
    }

    public string Display
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(Host) ? Name : $"{Name} · {Host}";
            return string.IsNullOrWhiteSpace(Tags) ? name : $"{name}（{Tags}）";
        }
    }

    public override string ToString() => Display;
}

public sealed class TunnelTypeOption
{
    public TunnelTypeOption(string type, string display, bool needsPort, bool needsDomain)
    {
        Type = type;
        Display = display;
        NeedsPort = needsPort;
        NeedsDomain = needsDomain;
    }

    public static readonly IReadOnlyList<TunnelTypeOption> All = new[]
    {
        new TunnelTypeOption(SakuraFrpTunnelTypes.Tcp, "TCP 隧道", needsPort: true, needsDomain: false),
        new TunnelTypeOption(SakuraFrpTunnelTypes.Udp, "UDP 隧道", needsPort: true, needsDomain: false),
        new TunnelTypeOption(SakuraFrpTunnelTypes.Http, "HTTP 建站隧道", needsPort: true, needsDomain: true),
        new TunnelTypeOption(SakuraFrpTunnelTypes.Https, "HTTPS 建站隧道", needsPort: true, needsDomain: true),
        new TunnelTypeOption(SakuraFrpTunnelTypes.Wol, "WOL 开机隧道", needsPort: false, needsDomain: false),
    };

    public string Type { get; }

    public string Display { get; }

    public bool NeedsPort { get; }

    public bool NeedsDomain { get; }

    public override string ToString() => Display;
}

public sealed class LocalPortOption
{
    public LocalPortOption(LocalListeningPort port, string? note = null)
    {
        Port = port.Port;
        ProcessName = port.ProcessName;
        Note = string.IsNullOrWhiteSpace(note) ? null : note;
    }

    public int Port { get; }

    public string ProcessName { get; }

    public string? Note { get; }

    public string Display => Note is not null
        ? $"{Port} · {Note}"
        : string.IsNullOrWhiteSpace(ProcessName)
            ? Port.ToString()
            : $"{Port} · {ProcessName}";

    public override string ToString() => Display;
}
