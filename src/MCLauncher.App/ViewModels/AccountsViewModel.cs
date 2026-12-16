using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;
using MCLauncher.Core.Services.Auth;

namespace MCLauncher.App.ViewModels;

public sealed class AccountItem : ViewModelBase
{
    private bool _isSelected;
    private ImageSource? _avatar;

    public required Account Account { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(CurrentMark));
            }
        }
    }

    public string CurrentMark => _isSelected ? "√" : string.Empty;

    public ImageSource? Avatar
    {
        get => _avatar;
        set => SetProperty(ref _avatar, value);
    }

    public string GameId => Account.Name;

    public string XboxName => Account.IsMicrosoft
        ? string.IsNullOrWhiteSpace(Account.XboxName) ? "未获取" : Account.XboxName!
        : "无";

    public bool IsDisabled => Account.IsDisabled;

    public bool CanCheck => Account.Kind != AccountKind.Offline;

    public string DisabledReasonText => Account.DisabledReason ?? "账号已失效，请重新登录";

    public string AccountTypeText => Account.Kind switch
    {
        AccountKind.Microsoft => "微软账户",
        AccountKind.External => "外置登录",
        _ => "离线模式",
    };

    public bool IsMicrosoft => Account.IsMicrosoft;
}

public sealed class CapeItem
{
    public required MinecraftCape Cape { get; init; }

    public string Id => Cape.Id;

    public string Name => string.IsNullOrWhiteSpace(Cape.Alias) ? "披风" : Cape.Alias!;

    public bool IsActive => Cape.IsActive;

    public ImageSource? Thumbnail { get; init; }
}

public sealed class AuthServerItem
{
    public required AuthServerEntry Entry { get; init; }

    public bool IsCustom { get; init; }

    public string Name => Entry.Name;

    public string Host
    {
        get
        {
            return Uri.TryCreate(Entry.Url, UriKind.Absolute, out var uri) ? uri.Host : Entry.Url;
        }
    }

    public override string ToString() => Name;
}

public sealed class AccountsViewModel : ViewModelBase
{
    private readonly LauncherStack _stack;
    private readonly AsyncRelayCommand _loginCommand;
    private readonly AsyncRelayCommand _addServerCommand;
    private readonly AsyncRelayCommand _resetSkinCommand;
    private readonly AsyncRelayCommand _reloadSkinCommand;
    private readonly AsyncRelayCommand _checkAllCommand;
    private readonly AsyncRelayCommand<AccountItem> _checkAccountCommand;
    private readonly AvatarService _avatars;

    private string _newAccountName = string.Empty;
    private string _statusText = "选择左侧任意方式添加账号。";
    private bool _isBusy;
    private bool _isCheckingAccounts;
    private CancellationTokenSource? _loginCts;
    private string? _deviceCodeText;
    private string? _deviceCodeLink;

    // 留给用户看清「验证码已复制」提示。
    private static readonly TimeSpan DeviceCodePageOpenDelay = TimeSpan.FromSeconds(3);

    // 离线账户对话框里的正版购买入口。
    private const string BuyMinecraftUrl = "https://apps.microsoft.com/detail/9NXP44L49SHJ";

    // 倒计时期间别让登录阶段文案盖掉复制提示。
    private bool _msProgressMuted;

    private bool _isOfflineDialogOpen;
    private bool _isExternalDialogOpen;
    private bool _isMicrosoftDialogOpen;
    private bool _isServerDialogOpen;

    private AuthServerItem? _selectedAuthServer;
    private string _externalUsername = string.Empty;
    private string _externalError = string.Empty;
    private string _externalHomepage = string.Empty;
    private string _externalRegister = string.Empty;
    private bool _isExternalBusy;
    private int _serverLinksRequest;

    private string _newServerName = string.Empty;
    private string _newServerUrl = string.Empty;
    private string _serverError = string.Empty;
    private bool _isServerBusy;

    private string _offlineError = string.Empty;

    private AccountItem? _selectedAccountItem;
    private bool _isSkinDialogOpen;
    private bool _isSkinBusy;
    private string _skinStatusText = string.Empty;
    private string _personalizeAccountText = string.Empty;
    private string _selectedSkinModel = SkinModelClassic;
    private ImageSource? _capePreview;
    private string _capeName = string.Empty;
    private BitmapSource? _capeTexture;
    private BitmapSource? _skinTexture;
    private Account? _skinAccount;
    private bool _skinModelTouched;

    // 皮肤/披风请求带代号：切换账号或关闭对话框后，旧请求的结果必须丢弃。
    private int _skinLoadGeneration;

    private const string SkinModelClassic = "经典（Steve）";
    private const string SkinModelSlim = "纤细（Alex）";

    public AccountsViewModel(LauncherStack stack)
    {
        _stack = stack;
        _avatars = new AvatarService(stack.Config.ConfigDirectory, stack.Log);

        AddOfflineCommand = new RelayCommand(AddOffline);
        RemoveCommand = new RelayCommand<AccountItem>(Remove);
        SelectCommand = new RelayCommand<AccountItem>(Select);
        RefreshCommand = new RelayCommand(Refresh);
        CancelLoginCommand = new RelayCommand(() => _loginCts?.Cancel());
        OpenDeviceCodePageCommand = new RelayCommand(OpenDeviceCodePage);
        CopyDeviceCodeCommand = new RelayCommand(CopyDeviceCode);
        OpenOfflineDialogCommand = new RelayCommand(OpenOfflineDialog);
        OpenBuyMinecraftCommand = new RelayCommand(() => OpenUrl(BuyMinecraftUrl));
        OpenExternalDialogCommand = new RelayCommand<AuthServerItem>(OpenExternalDialog);
        OpenMicrosoftDialogCommand = new RelayCommand(OpenMicrosoftDialog);
        OpenAddServerDialogCommand = new RelayCommand(OpenAddServerDialog);
        CloseDialogCommand = new RelayCommand(CloseDialogs);
        RemoveServerCommand = new RelayCommand<AuthServerItem>(RemoveServer);
        OpenExternalHomepageCommand = new RelayCommand(() => OpenUrl(_externalHomepage));
        OpenExternalRegisterCommand = new RelayCommand(() => OpenUrl(_externalRegister));
        OpenPersonalizeCommand = new RelayCommand(OpenPersonalize);
        ApplyNoCapeCommand = new RelayCommand(() => _ = ApplyCapeAsync(null));
        ApplyCapeCommand = new AsyncRelayCommand<CapeItem>(ApplyCapeAsync);
        PurgeCommand = new RelayCommand(PurgeAccounts);

        _loginCommand = new AsyncRelayCommand(LoginMicrosoftAsync, () => !IsBusy && HasMsClientId);
        LoginMicrosoftCommand = _loginCommand;

        _addServerCommand = new AsyncRelayCommand(AddServerAsync, () => !IsServerBusy);
        AddServerCommand = _addServerCommand;

        _resetSkinCommand = new AsyncRelayCommand(ResetSkinAsync);
        ResetSkinCommand = _resetSkinCommand;
        _reloadSkinCommand = new AsyncRelayCommand(LoadProfileAsync);
        ReloadSkinCommand = _reloadSkinCommand;

        _checkAllCommand = new AsyncRelayCommand(CheckAllAsync, () => !IsCheckingAccounts);
        CheckAllCommand = _checkAllCommand;

        _checkAccountCommand = new AsyncRelayCommand<AccountItem>(CheckAccountAsync, _ => !IsCheckingAccounts);
        CheckAccountCommand = _checkAccountCommand;

        _stack.Changed += (_, _) => UiThread.Post(Refresh);

        RefreshAuthServers();
        Refresh();
    }

    public ObservableCollection<AccountItem> Accounts { get; } = new();

    public ObservableCollection<AuthServerItem> AuthServers { get; } = new();

    public string NewAccountName
    {
        get => _newAccountName;
        set => SetProperty(ref _newAccountName, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                _loginCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsCheckingAccounts
    {
        get => _isCheckingAccounts;
        private set
        {
            if (SetProperty(ref _isCheckingAccounts, value))
            {
                OnPropertyChanged(nameof(CanCheckAccounts));
                _checkAllCommand.RaiseCanExecuteChanged();
                _checkAccountCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanCheckAccounts => !IsCheckingAccounts;

    public bool IsDialogOpen =>
        _isOfflineDialogOpen || _isExternalDialogOpen || _isMicrosoftDialogOpen || _isServerDialogOpen ||
        _isSkinDialogOpen;

    public bool IsOfflineDialogOpen
    {
        get => _isOfflineDialogOpen;
        private set => SetDialogFlag(ref _isOfflineDialogOpen, value);
    }

    public bool IsExternalDialogOpen
    {
        get => _isExternalDialogOpen;
        private set => SetDialogFlag(ref _isExternalDialogOpen, value);
    }

    public bool IsMicrosoftDialogOpen
    {
        get => _isMicrosoftDialogOpen;
        private set => SetDialogFlag(ref _isMicrosoftDialogOpen, value);
    }

    public bool IsServerDialogOpen
    {
        get => _isServerDialogOpen;
        private set => SetDialogFlag(ref _isServerDialogOpen, value);
    }

    public bool IsSkinDialogOpen
    {
        get => _isSkinDialogOpen;
        private set => SetDialogFlag(ref _isSkinDialogOpen, value);
    }

    public string OfflineError
    {
        get => _offlineError;
        private set => SetProperty(ref _offlineError, value);
    }

    public AccountItem? SelectedAccountItem
    {
        get => _selectedAccountItem;
        set
        {
            if (SetProperty(ref _selectedAccountItem, value))
            {
                OnPropertyChanged(nameof(CanPersonalize));
                OnPropertyChanged(nameof(CanSetCurrent));
            }
        }
    }

    public bool CanPersonalize =>
        PersonalizeTarget is { Account.IsMicrosoft: true, Account.IsDisabled: false };

    private AccountItem? PersonalizeTarget =>
        SelectedAccountItem
        ?? Accounts.FirstOrDefault(item =>
            string.Equals(item.Account.Uuid, _stack.Accounts.Selected?.Uuid, StringComparison.OrdinalIgnoreCase));

    public bool CanSetCurrent => SelectedAccountItem is { Account.IsDisabled: false };

    public bool IsSkinBusy
    {
        get => _isSkinBusy;
        private set
        {
            if (SetProperty(ref _isSkinBusy, value))
            {
                OnPropertyChanged(nameof(CanInteractSkin));
            }
        }
    }

    public bool CanInteractSkin => !IsSkinBusy;

    public string SkinStatusText
    {
        get => _skinStatusText;
        private set => SetProperty(ref _skinStatusText, value);
    }

    public string PersonalizeAccountText
    {
        get => _personalizeAccountText;
        private set => SetProperty(ref _personalizeAccountText, value);
    }

    public IReadOnlyList<string> SkinModels { get; } = new[] { SkinModelClassic, SkinModelSlim };

    public string SelectedSkinModel
    {
        get => _selectedSkinModel;
        set
        {
            if (SetProperty(ref _selectedSkinModel, value))
            {
                _skinModelTouched = true;
                UpdateSkinPreview();
            }
        }
    }

    public BitmapSource? SkinTexture => _skinTexture;

    public bool IsSlimSkin => string.Equals(SelectedSkinModel, SkinModelSlim, StringComparison.Ordinal);

    public ImageSource? CapePreview => _capePreview;

    public BitmapSource? CapeTexture => _capeTexture;

    public bool ShowSkinPlaceholder => _skinTexture is null;

    public bool ShowCapePlaceholder => _capePreview is null;

    public bool ShowCapeListPlaceholder => Capes.Count == 0;

    public string CapeSummary => string.IsNullOrWhiteSpace(_capeName)
        ? "当前没有披风"
        : $"当前披风：{_capeName}";

    public ObservableCollection<CapeItem> Capes { get; } = new();

    public AuthServerItem? SelectedAuthServer
    {
        get => _selectedAuthServer;
        private set
        {
            if (SetProperty(ref _selectedAuthServer, value))
            {
                OnPropertyChanged(nameof(SelectedAuthServerName));
            }
        }
    }

    public string SelectedAuthServerName => SelectedAuthServer?.Name ?? string.Empty;

    public string ExternalUsername
    {
        get => _externalUsername;
        set => SetProperty(ref _externalUsername, value);
    }

    public string ExternalError
    {
        get => _externalError;
        private set
        {
            if (SetProperty(ref _externalError, value))
            {
                OnPropertyChanged(nameof(HasExternalError));
            }
        }
    }

    public bool HasExternalError => !string.IsNullOrWhiteSpace(ExternalError);

    public bool HasExternalHomepage => !string.IsNullOrWhiteSpace(_externalHomepage);

    public bool HasExternalRegister => !string.IsNullOrWhiteSpace(_externalRegister);

    public bool IsExternalBusy
    {
        get => _isExternalBusy;
        private set => SetProperty(ref _isExternalBusy, value);
    }

    public string NewServerName
    {
        get => _newServerName;
        set => SetProperty(ref _newServerName, value);
    }

    public string NewServerUrl
    {
        get => _newServerUrl;
        set => SetProperty(ref _newServerUrl, value);
    }

    public string ServerError
    {
        get => _serverError;
        private set => SetProperty(ref _serverError, value);
    }

    public bool IsServerBusy
    {
        get => _isServerBusy;
        private set
        {
            if (SetProperty(ref _isServerBusy, value))
            {
                _addServerCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string DeviceCodeText
    {
        get => _deviceCodeText ?? string.Empty;
        private set
        {
            _deviceCodeText = string.IsNullOrWhiteSpace(value) ? null : value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDeviceCode));
        }
    }

    public string DeviceCodeLink
    {
        get => _deviceCodeLink ?? string.Empty;
        private set
        {
            _deviceCodeLink = string.IsNullOrWhiteSpace(value) ? null : value;
            OnPropertyChanged();
        }
    }

    public bool HasDeviceCode => _deviceCodeText is not null;

    public bool HasMsClientId => _stack.Config.ResolveMsClientId() is not null;

    public string MsClientIdHint => HasMsClientId
        ? "已启用微软正版登录。"
        : "当前版本未配置微软登录客户端 ID，无法使用微软正版登录；请使用离线或外置登录账户。";

    public string MsSetupHint => _stack.MicrosoftAuth.DescribeSetup();

    public string SelectedAccountText => _stack.Accounts.Selected is { } account
        ? $"当前账号：{account}"
        : "当前没有可用账号（请先添加一个账号）";

    public ICommand AddOfflineCommand { get; }

    public ICommand RemoveCommand { get; }

    public ICommand SelectCommand { get; }

    public ICommand RefreshCommand { get; }

    public ICommand LoginMicrosoftCommand { get; }

    public ICommand OpenDeviceCodePageCommand { get; }

    public ICommand CopyDeviceCodeCommand { get; }

    public ICommand CancelLoginCommand { get; }

    public ICommand OpenOfflineDialogCommand { get; }

    public ICommand OpenBuyMinecraftCommand { get; }

    public ICommand OpenExternalDialogCommand { get; }

    public ICommand OpenMicrosoftDialogCommand { get; }

    public ICommand OpenAddServerDialogCommand { get; }

    public ICommand CloseDialogCommand { get; }

    public ICommand RemoveServerCommand { get; }

    public ICommand OpenExternalHomepageCommand { get; }

    public ICommand OpenExternalRegisterCommand { get; }

    public ICommand AddServerCommand { get; }

    public ICommand OpenPersonalizeCommand { get; }

    public ICommand ResetSkinCommand { get; }

    public ICommand ReloadSkinCommand { get; }

    public ICommand ApplyCapeCommand { get; }

    public ICommand ApplyNoCapeCommand { get; }

    public ICommand CheckAllCommand { get; }

    public ICommand CheckAccountCommand { get; }

    public ICommand PurgeCommand { get; }

    public void Refresh()
    {
        var selectedUuid = _stack.Accounts.Selected?.Uuid;
        var selectedRowUuid = SelectedAccountItem?.Account.Uuid;

        Accounts.Clear();
        foreach (var account in _stack.Accounts.Accounts)
        {
            var hasCachedAvatar = TryGetCachedAvatar(account, out var avatar);
            var item = new AccountItem
            {
                Account = account,
                IsSelected = account.Uuid == selectedUuid,
                Avatar = avatar,
            };

            Accounts.Add(item);

            if (hasCachedAvatar)
            {
                continue;
            }

            if (account.IsMicrosoft || account.IsExternal)
            {
                _ = LoadAvatarAsync(item, account);
            }
            else
            {
                _ = LoadOfflineAvatarAsync(item, account);
            }
        }

        // 重建列表会清掉 ListView 的选中项，先恢复手动选中的那行。
        var rowUuid = selectedRowUuid ?? selectedUuid;
        SelectedAccountItem =
            (rowUuid is null
                ? null
                : Accounts.FirstOrDefault(item =>
                    string.Equals(item.Account.Uuid, rowUuid, StringComparison.OrdinalIgnoreCase)))
            ?? Accounts.FirstOrDefault(item =>
                string.Equals(item.Account.Uuid, selectedUuid, StringComparison.OrdinalIgnoreCase))
            ?? Accounts.FirstOrDefault();

        OnPropertyChanged(nameof(HasMsClientId));
        OnPropertyChanged(nameof(MsClientIdHint));
        OnPropertyChanged(nameof(MsSetupHint));
        OnPropertyChanged(nameof(SelectedAccountText));
        _loginCommand.RaiseCanExecuteChanged();
    }

    private void RefreshAuthServers()
    {
        AuthServers.Clear();
        foreach (var entry in _stack.Config.Settings.AuthServers)
        {
            AuthServers.Add(new AuthServerItem { Entry = entry });
        }
    }

    private async Task CheckAllAsync()
    {
        if (IsCheckingAccounts)
        {
            return;
        }

        IsCheckingAccounts = true;
        StatusText = "正在检查账号可用性…";

        var usable = 0;
        var unavailable = 0;
        var unknown = 0;

        try
        {
            var targets = _stack.Accounts.Accounts
                .Where(a => a.Kind != AccountKind.Offline)
                .ToList();

            if (targets.Count == 0)
            {
                StatusText = "没有需要检查的账号（离线账号不需要检查）";
                return;
            }

            foreach (var account in targets)
            {
                var result = await _stack.AccountHealth.CheckAsync(account);

                // 检查期间被删除的账号已经不在列表里，别再算进"暂时无法检查"。
                if (string.Equals(result.Message, AccountHealthService.AccountDeletedMessage, StringComparison.Ordinal))
                {
                    continue;
                }

                switch (result.Health)
                {
                    case AccountHealth.Usable:
                        usable++;
                        break;
                    case AccountHealth.Unavailable:
                        unavailable++;
                        break;
                    default:
                        unknown++;
                        break;
                }
            }

            StatusText = unknown > 0
                ? $"检查完成：{usable} 个可用，{unavailable} 个已失效，{unknown} 个暂时无法检查"
                : $"检查完成：{usable} 个可用，{unavailable} 个已失效";
        }
        catch (Exception ex)
        {
            _stack.Log.Error("检查账号可用性失败", ex);
            StatusText = "检查失败：" + ex.Message;
        }
        finally
        {
            IsCheckingAccounts = false;

            // RaiseChanged 会触发本页订阅的 Refresh，再显式调用一次会重复探测头像。
            _stack.RaiseChanged();
        }
    }

    private async Task CheckAccountAsync(AccountItem? item)
    {
        if (item is null || IsCheckingAccounts)
        {
            return;
        }

        IsCheckingAccounts = true;
        StatusText = $"正在检查 {item.Account.Name} …";

        try
        {
            var result = await _stack.AccountHealth.CheckAsync(item.Account);
            StatusText = result.Health switch
            {
                AccountHealth.Usable => $"{item.Account.Name}：可用",
                AccountHealth.Unavailable => $"{item.Account.Name} 已失效，请删除后重新登录",
                _ => $"{item.Account.Name}：{result.Message}",
            };
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"检查账号失败（{item.Account.Name}）", ex);
            StatusText = $"检查失败：{ex.Message}";
        }
        finally
        {
            IsCheckingAccounts = false;

            // RaiseChanged 会触发本页订阅的 Refresh，再显式调用一次会重复探测头像。
            _stack.RaiseChanged();
        }
    }

    private bool TryGetCachedAvatar(Account account, out ImageSource avatar)
    {
        ImageSource? cached;
        if (account.IsExternal && !string.IsNullOrWhiteSpace(account.AuthServer))
        {
            cached = _avatars.TryGetCachedExternalHead(account.AuthServer!, account.Uuid);
        }
        else if (account.IsMicrosoft)
        {
            cached = _avatars.TryGetCachedHead(account.Uuid);
        }
        else
        {
            cached = _avatars.TryGetCachedPremiumHead(account.Name);
        }

        avatar = cached ?? AvatarService.DefaultHeadFor(account.Uuid);
        return cached is not null;
    }

    private async Task LoadAvatarAsync(AccountItem item, Account account)
    {
        try
        {
            var image = account.IsExternal && !string.IsNullOrWhiteSpace(account.AuthServer)
                ? await _avatars.LoadExternalHeadAsync(account.AuthServer!, account.Uuid, CancellationToken.None)
                    .ConfigureAwait(false)
                : await _avatars.LoadMicrosoftHeadAsync(account.Uuid, CancellationToken.None)
                    .ConfigureAwait(false);

            if (image is not null)
            {
                UiThread.Post(() => item.Avatar = image);
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"加载账号头像失败（{account.Name}）", ex);
        }
    }

    private async Task LoadOfflineAvatarAsync(AccountItem item, Account account)
    {
        try
        {
            var image = await _avatars
                .TryLoadPremiumHeadByNameAsync(account.Name, CancellationToken.None)
                .ConfigureAwait(false);

            if (image is not null)
            {
                UiThread.Post(() => item.Avatar = image);
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"加载离线账号的正版头像失败（{account.Name}）", ex);
        }
    }

    public void SetCurrent(AccountItem? item) => Select(item);

    private void OpenOfflineDialog()
    {
        OfflineError = string.Empty;
        NewAccountName = string.Empty;
        IsOfflineDialogOpen = true;
    }

    private void OpenMicrosoftDialog()
    {
        StatusText = HasMsClientId ? "正在申请登录码…" : MsClientIdHint;
        IsMicrosoftDialogOpen = true;

        if (HasMsClientId && _loginCommand.CanExecute(null))
        {
            _loginCommand.Execute(null);
        }
    }

    private void OpenExternalDialog(AuthServerItem? server)
    {
        if (server is null)
        {
            return;
        }

        SelectedAuthServer = server;
        ExternalUsername = string.Empty;
        ExternalError = string.Empty;
        _externalHomepage = string.Empty;
        _externalRegister = string.Empty;
        OnPropertyChanged(nameof(HasExternalHomepage));
        OnPropertyChanged(nameof(HasExternalRegister));
        IsExternalDialogOpen = true;

        // 连续打开两个外置登录服务器时，只让最后一次请求的元数据生效。
        var request = ++_serverLinksRequest;
        _ = LoadServerLinksAsync(server.Entry.Url, request);
    }

    private async Task LoadServerLinksAsync(string url, int request)
    {
        try
        {
            var metadata = await _stack.AuthlibAuth.FetchMetadataAsync(url).ConfigureAwait(false);
            UiThread.Post(() =>
            {
                if (request != _serverLinksRequest)
                {
                    return;
                }

                _externalHomepage = metadata.Homepage ?? string.Empty;
                _externalRegister = metadata.Register ?? string.Empty;
                OnPropertyChanged(nameof(HasExternalHomepage));
                OnPropertyChanged(nameof(HasExternalRegister));
            });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("获取认证服务器元数据失败", ex);
        }
    }

    private void OpenAddServerDialog()
    {
        NewServerName = string.Empty;
        NewServerUrl = string.Empty;
        ServerError = string.Empty;
        IsServerDialogOpen = true;
    }

    private void CloseDialogs()
    {
        if (IsMicrosoftDialogOpen)
        {
            _loginCts?.Cancel();
        }

        IsOfflineDialogOpen = false;
        IsExternalDialogOpen = false;
        IsMicrosoftDialogOpen = false;
        IsServerDialogOpen = false;
        IsSkinDialogOpen = false;

        // 关闭皮肤对话框后，在途的加载/上传结果不能再回写
        _skinLoadGeneration++;
        DeviceCodeText = string.Empty;
        DeviceCodeLink = string.Empty;
    }

    private void AddOffline()
    {
        OfflineError = string.Empty;

        try
        {
            var account = _stack.Accounts.AddOffline(NewAccountName);
            NewAccountName = string.Empty;
            _stack.Config.Save();
            StatusText = $"已添加离线账号：{account.Name}";
            CloseDialogs();
            _stack.RaiseChanged();
        }
        catch (Exception ex)
        {
            OfflineError = ex.Message;
        }
    }

    private void Remove(AccountItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (_stack.Accounts.Remove(item.Account))
        {
            _stack.Config.Save();
            StatusText = $"已删除账号：{item.Account.Name}";
            _stack.RaiseChanged();
        }
    }

    // 不可恢复：accounts.json 和 TPM 里的密钥都会删掉
    private void PurgeAccounts()
    {
        var message = "确定销毁本地账号凭据并释放本机密钥？\n\n"
                      + "将删除加密的 accounts.json、清除当前账号，并从 TPM 中删除持久化密钥。"
                      + "所有账号（含微软 / 外置登录令牌）都会从本启动器移除，无法恢复，需要重新登录。";

        if (MessageBox.Show(message, "销毁本地账号凭据", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
        {
            return;
        }

        CloseDialogs();
        _skinAccount = null;
        _skinLoadGeneration++;

        StatusText = _stack.Accounts.PurgeAllAccounts()
            ? "已销毁本地账号凭据，并释放 TPM/DPAPI 本机密钥。"
            : "账号文件删除失败，请查看日志后重试。";

        _stack.RaiseChanged();
    }

    private void Select(AccountItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (item.Account.IsDisabled)
        {
            StatusText = $"账号「{item.Account.Name}」已失效，只能删除或重新登录";
            return;
        }

        _stack.Accounts.Select(item.Account);
        _stack.Config.Save();
        StatusText = $"已切换账号：{item.Account}";

        foreach (var row in Accounts)
        {
            row.IsSelected = string.Equals(row.Account.Uuid, item.Account.Uuid, StringComparison.OrdinalIgnoreCase);
        }

        _stack.RaiseChanged();
    }

    public async Task LoginExternalAsync(string password)
    {
        if (SelectedAuthServer is null)
        {
            ExternalError = "请选择认证服务器";
            return;
        }

        if (string.IsNullOrWhiteSpace(ExternalUsername))
        {
            ExternalError = "请输入用户名";
            return;
        }

        if (string.IsNullOrEmpty(password))
        {
            ExternalError = "请输入密码";
            return;
        }

        IsExternalBusy = true;
        ExternalError = string.Empty;

        try
        {
            var account = await _stack.AuthlibAuth
                .LoginAsync(SelectedAuthServer.Entry, ExternalUsername.Trim(), password)
                .ConfigureAwait(true);

            _stack.Accounts.Upsert(account);
            _stack.Config.Save();
            StatusText = $"已登录 {account.Name}（{account.AuthServerName}）";
            CloseDialogs();
            Refresh();
            _stack.RaiseChanged();
        }
        catch (AuthlibAuthException ex)
        {
            ExternalError = ex.Message;
        }
        catch (Exception ex)
        {
            _stack.Log.Error("外置登录异常", ex);
            ExternalError = "登录失败：" + ex.Message;
        }
        finally
        {
            IsExternalBusy = false;
        }
    }

    private void OpenPersonalize()
    {
        var item = PersonalizeTarget;
        if (item is null || item.Account.IsMicrosoft != true || item.Account.IsDisabled)
        {
            return;
        }

        _skinAccount = item.Account;
        PersonalizeAccountText = $"{item.Account.Name} · 微软账户";
        SkinStatusText = "正在读取皮肤与披风…";
        _skinTexture = null;
        _skinModelTouched = false;
        _capeName = string.Empty;
        OnPropertyChanged(nameof(CapeSummary));
        UpdateSkinPreview();
        SetCapePreview(null);
        Capes.Clear();
        OnPropertyChanged(nameof(ShowCapeListPlaceholder));
        IsSkinDialogOpen = true;

        _ = LoadProfileAsync();
    }

    private async Task LoadProfileAsync()
    {
        var account = _skinAccount;
        if (account is null)
        {
            return;
        }

        var generation = ++_skinLoadGeneration;
        IsSkinBusy = true;
        SkinStatusText = "正在读取皮肤与披风…";

        try
        {
            await LoadProfileCoreAsync(generation, account);
        }
        catch (MinecraftProfileException ex)
        {
            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = ex.Message;
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("读取皮肤与披风失败", ex);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = "读取失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == _skinLoadGeneration)
            {
                IsSkinBusy = false;
            }
        }
    }

    private bool IsSkinLoadCurrent(int generation, Account account) =>
        generation == _skinLoadGeneration
        && IsSkinDialogOpen
        && ReferenceEquals(_skinAccount, account);

    private async Task LoadProfileCoreAsync(int generation, Account account)
    {
        var profile = await _stack.Profiles.GetProfileAsync(account);
        if (!IsSkinLoadCurrent(generation, account))
        {
            return;
        }

        var skinTexture = await TryDownloadTextureAsync(profile.SkinUrl);
        if (!IsSkinLoadCurrent(generation, account))
        {
            return;
        }

        var capeTexture = await TryDownloadTextureAsync(profile.ActiveCape?.Url);
        if (!IsSkinLoadCurrent(generation, account))
        {
            return;
        }

        var capeItems = new List<CapeItem>();
        foreach (var cape in profile.Capes)
        {
            var texture = await TryDownloadTextureAsync(cape.Url);
            if (!IsSkinLoadCurrent(generation, account))
            {
                return;
            }

            capeItems.Add(new CapeItem
            {
                Cape = cape,
                Thumbnail = texture is null ? null : SkinPreviewRenderer.DrawCape(texture, 34, 54),
            });
        }

        if (!IsSkinLoadCurrent(generation, account))
        {
            return;
        }

        _skinTexture = skinTexture;
        _selectedSkinModel = profile.SkinVariant == SkinVariant.Slim ? SkinModelSlim : SkinModelClassic;
        _skinModelTouched = false;
        OnPropertyChanged(nameof(SelectedSkinModel));
        UpdateSkinPreview();

        SetCapePreview(capeTexture);
        _capeName = profile.ActiveCape is null
            ? string.Empty
            : profile.ActiveCape.Alias ?? "默认披风";
        OnPropertyChanged(nameof(CapeSummary));

        Capes.Clear();
        foreach (var item in capeItems)
        {
            Capes.Add(item);
        }

        OnPropertyChanged(nameof(ShowCapeListPlaceholder));
        SkinStatusText = skinTexture is null
            ? "该账号还没有上传皮肤（游戏内使用默认皮肤）。"
            : "已加载当前皮肤与披风。";
    }

    private async Task<BitmapSource?> TryDownloadTextureAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        try
        {
            var bytes = await _stack.Profiles.DownloadTextureAsync(url);
            return SkinPreviewRenderer.LoadTexture(bytes);
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"下载纹理失败：{url}", ex);
            return null;
        }
    }

    public async Task ApplySkinFileAsync(string path)
    {
        var account = _skinAccount;
        if (account is null || IsSkinBusy)
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_skinAccount, account))
            {
                SkinStatusText = "读取皮肤文件失败：" + ex.Message;
            }

            return;
        }

        if (!ReferenceEquals(_skinAccount, account))
        {
            return;
        }

        var texture = SkinPreviewRenderer.LoadTexture(bytes);
        if (texture is null || !SkinPreviewRenderer.IsValidSkinSize(texture))
        {
            SkinStatusText = "皮肤文件无效：请选择 64×64（或 64×32）的 PNG。";
            return;
        }

        if (!_skinModelTouched)
        {
            SelectedSkinModel = texture.PixelHeight >= 64 && SkinPreviewRenderer.DetectSlim(texture)
                ? SkinModelSlim
                : SkinModelClassic;
            _skinModelTouched = false;
        }

        var slim = string.Equals(SelectedSkinModel, SkinModelSlim, StringComparison.Ordinal);

        var generation = ++_skinLoadGeneration;
        IsSkinBusy = true;
        SkinStatusText = "正在上传皮肤…";

        try
        {
            await _stack.Profiles.UploadSkinAsync(
                account, bytes, slim ? SkinVariant.Slim : SkinVariant.Classic);
            await LoadProfileCoreAsync(generation, account);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = "皮肤已更新，进入游戏后生效。";
            }
        }
        catch (MinecraftProfileException ex)
        {
            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = ex.Message;
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("上传皮肤失败", ex);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = "上传失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == _skinLoadGeneration)
            {
                IsSkinBusy = false;
            }
        }
    }

    private async Task ResetSkinAsync()
    {
        var account = _skinAccount;
        if (account is null || IsSkinBusy)
        {
            return;
        }

        var generation = ++_skinLoadGeneration;
        IsSkinBusy = true;
        SkinStatusText = "正在恢复默认皮肤…";

        try
        {
            await _stack.Profiles.ResetSkinAsync(account);
            await LoadProfileCoreAsync(generation, account);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = "已恢复默认皮肤。";
            }
        }
        catch (MinecraftProfileException ex)
        {
            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = ex.Message;
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("恢复默认皮肤失败", ex);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = "恢复失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == _skinLoadGeneration)
            {
                IsSkinBusy = false;
            }
        }
    }

    private async Task ApplyCapeAsync(CapeItem? item)
    {
        var account = _skinAccount;
        if (account is null || IsSkinBusy)
        {
            return;
        }

        var generation = ++_skinLoadGeneration;
        IsSkinBusy = true;
        SkinStatusText = item is null ? "正在隐藏披风…" : $"正在更换披风：{item.Name}…";

        try
        {
            await _stack.Profiles.SetCapeAsync(account, item?.Id);
            await LoadProfileCoreAsync(generation, account);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = item is null ? "披风已隐藏。" : $"已更换披风：{item.Name}。";
            }
        }
        catch (MinecraftProfileException ex)
        {
            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = ex.Message;
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("更换披风失败", ex);

            if (IsSkinLoadCurrent(generation, account))
            {
                SkinStatusText = "更换披风失败：" + ex.Message;
            }
        }
        finally
        {
            if (generation == _skinLoadGeneration)
            {
                IsSkinBusy = false;
            }
        }
    }

    private void UpdateSkinPreview()
    {
        OnPropertyChanged(nameof(SkinTexture));
        OnPropertyChanged(nameof(IsSlimSkin));
        OnPropertyChanged(nameof(ShowSkinPlaceholder));
    }

    private void SetCapePreview(BitmapSource? texture)
    {
        _capeTexture = texture;
        _capePreview = texture is null ? null : SkinPreviewRenderer.DrawCape(texture, 90, 144);
        OnPropertyChanged(nameof(CapeTexture));
        OnPropertyChanged(nameof(CapePreview));
        OnPropertyChanged(nameof(ShowCapePlaceholder));
    }

    public void SelectAuthServer(AuthServerItem server) => SelectedAuthServer = server;

    public async Task<AuthServerItem> RegisterServerAsync(string name, string url)
    {
        var trimmed = url.Trim();
        if (!AuthlibAuthService.IsSecureServerUrl(trimmed, out var uri) || uri is null)
        {
            throw new AuthlibAuthException("请输入 https 开头的 API 根地址（本机调试可用 http://localhost）");
        }

        var metadata = await _stack.AuthlibAuth.FetchMetadataAsync(trimmed);
        var normalized = AuthlibAuthService.NormalizeUrl(trimmed);
        var resolvedName = string.IsNullOrWhiteSpace(name)
            ? metadata.Name ?? uri.Host
            : name.Trim();

        var entry = _stack.Config.Settings.AuthServers.FirstOrDefault(
            server => string.Equals(server.Url, normalized, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
        {
            entry = new AuthServerEntry { Name = resolvedName, Url = normalized };
            _stack.Config.Settings.AuthServers.Add(entry);
        }
        else
        {
            entry.Name = resolvedName;
        }

        _stack.Config.Save();
        RefreshAuthServers();

        return AuthServers.First(item => string.Equals(
            item.Entry.Url, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private async Task AddServerAsync()
    {
        ServerError = string.Empty;
        var url = NewServerUrl.Trim();

        if (!AuthlibAuthService.IsSecureServerUrl(url, out var uri) || uri is null)
        {
            ServerError = "请输入 https 开头的 API 根地址（本机调试可用 http://localhost）";
            return;
        }

        IsServerBusy = true;

        try
        {
            var metadata = await _stack.AuthlibAuth.FetchMetadataAsync(url).ConfigureAwait(true);
            var name = string.IsNullOrWhiteSpace(NewServerName)
                ? metadata.Name ?? uri.Host
                : NewServerName.Trim();

            var normalized = AuthlibAuthService.NormalizeUrl(url);
            var existing = _stack.Config.Settings.AuthServers.FirstOrDefault(
                server => string.Equals(server.Url, normalized, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                existing.Name = name;
            }
            else
            {
                _stack.Config.Settings.AuthServers.Add(new AuthServerEntry { Name = name, Url = normalized });
            }

            _stack.Config.Save();
            RefreshAuthServers();
            StatusText = $"已添加认证服务器：{name}";
            CloseDialogs();
        }
        catch (AuthlibAuthException ex)
        {
            ServerError = ex.Message;
        }
        catch (Exception ex)
        {
            _stack.Log.Error("添加认证服务器异常", ex);
            ServerError = "添加失败：" + ex.Message;
        }
        finally
        {
            IsServerBusy = false;
        }
    }

    private void RemoveServer(AuthServerItem? server)
    {
        if (server is null)
        {
            return;
        }

        _stack.Config.Settings.AuthServers.RemoveAll(
            entry => string.Equals(entry.Url, server.Entry.Url, StringComparison.OrdinalIgnoreCase));
        _stack.Config.Save();
        RefreshAuthServers();
        StatusText = $"已移除认证服务器：{server.Name}";
    }

    private async Task LoginMicrosoftAsync()
    {
        IsBusy = true;
        StatusText = "正在申请登录码…";
        _loginCts = new CancellationTokenSource();

        try
        {
            var account = await _stack.MicrosoftAuth.LoginWithDeviceCodeAsync(
                new Progress<MsDeviceCodePrompt>(p =>
                {
                    DeviceCodeText = p.UserCode;
                    DeviceCodeLink = p.LinkUri;
                    CopyAndOpenDeviceCodePageAsync(p.UserCode);
                }),
                new Progress<MsAuthProgress>(p =>
                {
                    if (!_msProgressMuted)
                    {
                        StatusText = p.Stage;
                    }
                }),
                _loginCts.Token);

            ApplySignedIn(account);
        }
        catch (MsAuthException ex)
        {
            _stack.Log.Warn($"微软登录失败（{ex.Failure}）", ex);
            StatusText = ex.ToUserMessage();
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消登录。";
        }
        catch (Exception ex)
        {
            _stack.Log.Error("微软登录异常", ex);
            StatusText = "登录失败：" + ex.Message;
        }
        finally
        {
            _msProgressMuted = false;
            DeviceCodeText = string.Empty;
            DeviceCodeLink = string.Empty;
            _loginCts?.Dispose();
            _loginCts = null;
            IsBusy = false;
        }
    }

    private void ApplySignedIn(Account account)
    {
        _stack.Accounts.Upsert(account);
        _stack.Config.Save();
        StatusText = $"已登录微软账号：{account.Name}";
        CloseDialogs();
        Refresh();
        _stack.RaiseChanged();
    }

    private void CopyDeviceCode()
    {
        if (string.IsNullOrWhiteSpace(_deviceCodeText))
        {
            return;
        }

        StatusText = TryCopyDeviceCode(_deviceCodeText!)
            ? "验证码已复制到剪贴板。"
            : "复制失败，请手动选中验证码复制。";
    }

    private async void CopyAndOpenDeviceCodePageAsync(string code)
    {
        _msProgressMuted = true;
        StatusText = TryCopyDeviceCode(code)
            ? "验证码已自动复制，3 秒后打开浏览器登录页…"
            : "自动复制失败，3 秒后打开浏览器登录页，请手动记下验证码…";

        try
        {
            var token = _loginCts?.Token ?? CancellationToken.None;
            try
            {
                await Task.Delay(DeviceCodePageOpenDelay, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested || !HasDeviceCode || DeviceCodeText != code)
            {
                return;
            }

            StatusText = "浏览器已打开登录页，请粘贴验证码并确认授权";
            OpenDeviceCodePage();
        }
        catch (Exception ex)
        {
            // async void 漏出来的异常会直接带崩进程。
            _stack.Log.Warn("准备打开微软登录页失败", ex);
        }
        finally
        {
            _msProgressMuted = false;
        }
    }

    private bool TryCopyDeviceCode(string code)
    {
        try
        {
            Clipboard.SetText(code);
            return true;
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("复制验证码失败", ex);
            return false;
        }
    }

    private void OpenDeviceCodePage()
    {
        var uri = _deviceCodeLink;
        if (string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        // 用无痕窗口，免得不相关的已登录账号干扰设备码授权；浏览器不支持时退回普通打开。
        try
        {
            BrowserUtil.OpenIncognito(
                uri,
                ex => _stack.Log.Warn("无痕窗口打开失败，已改用默认浏览器打开", ex));
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开链接失败：{uri}", ex);
        }
    }

    private void OpenUrl(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        var target = uri.Trim();
        // 主页 / 注册链接来自外部认证服务器，只允许 http(s)，避免本地路径或自定义协议被 ShellExecute 打开。
        if (!Uri.TryCreate(target, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            _stack.Log.Warn($"忽略不安全的链接：{target}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开链接失败：{uri}", ex);
        }
    }

    private void SetDialogFlag(ref bool field, bool value)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        OnPropertyChanged(nameof(IsDialogOpen));
        OnPropertyChanged(nameof(IsOfflineDialogOpen));
        OnPropertyChanged(nameof(IsExternalDialogOpen));
        OnPropertyChanged(nameof(IsMicrosoftDialogOpen));
        OnPropertyChanged(nameof(IsServerDialogOpen));
        OnPropertyChanged(nameof(IsSkinDialogOpen));
    }
}
