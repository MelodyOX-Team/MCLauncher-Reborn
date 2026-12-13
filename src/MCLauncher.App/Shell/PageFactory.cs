using System.Collections.Generic;
using MCLauncher.App.ViewModels;

namespace MCLauncher.App.Shell;

public sealed class PageFactory
{
    public const string HomePageId = "home";
    public const string VersionsPageId = "versions";
    public const string AccountsPageId = "accounts";
    public const string ConnectPageId = "connect";
    public const string LaunchLogPageId = "log";
    public const string SettingsPageId = "settings";

    // 不在顶部导航里，只能从实例列表进入。
    public const string InstanceManagePageId = "instance-manage";

    private readonly LauncherStack _stack;
    private Action<string>? _navigate;
    private Action<string, string>? _pageNavigate;

    private HomeViewModel? _home;
    private SettingsViewModel? _settings;
    private VersionsViewModel? _versions;
    private InstanceManageViewModel? _instanceManage;
    private ConnectViewModel? _connect;
    private AccountsViewModel? _accounts;
    private LaunchLogViewModel? _launchLog;

    public PageFactory(LauncherStack stack, AccountsViewModel? accounts = null)
    {
        _stack = stack;
        _accounts = accounts;
    }

    public static IReadOnlyList<NavItem> NavItems { get; } = new[]
    {
        new NavItem(HomePageId, "首页", "\uE80F"),
        new NavItem(AccountsPageId, "账号", "\uE77B"),
        new NavItem(VersionsPageId, "实例列表", "\uE896"),
        new NavItem(ConnectPageId, "联机", "\uE774"),
        new NavItem(LaunchLogPageId, "启动日志", "\uE9D9"),
        new NavItem(SettingsPageId, "设置", "\uE713"),
    };

    public void AttachNavigator(Action<string> navigate) => _navigate = navigate;

    public void AttachPageNavigator(Action<string, string> navigate) => _pageNavigate = navigate;

    public void Navigate(string pageId) => _navigate?.Invoke(pageId);

    public object Create(string pageId) => pageId switch
    {
        VersionsPageId => Versions,
        AccountsPageId => Accounts,
        ConnectPageId => Connect,
        LaunchLogPageId => LaunchLog,
        SettingsPageId => Settings,
        InstanceManagePageId => InstanceManage,
        _ => Home,
    };

    public void OpenInstanceSettings(string? versionId)
    {
        if (string.IsNullOrWhiteSpace(versionId))
        {
            Navigate(VersionsPageId);
            return;
        }

        InstanceManage.ShowSettings(versionId);
        _pageNavigate?.Invoke(InstanceManagePageId, $"实例管理 · {versionId}");
    }

    public void OpenGlobalSettings() => Navigate(SettingsPageId);

    public void LaunchFromVersions(string versionId)
    {
        var home = Home;
        Navigate(HomePageId);
        home.SelectAndLaunch(versionId);
    }

    public void LaunchWithServer(string versionId, string host, int port)
    {
        var home = Home;
        Navigate(HomePageId);
        home.SelectAndLaunchServer(versionId, host, port);
    }

    public void OpenInstallNewGame()
    {
        var versions = Versions;
        Navigate(VersionsPageId);
        versions.OpenInstallCommand.Execute(null);
    }

    public void OpenInstanceManage(string versionId)
    {
        InstanceManage.Show(versionId);
        _pageNavigate?.Invoke(InstanceManagePageId, $"实例管理 · {versionId}");
    }

    public void OpenModpackFromDrop(string archivePath)
    {
        var versions = Versions;
        Navigate(VersionsPageId);
        _ = versions.OpenDroppedModpackAsync(archivePath);
    }

    private HomeViewModel Home =>
        _home ??= new HomeViewModel(
            _stack, OpenInstanceSettings, () => Navigate(AccountsPageId), OpenInstallNewGame);

    private SettingsViewModel Settings => _settings ??= new SettingsViewModel(_stack);

    private ConnectViewModel Connect => _connect ??= new ConnectViewModel(_stack, LaunchWithServer);

    // 账号和启动日志页面会订阅事件，缓存实例保证订阅只建立一次。
    private AccountsViewModel Accounts => _accounts ??= new AccountsViewModel(_stack);

    private LaunchLogViewModel LaunchLog => _launchLog ??= new LaunchLogViewModel(_stack);

    private VersionsViewModel Versions => _versions ??= new VersionsViewModel(
        _stack, OpenGlobalSettings, OpenInstanceSettings, LaunchFromVersions, OpenInstanceManage);

    private InstanceManageViewModel InstanceManage
    {
        get
        {
            if (_instanceManage is null)
            {
                _instanceManage = new InstanceManageViewModel(
                    _stack, () => Navigate(VersionsPageId), LaunchWithServer);
                _instanceManage.InstanceRenamed += id =>
                    _pageNavigate?.Invoke(InstanceManagePageId, $"实例管理 · {id}");
            }

            return _instanceManage;
        }
    }
}
