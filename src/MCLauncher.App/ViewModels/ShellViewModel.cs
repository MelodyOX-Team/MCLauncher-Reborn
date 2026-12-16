using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;

namespace MCLauncher.App.ViewModels;

public sealed class NavItem
{
    public NavItem(string id, string title, string glyph)
    {
        Id = id;
        Title = title;
        Glyph = glyph;
    }

    public string Id { get; }

    public string Title { get; }

    public string Glyph { get; }

    // 屏幕阅读器和 UI 测试都靠这个取名字。
    public override string ToString() => Title;
}

public sealed class ShellViewModel : ViewModelBase
{
    private readonly Dictionary<string, object> _pageCache = new();
    private readonly Func<string, object> _pageFactory;
    private object? _currentPage;
    private NavItem? _selectedNavItem;
    private string _statusText = "就绪";

    private bool _hasNotice;
    private string _noticeTitle = string.Empty;
    private string _noticeMessage = string.Empty;
    private string? _noticeUrl;
    private Action? _noticeDismiss;

    private bool _hasUpdate;
    private string _updateTitle = string.Empty;
    private string _updateMessage = string.Empty;
    private string? _updateUrl;

    private readonly LauncherUpdater? _updater;
    private readonly Action<string> _openModpack;
    private LauncherUpdate? _updateSource;
    private bool _updateReady;
    private bool _isUpdateDrawerOpen;
    private CancellationTokenSource? _collapseDrawerCts;

    public ShellViewModel(
        IEnumerable<NavItem> navItems,
        Func<string, object> pageFactory,
        object initialPage,
        int initialWidth,
        int initialHeight,
        CrashOverlayViewModel crash,
        SetupViewModel setup,
        DropInstallViewModel drop,
        Action<string> openModpack,
        LauncherUpdater? updater = null)
    {
        _pageFactory = pageFactory;
        NavItems = new ObservableCollection<NavItem>(navItems);
        _currentPage = initialPage;
        _selectedNavItem = NavItems.FirstOrDefault();
        _statusText = _selectedNavItem?.Title ?? "就绪";
        InitialWidth = initialWidth;
        InitialHeight = initialHeight;
        Crash = crash;
        Setup = setup;
        Drop = drop;
        _openModpack = openModpack;
        _updater = updater;

        OpenNoticeCommand = new RelayCommand(() => OpenUrl(_noticeUrl));
        DismissNoticeCommand = new RelayCommand(DismissNotice);
        UpdateActionCommand = new AsyncRelayCommand(RunUpdateAsync, () => _hasUpdate);
        CollapseUpdateDrawerCommand = new RelayCommand(() => IsUpdateDrawerOpen = false);
        OpenUpdateDrawerCommand = new RelayCommand(() => IsUpdateDrawerOpen = true);
    }

    public CrashOverlayViewModel Crash { get; }

    public SetupViewModel Setup { get; }

    public DropInstallViewModel Drop { get; }

    public ObservableCollection<NavItem> NavItems { get; }

    public int InitialWidth { get; }

    public int InitialHeight { get; }

    public object? CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (SetProperty(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(IsHomePage));
            }
        }
    }

    public bool IsHomePage => _currentPage is HomeViewModel;

    public NavItem? SelectedNavItem
    {
        get => _selectedNavItem;
        set
        {
            if (!SetProperty(ref _selectedNavItem, value) || value is null)
            {
                return;
            }

            Navigate(value);
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool HasNotice
    {
        get => _hasNotice;
        private set
        {
            if (SetProperty(ref _hasNotice, value))
            {
                OnPropertyChanged(nameof(HasNoticeUrl));
            }
        }
    }

    public string NoticeTitle
    {
        get => _noticeTitle;
        private set => SetProperty(ref _noticeTitle, value);
    }

    public string NoticeMessage
    {
        get => _noticeMessage;
        private set => SetProperty(ref _noticeMessage, value);
    }

    public bool HasNoticeUrl => _hasNotice && !string.IsNullOrWhiteSpace(_noticeUrl);

    public bool HasUpdate
    {
        get => _hasUpdate;
        private set
        {
            if (SetProperty(ref _hasUpdate, value))
            {
                OnPropertyChanged(nameof(IsUpdateDrawerCollapsed));
            }
        }
    }

    public string UpdateTitle
    {
        get => _updateTitle;
        private set => SetProperty(ref _updateTitle, value);
    }

    public string UpdateMessage
    {
        get => _updateMessage;
        private set => SetProperty(ref _updateMessage, value);
    }

    public bool IsUpdateDrawerOpen
    {
        get => _isUpdateDrawerOpen;
        private set
        {
            if (SetProperty(ref _isUpdateDrawerOpen, value))
            {
                OnPropertyChanged(nameof(IsUpdateDrawerCollapsed));
            }
        }
    }

    public bool IsUpdateDrawerCollapsed => _hasUpdate && !_isUpdateDrawerOpen;

    public ICommand OpenNoticeCommand { get; }

    public ICommand DismissNoticeCommand { get; }

    public ICommand UpdateActionCommand { get; }

    public ICommand CollapseUpdateDrawerCommand { get; }

    public ICommand OpenUpdateDrawerCommand { get; }

    public void ShowNotice(string title, string message, string? url, Action? onDismiss = null)
    {
        NoticeTitle = title;
        NoticeMessage = message;
        _noticeUrl = url;
        _noticeDismiss = onDismiss;
        HasNotice = true;
    }

    public void DismissNotice()
    {
        if (!_hasNotice)
        {
            return;
        }

        HasNotice = false;
        var dismiss = _noticeDismiss;
        _noticeDismiss = null;
        dismiss?.Invoke();
    }

    public async Task HandleDropAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || Drop.IsBusy)
        {
            return;
        }

        List<DroppedFileInfo> files;
        try
        {
            files = await Task.Run(() => paths.Select(DroppedFileClassifier.Classify).ToList());
        }
        catch (Exception ex)
        {
            StatusText = "识别拖入的文件失败：" + ex.Message;
            return;
        }

        if (files.Count == 1 && files[0].Kind == DroppedFileKind.Modpack)
        {
            Drop.Hide();
            _openModpack(files[0].Path);
            return;
        }

        try
        {
            var modpacks = files.Where(file => file.Kind == DroppedFileKind.Modpack).ToList();
            var visible = modpacks.Count == 0
                ? files
                : files.Where(file => file.Kind != DroppedFileKind.Modpack).ToList();

            var note = modpacks.Count > 0
                ? $"整合包一次只能安装一个，请单独拖入「{modpacks[0].FileName}」。"
                : string.Empty;

            if (Drop.IsOpen)
            {
                Drop.AddFiles(visible, note);
            }
            else
            {
                Drop.Show(visible, note);
            }
        }
        catch (Exception ex)
        {
            StatusText = "处理拖入的文件失败：" + ex.Message;
        }
    }

    public void ShowUpdate(
        string title,
        string message,
        string? url,
        LauncherUpdate? source = null)
    {
        UpdateTitle = title;
        UpdateMessage = message;
        _updateUrl = url;
        _updateSource = source;
        HasUpdate = true;
        IsUpdateDrawerOpen = true;

        // 命令是构造时建的，那会儿还没有更新，得手动让按钮重算 CanExecute。
        (UpdateActionCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();

        // 旧计时器不取消，会在新抽屉刚打开时把它提前收起来。
        _collapseDrawerCts?.Cancel();
        _collapseDrawerCts?.Dispose();
        var cts = new CancellationTokenSource();
        _collapseDrawerCts = cts;
        _ = CollapseUpdateDrawerLaterAsync(cts);
    }

    private async Task CollapseUpdateDrawerLaterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_collapseDrawerCts, cts))
            {
                _collapseDrawerCts = null;
            }

            cts.Dispose();
        }

        if (_hasUpdate)
        {
            IsUpdateDrawerOpen = false;
        }
    }

    private async Task RunUpdateAsync()
    {
        if (_updateSource is null)
        {
            return;
        }

        if (_updateReady && _updater is not null)
        {
            try
            {
                _updater.Apply();
            }
            catch (Exception ex)
            {
                // 替换失败：允许再次下载重试，并给出明确指引（AsyncRelayCommand 只会记日志，不会弹窗）。
                _updateReady = false;
                UpdateMessage = $"替换失败：{ex.Message}，可再次点击重试，或到 Release 页面手动下载";
                return;
            }

            try
            {
                LauncherUpdater.Restart();
                Application.Current?.Shutdown();
            }
            catch (Exception ex)
            {
                // 文件已经替换成功，只是自动重启失败；不能再提示「替换失败」。
                _updateReady = false;
                UpdateMessage = $"更新已替换，但自动重启失败：{ex.Message}。请手动重启启动器完成更新。";
            }

            return;
        }

        var asset = _updateSource.ExecutableAsset;
        if (asset is null || _updater is null)
        {
            OpenUrl(_updateUrl);
            return;
        }

        UpdateMessage = "正在下载更新…";
        var progressActive = true;
        var progress = new Progress<DownloadProgress>(p =>
        {
            // 下载失败/取消后不能再被迟到的进度回调覆盖失败提示。
            if (progressActive)
            {
                UpdateMessage = p.Fraction is { } fraction
                    ? $"正在下载更新… {fraction:P0}"
                    : $"正在下载更新… {p.BytesReceived / 1024.0 / 1024.0:0.0} MB";
            }
        });

        string? staged;
        try
        {
            staged = await _updater.DownloadAsync(asset, progress).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            progressActive = false;
            UpdateMessage = "已取消下载，可再次点击重试，或到 Release 页面手动下载";
            return;
        }
        catch (Exception ex)
        {
            // 磁盘空间、写权限或下载器异常都要转成界面提示，不能把文案永久卡在「正在下载更新」。
            progressActive = false;
            UpdateMessage = $"下载失败：{ex.Message}，可再次点击重试，或到 Release 页面手动下载";
            return;
        }

        if (staged is null)
        {
            progressActive = false;
            UpdateMessage = "下载失败，点抽屉可到 Release 页面手动下载";
            return;
        }

        progressActive = false;
        _updateReady = true;
        UpdateMessage = "已下载，再点一次完成替换并重启";
    }

    private static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                       or System.ComponentModel.Win32Exception
                                       or ArgumentException)
        {
            Debug.WriteLine($"打开链接失败：{url}（{ex.Message}）");
        }
    }

    public ICommand NavigateCommand => new RelayCommand<object>(param =>
    {
        if (param is NavItem item)
        {
            SelectedNavItem = item;
        }
    });

    public void NavigateTo(string pageId)
    {
        var item = NavItems.FirstOrDefault(n => n.Id == pageId);
        if (item is not null)
        {
            SelectedNavItem = item;
        }
    }

    public void NavigateToPage(string pageId, string title)
    {
        RefreshBackgroundIfLeavingSettings();

        if (!_pageCache.TryGetValue(pageId, out var page))
        {
            page = _pageFactory(pageId);
            _pageCache[pageId] = page;
        }

        if (_selectedNavItem is not null)
        {
            _selectedNavItem = null;
            OnPropertyChanged(nameof(SelectedNavItem));
        }

        CurrentPage = page;
        StatusText = title;
    }

    private void Navigate(NavItem item)
    {
        RefreshBackgroundIfLeavingSettings();

        if (!_pageCache.TryGetValue(item.Id, out var page))
        {
            page = _pageFactory(item.Id);
            _pageCache[item.Id] = page;
        }

        CurrentPage = page;
        StatusText = item.Title;
    }

    private void RefreshBackgroundIfLeavingSettings()
    {
        if (_currentPage is not SettingsViewModel settings || !settings.IsBackgroundDirty)
        {
            return;
        }

        App.RefreshBackground();
        settings.ClearBackgroundDirty();
        Debug.WriteLine("背景图设置已修改，离开设置页时已立即应用");
    }
}
