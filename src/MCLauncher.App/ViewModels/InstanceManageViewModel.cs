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

namespace MCLauncher.App.ViewModels;

public sealed class ManageTabItem
{
    public ResourceKind? Kind { get; init; }

    public required string Label { get; init; }

    public required string ShortName { get; init; }

    public required string Glyph { get; init; }

    public bool IsServer => Kind is null;
}

public sealed class ModEnvironmentOption
{
    public required string Label { get; init; }

    public ResourceEnvironment? Environment { get; init; }
}

// 本地列表分类筛选项：来源 + 资源站的分类值
public sealed class LocalCategoryFilterOption : ViewModelBase
{
    private readonly Action _onChanged;
    private bool _isSelected;

    public LocalCategoryFilterOption(
        string label,
        string category,
        ResourceSource source,
        Action onChanged)
    {
        Label = label;
        Category = category;
        Source = source;
        _onChanged = onChanged;
    }

    public string Label { get; }

    public string Category { get; }

    public ResourceSource Source { get; }

    public string ToolTipText => Source == ResourceSource.Modrinth
        ? "Modrinth · " + Category
        : "CurseForge · " + Category;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onChanged();
            }
        }
    }
}

public sealed class ResourceRowItem : ViewModelBase
{
    public required LocalResource Resource { get; init; }

    public required InstanceManageViewModel Owner { get; init; }

    public ResourceKind Kind => Resource.Kind;

    public string Title => Resource.Title;

    public string FileName => Resource.FileName;

    public string? VersionText => Resource.Version ?? Resource.GameVersion;

    public bool HasVersion => !string.IsNullOrWhiteSpace(VersionText);

    public string? LoaderText => Resource.Loader;

    public bool HasLoader => !string.IsNullOrWhiteSpace(LoaderText);

    public string? EnvironmentText => Kind == ResourceKind.Mod
        ? Resource.Environment switch
        {
            ResourceEnvironment.Client => "客户端",
            ResourceEnvironment.Server => "服务端",
            ResourceEnvironment.Both => "双端",
            _ => null,
        }
        : null;

    public bool HasEnvironmentTag => EnvironmentText is not null;

    private bool? _enabledOverride;

    // 复选框双向绑定：点击时先写入本地状态，命令失败后再调用 SyncEnabled 恢复为资源真实状态。
    public bool IsEnabled
    {
        get => _enabledOverride ?? Resource.Enabled;
        set
        {
            if (_enabledOverride == value)
            {
                return;
            }

            _enabledOverride = value;
            OnPropertyChanged();
        }
    }

    public void SyncEnabled()
    {
        _enabledOverride = null;
        OnPropertyChanged(nameof(IsEnabled));
    }

    public bool CanToggle =>
        Kind is ResourceKind.Mod or ResourceKind.ResourcePack or ResourceKind.ShaderPack;

    public bool IsWorld => Kind == ResourceKind.World;

    public string Subtitle => Kind == ResourceKind.World
        ? $"{Resource.SizeText} · {Resource.ModifyText}"
        : $"{FileName} · {Resource.SizeText}";

    public string ToolTipText => string.IsNullOrWhiteSpace(Resource.Description)
        ? Resource.FilePath
        : $"{Resource.Description}{Environment.NewLine}{Resource.FilePath}";

    private ImageSource? _icon;
    private bool _iconLoaded;

    public ImageSource? Icon
    {
        get
        {
            if (!_iconLoaded)
            {
                _iconLoaded = true;
                _icon = DecodeIcon(Resource.IconBytes);
            }

            return _icon;
        }
    }

    public bool HasIcon => Icon is not null;

    private ResourceFile? _updateFile;
    private string? _updateVersionText;

    public ResourceFile? UpdateFile => _updateFile;

    public bool UpdateAvailable => _updateFile is not null;

    public string? UpdateVersionText => _updateVersionText;

    public bool HasUpdateVersion => !string.IsNullOrWhiteSpace(UpdateVersionText);

    public void SetUpdate(ResourceUpdateInfo? update)
    {
        _updateFile = update?.File;
        _updateVersionText = update?.LatestVersionText;

        OnPropertyChanged(nameof(UpdateFile));
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(UpdateVersionText));
        OnPropertyChanged(nameof(HasUpdateVersion));
    }

    public string IconGlyph => Kind switch
    {
        ResourceKind.Mod => "\uE7B8",
        ResourceKind.ResourcePack => "\uE8B9",
        ResourceKind.ShaderPack => "\uE706",
        ResourceKind.World => "\uE909",
        ResourceKind.Schematic => "\uE7C3",
        _ => "\uE7C3",
    };

    public bool Matches(string filter) =>
        string.IsNullOrWhiteSpace(filter)
        || Title.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || FileName.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || (Resource.Version?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

    private static ImageSource? DecodeIcon(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or IOException)
        {
            return null;
        }
    }
}

public sealed class ResourceUpdateItem : ViewModelBase
{
    private readonly Action _onSelectionChanged;
    private bool _isSelected = true;

    public ResourceUpdateItem(ResourceUpdateInfo update, Action onSelectionChanged)
    {
        Update = update;
        _onSelectionChanged = onSelectionChanged;
    }

    public ResourceUpdateInfo Update { get; }

    public string Title => Update.Resource.Title;

    public string VersionText =>
        $"{Update.CurrentVersionText ?? "当前版本未知"} → {Update.LatestVersionText}";

    public string SourceText => Update.Source == ResourceSource.Modrinth ? "Modrinth" : "CurseForge";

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

public sealed class InstanceManageViewModel : ViewModelBase
{
    private readonly LauncherStack _stack;
    private readonly Action _back;

    private readonly AsyncRelayCommand _refreshCommand;
    private readonly AsyncRelayCommand _addCommand;
    private readonly AsyncRelayCommand _checkUpdatesCommand;
    private readonly AsyncRelayCommand _applyUpdatesCommand;

    private sealed class CachedModMetadata
    {
        public DateTimeOffset ModifiedAt { get; init; }

        public long SizeBytes { get; init; }

        public LocalResourceMetadata? Value { get; init; }
    }

    private InstalledVersionInfo? _instance;
    private string _instanceId = string.Empty;
    private string _instanceDisplay = string.Empty;
    private string _instanceDirectory = string.Empty;
    private bool _isolated;

    private ManageTabItem? _selectedTab;
    private bool _isSettingsMode;
    private bool _isEngineMode;
    private bool _isServerMode;
    private IReadOnlyList<LocalResource> _allResources = Array.Empty<LocalResource>();
    private readonly DownloadFileRows _downloadRows = new();
    private string _searchText = string.Empty;
    private ModEnvironmentOption? _selectedEnvironmentFilter;
    private readonly Dictionary<string, CachedModMetadata> _modMetadata =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _metadataCts;
    private bool _isFilterPopupOpen;
    private bool _isCategoryLoading;
    private bool _categoryLookupFailed;
    private string _categoryStatusText = string.Empty;
    private bool _suppressFilterApply;
    private string _statusText = string.Empty;
    private string _downloadSpeedText = string.Empty;
    // 忙碌状态按操作持有者计数：扫描、导入、删除、更新等重叠时不会互相提前解除忙碌保护。
    private readonly HashSet<object> _busyOwners = new();
    private bool _isDownloading;
    private bool _isCheckingUpdates;
    private bool _isUpdateDialogOpen;
    private bool _isApplyingUpdates;
    private bool _hasUpdateCheckResult;
    private bool _hasUpdateResult;
    private bool _updateResultFailed;
    private string _updateDialogStatus = string.Empty;
    private string _updateResultText = string.Empty;
    private double _updateProgress;
    private string _updateSpeedText = string.Empty;
    private readonly ObservableCollection<ResourceUpdateItem> _updateItems = new();
    private int _instanceGeneration;
    private int _scanVersion;
    private int _updateCheckVersion;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _applyUpdatesCts;
    private CancellationTokenSource? _resourceUpdateCts;
    private IReadOnlyDictionary<string, ResourceUpdateInfo> _updatesByPath =
        new Dictionary<string, ResourceUpdateInfo>(StringComparer.OrdinalIgnoreCase);

    private bool _isDetailOpen;
    private string _detailTitle = string.Empty;
    private string _detailSubtitle = string.Empty;
    private string _detailText = string.Empty;
    private string _detailPath = string.Empty;

    public InstanceManageViewModel(
        LauncherStack stack,
        Action back,
        Action<string, string, int> joinServer)
    {
        _stack = stack;
        _back = back;

        Settings = new InstanceSettingsViewModel(stack);
        Settings.Saved += (_, _) => OnInstanceSaved();

        Engine = new EngineManagementViewModel(stack);

        Servers = new ServerManagementViewModel(stack, joinServer);

        Download = new ResourceDownloadViewModel(stack);
        Download.ResourceDownloaded += OnResourceDownloaded;

        Tabs.Add(new ManageTabItem
        {
            Kind = ResourceKind.Mod, Label = "模组管理", ShortName = "模组", Glyph = "\uE7B8",
        });
        Tabs.Add(new ManageTabItem
        {
            Kind = ResourceKind.ResourcePack, Label = "资源包管理", ShortName = "资源包", Glyph = "\uE8B9",
        });
        Tabs.Add(new ManageTabItem
        {
            Kind = ResourceKind.ShaderPack, Label = "光影包管理", ShortName = "光影包", Glyph = "\uE706",
        });
        Tabs.Add(new ManageTabItem
        {
            Kind = ResourceKind.World, Label = "世界管理", ShortName = "世界", Glyph = "\uE909",
        });
        Tabs.Add(new ManageTabItem
        {
            Kind = ResourceKind.Schematic, Label = "原理图管理", ShortName = "原理图", Glyph = "\uE7C3",
        });
        Tabs.Add(new ManageTabItem
        {
            Label = "服务器管理", ShortName = "服务器", Glyph = "\uE774",
        });

        EnvironmentFilters.Add(new ModEnvironmentOption { Label = "全部" });
        EnvironmentFilters.Add(new ModEnvironmentOption
        {
            Label = "仅客户端", Environment = ResourceEnvironment.Client,
        });
        EnvironmentFilters.Add(new ModEnvironmentOption
        {
            Label = "仅服务端", Environment = ResourceEnvironment.Server,
        });
        EnvironmentFilters.Add(new ModEnvironmentOption
        {
            Label = "客户端和服务端", Environment = ResourceEnvironment.Both,
        });
        _selectedEnvironmentFilter = EnvironmentFilters[0];

        _selectedTab = Tabs[0];

        _refreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy && _instanceId.Length > 0);
        RefreshCommand = _refreshCommand;
        _addCommand = new AsyncRelayCommand(AddAsync, () => !IsBusy && _instanceId.Length > 0);
        AddCommand = _addCommand;
        _checkUpdatesCommand = new AsyncRelayCommand(
            CheckUpdatesAsync,
            () => !IsBusy && !IsCheckingUpdates && !IsApplyingUpdates && SupportsUpdate);
        CheckUpdatesCommand = _checkUpdatesCommand;

        _applyUpdatesCommand = new AsyncRelayCommand(ApplyUpdatesAsync, () => CanApplyUpdates);
        ApplyUpdatesCommand = _applyUpdatesCommand;
        CloseUpdateDialogCommand = new RelayCommand(CloseUpdateDialog);

        OpenFolderCommand = new RelayCommand(OpenFolder);
        DeleteCommand = new AsyncRelayCommand<ResourceRowItem>(DeleteResourceAsync, _ => !IsBusy);
        ToggleEnabledCommand = new RelayCommand<ResourceRowItem>(ToggleEnabled);
        InfoCommand = new RelayCommand<ResourceRowItem>(ShowInfo);
        BackupCommand = new AsyncRelayCommand<ResourceRowItem>(BackupWorldAsync, _ => !IsBusy);
        UpdateResourceCommand = new RelayCommand<ResourceRowItem>(row => _ = UpdateResourceAsync(row));
        OpenDetailFolderCommand = new RelayCommand(OpenDetailFolder);
        CloseDetailCommand = new RelayCommand(() => IsDetailOpen = false);
        BackCommand = new RelayCommand(_back);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        OpenEngineCommand = new RelayCommand(OpenEngine);
        OpenDownloadCommand = new RelayCommand(OpenDownload, () => SupportsDownload);
        ToggleFilterPopupCommand = new RelayCommand(() => IsFilterPopupOpen = !IsFilterPopupOpen);
        ClearFiltersCommand = new RelayCommand(ClearFilters);

        _stack.Changed += (_, _) =>
        {
            if (_instanceId.Length > 0)
            {
                UiThread.Post(() => _ = RefreshAsync());
            }
        };
    }

    public ObservableCollection<ManageTabItem> Tabs { get; } = new();

    public InstanceSettingsViewModel Settings { get; }

    public EngineManagementViewModel Engine { get; }

    public ServerManagementViewModel Servers { get; }

    public ResourceDownloadViewModel Download { get; }

    public ObservableCollection<ModEnvironmentOption> EnvironmentFilters { get; } = new();

    public ObservableCollection<LocalCategoryFilterOption> ModrinthCategoryFilters { get; } = new();

    public ObservableCollection<LocalCategoryFilterOption> CurseForgeCategoryFilters { get; } = new();

    public bool HasModrinthCategoryFilters => ModrinthCategoryFilters.Count > 0;

    public bool HasCurseForgeCategoryFilters => CurseForgeCategoryFilters.Count > 0;

    public bool IsFilterPopupOpen
    {
        get => _isFilterPopupOpen;
        set => SetProperty(ref _isFilterPopupOpen, value);
    }

    public bool IsCategoryLoading
    {
        get => _isCategoryLoading;
        private set => SetProperty(ref _isCategoryLoading, value);
    }

    public string CategoryStatusText
    {
        get => _categoryStatusText;
        private set => SetProperty(ref _categoryStatusText, value);
    }

    public string FilterButtonText => ActiveFilterCount == 0
        ? "筛选"
        : $"筛选 ({ActiveFilterCount})";

    public ICommand ToggleFilterPopupCommand { get; }

    public ICommand ClearFiltersCommand { get; }

    private int ActiveFilterCount =>
        ModrinthCategoryFilters.Count(option => option.IsSelected)
        + CurseForgeCategoryFilters.Count(option => option.IsSelected)
        + (SelectedEnvironmentFilter?.Environment is not null ? 1 : 0);

    public bool IsModTab => _selectedTab?.Kind == ResourceKind.Mod;

    public bool SupportsDownload =>
        _selectedTab?.Kind is ResourceKind kind && CurseForgeService.SupportsDownload(kind);

    public bool SupportsUpdate =>
        _selectedTab?.Kind is ResourceKind kind && CurseForgeService.SupportsUpdate(kind);

    public ManageTabItem? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!SetProperty(ref _selectedTab, value))
            {
                return;
            }

            OnPropertyChanged(nameof(AddButtonText));
            OnPropertyChanged(nameof(EmptyHint));
            OnPropertyChanged(nameof(IsModTab));
            OnPropertyChanged(nameof(UpdateDialogSubtitle));
            IsFilterPopupOpen = false;

            if (!IsCheckingUpdates && !IsApplyingUpdates)
            {
                IsUpdateDialogOpen = false;
            }

            if (value is null)
            {
                return;
            }

            IsSettingsMode = false;
            IsEngineMode = false;
            OnTabCapabilitiesChanged();

            if (value.IsServer)
            {
                IsServerMode = true;
                Servers.Show(_instanceId, _instanceDirectory);
                return;
            }

            IsServerMode = false;
            _ = RefreshAsync();
        }
    }

    public bool IsSettingsMode
    {
        get => _isSettingsMode;
        private set => SetProperty(ref _isSettingsMode, value);
    }

    public bool IsEngineMode
    {
        get => _isEngineMode;
        private set => SetProperty(ref _isEngineMode, value);
    }

    public bool IsServerMode
    {
        get => _isServerMode;
        private set => SetProperty(ref _isServerMode, value);
    }

    public string InstanceDisplay
    {
        get => _instanceDisplay;
        private set => SetProperty(ref _instanceDisplay, value);
    }

    public string InstanceSubtitle
    {
        get => _instanceId.Length == 0
            ? string.Empty
            : $"{_instanceId} · {(_isolated ? "版本隔离" : "共享游戏目录")}";
    }

    public string InstanceDirectory
    {
        get => _instanceDirectory;
        private set => SetProperty(ref _instanceDirectory, value);
    }

    public ObservableCollection<ResourceRowItem> Items { get; } = new();

    public bool HasItems => Items.Count > 0;

    public bool ShowEmptyHint => Items.Count == 0;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyFilter();
            }
        }
    }

    public ModEnvironmentOption? SelectedEnvironmentFilter
    {
        get => _selectedEnvironmentFilter;
        set
        {
            if (!SetProperty(ref _selectedEnvironmentFilter, value) || _suppressFilterApply)
            {
                return;
            }

            RefreshFilterState();
            ApplyFilter();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public ObservableCollection<InstallFileItem> DownloadFiles => _downloadRows.Items;

    public bool IsDownloading
    {
        get => _isDownloading;
        private set => SetProperty(ref _isDownloading, value);
    }

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => SetProperty(ref _downloadSpeedText, value);
    }

    public bool IsBusy => _busyOwners.Count > 0;

    private void EnterBusy(object owner)
    {
        if (_busyOwners.Add(owner) && _busyOwners.Count == 1)
        {
            OnPropertyChanged(nameof(IsBusy));
            RaiseBusyCommands();
        }
    }

    private void ExitBusy(object owner)
    {
        if (_busyOwners.Remove(owner) && _busyOwners.Count == 0)
        {
            OnPropertyChanged(nameof(IsBusy));
            RaiseBusyCommands();
        }
    }

    private void ResetBusy()
    {
        if (_busyOwners.Count == 0)
        {
            return;
        }

        _busyOwners.Clear();
        OnPropertyChanged(nameof(IsBusy));
        RaiseBusyCommands();
    }

    private void RaiseBusyCommands()
    {
        _refreshCommand.RaiseCanExecuteChanged();
        _addCommand.RaiseCanExecuteChanged();
        _checkUpdatesCommand.RaiseCanExecuteChanged();
        _applyUpdatesCommand.RaiseCanExecuteChanged();
    }

    public bool IsCheckingUpdates
    {
        get => _isCheckingUpdates;
        private set
        {
            if (SetProperty(ref _isCheckingUpdates, value))
            {
                RefreshUpdateState();
            }
        }
    }

    public bool IsUpdateDialogOpen
    {
        get => _isUpdateDialogOpen;
        private set => SetProperty(ref _isUpdateDialogOpen, value);
    }

    public string UpdateDialogSubtitle =>
        $"{InstanceDisplay} · {SelectedTab?.ShortName ?? "资源"}";

    public string UpdateDialogStatus
    {
        get => _updateDialogStatus;
        private set => SetProperty(ref _updateDialogStatus, value);
    }

    public bool HasUpdateCheckResult
    {
        get => _hasUpdateCheckResult;
        private set => SetProperty(ref _hasUpdateCheckResult, value);
    }

    public ObservableCollection<ResourceUpdateItem> UpdateItems => _updateItems;

    public bool IsApplyingUpdates
    {
        get => _isApplyingUpdates;
        private set
        {
            if (SetProperty(ref _isApplyingUpdates, value))
            {
                RefreshUpdateState();
            }
        }
    }

    public bool IsUpdateBusy => IsCheckingUpdates || IsApplyingUpdates;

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

    public string UpdateResultText
    {
        get => _updateResultText;
        private set => SetProperty(ref _updateResultText, value);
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

    public bool CanApplyUpdates =>
        !IsBusy && !IsApplyingUpdates && !IsCheckingUpdates && _updateItems.Any(item => item.IsSelected);

    private void RefreshUpdateState()
    {
        OnPropertyChanged(nameof(CanApplyUpdates));
        OnPropertyChanged(nameof(IsUpdateBusy));
        _applyUpdatesCommand.RaiseCanExecuteChanged();
        _checkUpdatesCommand.RaiseCanExecuteChanged();
    }

    public string AddButtonText => SelectedTab?.Kind switch
    {
        ResourceKind.Mod => "添加模组",
        ResourceKind.ResourcePack => "添加资源包",
        ResourceKind.ShaderPack => "添加光影包",
        ResourceKind.World => "导入世界",
        ResourceKind.Schematic => "添加原理图",
        _ => "添加",
    };

    public string EmptyHint
    {
        get
        {
            if (_allResources.Count > 0 && Items.Count == 0)
            {
                return $"没有匹配的{SelectedTab?.ShortName ?? "资源"}，试试换个关键词或筛选条件。";
            }

            return SelectedTab?.Kind switch
            {
                ResourceKind.Mod => "还没有模组。点「添加模组」导入 .jar，或安装整合包。",
                ResourceKind.ResourcePack => "还没有资源包。点「添加资源包」导入 .zip。",
                ResourceKind.ShaderPack => "还没有光影包。点「添加光影包」导入 .zip。",
                ResourceKind.World => "还没有存档。进入游戏创建世界，或点「导入世界」选择存档文件夹。",
                ResourceKind.Schematic => "还没有原理图。支持 .litematic / .schematic / .schem / .nbt。",
                _ => "这里还是空的。",
            };
        }
    }

    public ICommand RefreshCommand { get; }

    public ICommand AddCommand { get; }

    public ICommand OpenFolderCommand { get; }

    public ICommand DeleteCommand { get; }

    public ICommand ToggleEnabledCommand { get; }

    public ICommand InfoCommand { get; }

    public ICommand BackupCommand { get; }

    public ICommand UpdateResourceCommand { get; }

    public ICommand OpenDetailFolderCommand { get; }

    public ICommand CloseDetailCommand { get; }

    public ICommand BackCommand { get; }

    public ICommand OpenSettingsCommand { get; }

    public ICommand OpenEngineCommand { get; }

    public ICommand OpenDownloadCommand { get; }

    public ICommand CheckUpdatesCommand { get; }

    public ICommand ApplyUpdatesCommand { get; }

    public ICommand CloseUpdateDialogCommand { get; }

    public void Show(string versionId)
    {
        var changed = !string.Equals(_instanceId, versionId, StringComparison.OrdinalIgnoreCase);

        // 旧实例的检查一律作废：递增代号让在途请求回包后自行丢弃，并复位忙碌标记，
        // 否则新实例的检查会被旧的「正在检查」挡住。
        CancelUpdateCheck();

        _instanceId = versionId;
        _isolated = _stack.IsIsolated(versionId);
        _instanceDirectory = _stack.GetInstanceDirectory(versionId, _isolated);
        _instance = _stack.GetInstalledVersions()
            .FirstOrDefault(version => string.Equals(version.Id, versionId, StringComparison.OrdinalIgnoreCase));

        InstanceDisplay = _instance?.Display ?? versionId;
        OnPropertyChanged(nameof(InstanceSubtitle));
        OnPropertyChanged(nameof(InstanceDirectory));
        OnPropertyChanged(nameof(UpdateDialogSubtitle));

        if (changed)
        {
            // 取消在途更新与扫描：旧任务只持有启动时的快照实例，先断开引用，让旧任务的回调与 finally
            // 因引用或代号不匹配而全部忽略，由旧任务自己释放 CTS。
            ResetInstanceScopedState();

            StatusText = "正在扫描…";
            Download.Close();
            SearchText = string.Empty;
            _selectedTab = Tabs[0];
            OnPropertyChanged(nameof(SelectedTab));
        }
        else if (_selectedTab is null)
        {
            _selectedTab = Tabs[0];
            OnPropertyChanged(nameof(SelectedTab));
        }

        OnPropertyChanged(nameof(AddButtonText));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(IsModTab));
        OnTabCapabilitiesChanged();

        IsSettingsMode = false;
        IsEngineMode = false;
        IsDetailOpen = false;

        if (_selectedTab is { IsServer: true })
        {
            IsServerMode = true;
            Servers.Show(_instanceId, _instanceDirectory);
        }
        else
        {
            IsServerMode = false;
            _ = RefreshAsync();
        }
    }

    public void ShowSettings(string versionId)
    {
        Show(versionId);
        OpenSettings();
    }

    private void CancelUpdateCheck()
    {
        _updateCheckVersion++;
        CancelQuietly(_updateCheckCts);
        _updateCheckCts = null;
        IsCheckingUpdates = false;
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 旧任务已经自行释放该 CTS，忽略即可。
        }
    }

    private bool IsCurrentInstance(string instanceId, int generation) =>
        generation == _instanceGeneration
        && string.Equals(_instanceId, instanceId, StringComparison.OrdinalIgnoreCase);

    // 切换实例或实例目录变化时，清掉所有属于旧实例的任务引用、筛选条件与缓存。
    private void ResetInstanceScopedState()
    {
        _instanceGeneration++;
        _scanVersion++;
        CancelUpdateCheck();

        CancelQuietly(_applyUpdatesCts);
        _applyUpdatesCts = null;
        CancelQuietly(_resourceUpdateCts);
        _resourceUpdateCts = null;
        CancelQuietly(_metadataCts);
        _metadataCts = null;

        // 立即复位共享的忙碌、下载与分类状态，避免旧任务收尾时污染新实例。
        ResetBusy();
        IsApplyingUpdates = false;
        IsDownloading = false;
        UpdateSpeedText = string.Empty;
        DownloadSpeedText = string.Empty;
        _downloadRows.Clear();
        IsCategoryLoading = false;
        _categoryLookupFailed = false;
        CategoryStatusText = string.Empty;
        _modMetadata.Clear();
        ResetResourceFilters();

        // 立即清空上一个实例的行：扫描完成前用户点不到旧路径，避免误删旧实例的数据。
        _allResources = Array.Empty<LocalResource>();
        Items.Clear();
        OnPropertyChanged(nameof(HasItems));

        ResetUpdateDialogState();
        IsUpdateDialogOpen = false;
        _updatesByPath = new Dictionary<string, ResourceUpdateInfo>(StringComparer.OrdinalIgnoreCase);
    }

    private void ResetResourceFilters()
    {
        _suppressFilterApply = true;
        try
        {
            SelectedEnvironmentFilter = EnvironmentFilters[0];
        }
        finally
        {
            _suppressFilterApply = false;
        }

        ModrinthCategoryFilters.Clear();
        CurseForgeCategoryFilters.Clear();
        OnPropertyChanged(nameof(HasModrinthCategoryFilters));
        OnPropertyChanged(nameof(HasCurseForgeCategoryFilters));
        RefreshFilterState();
    }

    private void OpenSettings()
    {
        if (_instanceId.Length == 0)
        {
            return;
        }

        Settings.Show(_instanceId);
        SelectedTab = null;
        IsEngineMode = false;
        IsServerMode = false;
        IsSettingsMode = true;
    }

    private void OpenEngine()
    {
        if (_instanceId.Length == 0)
        {
            return;
        }

        Engine.Show(_instanceId);
        SelectedTab = null;
        IsServerMode = false;
        IsSettingsMode = false;
        IsEngineMode = true;
    }

    public event Action<string>? InstanceRenamed;

    private void OnInstanceSaved()
    {
        // 实例设置里可能改了实例名，目录 id 会跟着变。
        var currentId = Settings.InstanceId;
        if (currentId.Length == 0)
        {
            return;
        }

        var previousDirectory = _instanceDirectory;
        var renamed = !string.Equals(_instanceId, currentId, StringComparison.OrdinalIgnoreCase);
        _instanceId = currentId;
        _isolated = _stack.IsIsolated(_instanceId);
        _instanceDirectory = _stack.GetInstanceDirectory(_instanceId, _isolated);
        _instance = _stack.GetInstalledVersions()
            .FirstOrDefault(version => string.Equals(version.Id, _instanceId, StringComparison.OrdinalIgnoreCase));

        InstanceDisplay = _instance?.Display ?? _instanceId;
        OnPropertyChanged(nameof(InstanceSubtitle));
        OnPropertyChanged(nameof(InstanceDirectory));
        OnPropertyChanged(nameof(UpdateDialogSubtitle));

        // 改名或切换版本隔离都会换掉实例目录，旧目录的筛选缓存与在途任务不能带到新目录。
        if (renamed || !string.Equals(previousDirectory, _instanceDirectory, StringComparison.OrdinalIgnoreCase))
        {
            ResetInstanceScopedState();
        }

        if (_selectedTab is { IsServer: true })
        {
            Servers.Show(_instanceId, _instanceDirectory);
        }
        else if (SelectedTab is not null)
        {
            _ = RefreshAsync();
        }

        if (renamed)
        {
            InstanceRenamed?.Invoke(_instanceId);
        }
    }

    private async Task RefreshAsync()
    {
        var tab = SelectedTab;
        if (_instanceId.Length == 0 || tab is null || tab.Kind is not ResourceKind kind)
        {
            return;
        }

        var scan = ++_scanVersion;
        // 快照目录：后台扫描期间切换实例也只认启动时的目录，结果由 scan 代号判断是否还属于当前页。
        var instanceDirectory = _instanceDirectory;
        var directory = ResourceRepository.GetDirectory(instanceDirectory, kind);

        var busyOwner = new object();
        EnterBusy(busyOwner);
        StatusText = $"正在扫描{tab.ShortName}…";

        try
        {
            var resources = await Task.Run(() => _stack.Resources.Scan(instanceDirectory, kind));

            if (scan != _scanVersion)
            {
                return;
            }

            _allResources = resources;
            ApplyFilter();

            var disabled = resources.Count(resource => !resource.Enabled);
            StatusText = disabled > 0
                ? $"共 {resources.Count} 个{tab.ShortName}，其中 {disabled} 个已禁用。"
                : $"共 {resources.Count} 个{tab.ShortName}。";

            if (kind == ResourceKind.Mod)
            {
                _ = LoadLocalCategoriesAsync(resources, scan);
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"扫描实例资源失败：{directory}", ex);
            if (scan != _scanVersion)
            {
                return;
            }

            _allResources = Array.Empty<LocalResource>();
            ApplyFilter();
            StatusText = "扫描失败：" + ex.Message;
        }
        finally
        {
            ExitBusy(busyOwner);
        }
    }

    private void ApplyFilter()
    {
        var filter = SearchText.Trim();
        var environment = IsModTab ? SelectedEnvironmentFilter?.Environment : null;
        var categoryFilterActive = IsModTab
            && (ModrinthCategoryFilters.Any(option => option.IsSelected)
                || CurseForgeCategoryFilters.Any(option => option.IsSelected));
        var selectedModrinth = ModrinthCategoryFilters
            .Where(option => option.IsSelected)
            .Select(option => option.Category)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedCurseForge = CurseForgeCategoryFilters
            .Where(option => option.IsSelected)
            .Select(option => option.Category)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Items.Clear();
        foreach (var resource in _allResources)
        {
            if (environment is not null && resource.Environment != environment)
            {
                continue;
            }

            if (categoryFilterActive
                && !MatchesCategoryFilter(resource, selectedModrinth, selectedCurseForge))
            {
                continue;
            }

            var row = new ResourceRowItem { Resource = resource, Owner = this };
            if (!row.Matches(filter))
            {
                continue;
            }

            if (_updatesByPath.TryGetValue(resource.FilePath, out var update))
            {
                row.SetUpdate(update);
            }

            Items.Add(row);
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowEmptyHint));
        OnPropertyChanged(nameof(EmptyHint));
    }

    private bool MatchesCategoryFilter(
        LocalResource resource,
        HashSet<string> modrinthCategories,
        HashSet<string> curseForgeCategories)
    {
        if (!_modMetadata.TryGetValue(resource.FilePath, out var cached) || cached.Value is null)
        {
            return false;
        }

        var metadata = cached.Value;
        return metadata.Source == ResourceSource.Modrinth
            ? metadata.Categories.Any(modrinthCategories.Contains)
            : metadata.Categories.Any(curseForgeCategories.Contains);
    }

    private void OnCategoryFilterChanged()
    {
        if (_suppressFilterApply)
        {
            return;
        }

        RefreshFilterState();
        ApplyFilter();
    }

    private void ClearFilters()
    {
        _suppressFilterApply = true;
        try
        {
            foreach (var option in ModrinthCategoryFilters)
            {
                option.IsSelected = false;
            }

            foreach (var option in CurseForgeCategoryFilters)
            {
                option.IsSelected = false;
            }

            SelectedEnvironmentFilter = EnvironmentFilters[0];
        }
        finally
        {
            _suppressFilterApply = false;
        }

        RefreshFilterState();
        ApplyFilter();
    }

    private void RefreshFilterState()
    {
        OnPropertyChanged(nameof(FilterButtonText));
    }

    private async Task LoadLocalCategoriesAsync(IReadOnlyList<LocalResource> resources, int scan)
    {
        if (!IsModTab || scan != _scanVersion)
        {
            return;
        }

        var mods = resources.Where(resource => resource.Kind == ResourceKind.Mod).ToList();
        var currentPaths = new HashSet<string>(mods.Select(mod => mod.FilePath), StringComparer.OrdinalIgnoreCase);

        foreach (var path in _modMetadata.Keys.Where(path => !currentPaths.Contains(path)).ToList())
        {
            _modMetadata.Remove(path);
        }

        var unknown = mods
            .Where(mod => !_modMetadata.TryGetValue(mod.FilePath, out var cached)
                          || cached.ModifiedAt != mod.ModifiedAt
                          || cached.SizeBytes != mod.SizeBytes)
            .ToList();

        if (unknown.Count == 0)
        {
            UpdateCategoryFilterOptions();
            return;
        }

        _metadataCts?.Cancel();
        var cts = new CancellationTokenSource();
        _metadataCts = cts;
        IsCategoryLoading = true;
        CategoryStatusText = "正在读取已安装模组的分类…";

        try
        {
            var (metadata, lookupCompleted) = await _stack.ResourceDependencies
                .InspectProjectMetadataAsync(
                    unknown,
                    _stack.Config.Settings.DefaultContentSource,
                    cts.Token)
                .ConfigureAwait(true);

            if (cts.IsCancellationRequested || scan != _scanVersion)
            {
                return;
            }

            _categoryLookupFailed = !lookupCompleted;

            foreach (var mod in unknown)
            {
                if (metadata.TryGetValue(mod.FilePath, out var value))
                {
                    _modMetadata[mod.FilePath] = new CachedModMetadata
                    {
                        ModifiedAt = mod.ModifiedAt,
                        SizeBytes = mod.SizeBytes,
                        Value = value,
                    };
                }
                else if (lookupCompleted)
                {
                    // 确认没匹配到资源站项目，缓存空结果，避免每次刷新都重算哈希
                    _modMetadata[mod.FilePath] = new CachedModMetadata
                    {
                        ModifiedAt = mod.ModifiedAt,
                        SizeBytes = mod.SizeBytes,
                        Value = null,
                    };
                }
            }

            UpdateCategoryFilterOptions();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("读取本地模组分类失败", ex);

            // 已切换实例或刷新过，旧请求的失败提示不能再落到当前页面。
            if (!cts.IsCancellationRequested && scan == _scanVersion)
            {
                CategoryStatusText = "分类读取失败，可稍后刷新重试。";
            }
        }
        finally
        {
            if (ReferenceEquals(_metadataCts, cts))
            {
                _metadataCts = null;
                IsCategoryLoading = false;
            }

            cts.Dispose();
        }
    }

    private void UpdateCategoryFilterOptions()
    {
        var modrinthCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var curseForgeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var cached in _modMetadata.Values)
        {
            if (cached.Value is not { } metadata)
            {
                continue;
            }

            var counts = metadata.Source == ResourceSource.Modrinth
                ? modrinthCounts
                : curseForgeCounts;

            foreach (var category in metadata.Categories
                         .Where(category => !string.IsNullOrWhiteSpace(category))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                counts[category] = counts.GetValueOrDefault(category) + 1;
            }
        }

        var selectedModrinth = ModrinthCategoryFilters
            .Where(option => option.IsSelected)
            .Select(option => option.Category)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedCurseForge = CurseForgeCategoryFilters
            .Where(option => option.IsSelected)
            .Select(option => option.Category)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _suppressFilterApply = true;
        try
        {
            RebuildCategoryOptions(
                ModrinthCategoryFilters, modrinthCounts, ResourceSource.Modrinth, selectedModrinth);
            RebuildCategoryOptions(
                CurseForgeCategoryFilters, curseForgeCounts, ResourceSource.CurseForge, selectedCurseForge);
        }
        finally
        {
            _suppressFilterApply = false;
        }

        OnPropertyChanged(nameof(HasModrinthCategoryFilters));
        OnPropertyChanged(nameof(HasCurseForgeCategoryFilters));
        RefreshFilterState();

        var total = _allResources.Count(resource => resource.Kind == ResourceKind.Mod);
        var identified = _modMetadata.Values.Count(cached => cached.Value is not null);
        var modrinthMatched = _modMetadata.Values.Count(
            cached => cached.Value?.Source == ResourceSource.Modrinth);
        var curseForgeMatched = _modMetadata.Values.Count(
            cached => cached.Value?.Source == ResourceSource.CurseForge);

        CategoryStatusText = total == 0
            ? string.Empty
            : _categoryLookupFailed
                ? "分类读取失败，可稍后刷新重试。"
                : identified == 0
                    ? "未能识别模组的资源站来源，只能按运行环境筛选。"
                    : $"已识别 {identified}/{total} 个模组（Modrinth {modrinthMatched}，CurseForge {curseForgeMatched}）"
                      + (_stack.CurseForge.IsConfigured ? "。" : "；未配置 CurseForge API Key。");

        ApplyFilter();
    }

    private void RebuildCategoryOptions(
        ObservableCollection<LocalCategoryFilterOption> target,
        IReadOnlyDictionary<string, int> counts,
        ResourceSource source,
        HashSet<string> selected)
    {
        target.Clear();

        var ordered = counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(
                pair => source == ResourceSource.Modrinth
                    ? ResourceCategoryLabels.ForModrinth(pair.Key)
                    : pair.Key);

        foreach (var (category, _) in ordered)
        {
            var label = source == ResourceSource.Modrinth
                ? ResourceCategoryLabels.ForModrinth(category)
                : category;

            target.Add(new LocalCategoryFilterOption(label, category, source, OnCategoryFilterChanged)
            {
                IsSelected = selected.Contains(category),
            });
        }
    }

    private void OnTabCapabilitiesChanged()
    {
        OnPropertyChanged(nameof(SupportsDownload));
        OnPropertyChanged(nameof(SupportsUpdate));
        (OpenDownloadCommand as RelayCommand)?.RaiseCanExecuteChanged();
        _checkUpdatesCommand.RaiseCanExecuteChanged();
    }

    private void OpenDownload()
    {
        if (_instanceId.Length == 0
            || _selectedTab?.Kind is not ResourceKind kind
            || !CurseForgeService.SupportsDownload(kind))
        {
            return;
        }

        // 按原版版本号筛选；拿不到就传 null 退回「全部」，别拿实例名去筛。
        Download.Show(kind, _instanceId, _instanceDirectory, _instance?.BaseVersionId, _instance?.LoaderName);
    }

    private void OnResourceDownloaded()
    {
        if (_instanceId.Length > 0 && _selectedTab?.Kind is not null)
        {
            _ = RefreshAsync();
        }
    }

    private async Task CheckUpdatesAsync()
    {
        var tab = SelectedTab;
        if (_instanceId.Length == 0
            || tab?.Kind is not ResourceKind kind
            || !CurseForgeService.SupportsUpdate(kind)
            || IsCheckingUpdates
            || IsApplyingUpdates)
        {
            return;
        }

        var check = ++_updateCheckVersion;
        var instanceId = _instanceId;
        var checkCts = new CancellationTokenSource();
        _updateCheckCts = checkCts;

        _updatesByPath = new Dictionary<string, ResourceUpdateInfo>(StringComparer.OrdinalIgnoreCase);
        ApplyFilter();
        ResetUpdateDialogState();
        IsUpdateDialogOpen = true;
        UpdateDialogStatus = "正在检查更新…";
        StatusText = UpdateDialogStatus;
        IsCheckingUpdates = true;

        try
        {
            var progress = new Progress<string>(message =>
            {
                // 切换实例后旧检查仍可能在跑，进度文案不能再落到新实例的界面上。
                if (check != _updateCheckVersion)
                {
                    return;
                }

                UpdateDialogStatus = message;
                StatusText = message;
            });

            var result = await _stack.ResourceUpdates.CheckAsync(
                _allResources,
                _instance?.VersionText,
                _instance?.LoaderName,
                _stack.Config.Settings.DefaultContentSource,
                progress,
                checkCts.Token);

            // 被新检查接手了，旧结果直接丢。
            if (check != _updateCheckVersion)
            {
                return;
            }

            // 检查期间切了实例或页签，这批结果不属于当前页面。
            if (!string.Equals(_instanceId, instanceId, StringComparison.OrdinalIgnoreCase)
                || SelectedTab?.Kind != kind)
            {
                IsUpdateDialogOpen = false;
                return;
            }

            _updatesByPath = result.Updates.ToDictionary(
                update => update.Resource.FilePath,
                StringComparer.OrdinalIgnoreCase);
            ApplyFilter();

            foreach (var update in result.Updates)
            {
                _updateItems.Add(new ResourceUpdateItem(update, RefreshUpdateState));
            }

            HasUpdateCheckResult = true;
            UpdateDialogStatus = result.Checked == 0
                ? "当前列表里没有可检查的程序文件。"
                : result.Updates.Count == 0
                    ? $"已是最新：检查 {result.Checked} 个，匹配到 {result.Matched} 个。"
                    : $"发现 {result.Updates.Count} 个可更新（检查 {result.Checked} 个，匹配 {result.Matched} 个），已默认勾选。";
            StatusText = UpdateDialogStatus;
            RefreshUpdateState();
        }
        catch (OperationCanceledException)
        {
            // 切实例时主动取消，不是失败。
        }
        catch (Exception ex)
        {
            _stack.Log.Error("检查资源更新失败", ex);

            if (check == _updateCheckVersion)
            {
                UpdateDialogStatus = "检查失败：" + ex.Message;
                StatusText = UpdateDialogStatus;
            }
        }
        finally
        {
            // 旧请求没资格复位新请求的忙碌状态。
            if (check == _updateCheckVersion)
            {
                IsCheckingUpdates = false;

                if (ReferenceEquals(_updateCheckCts, checkCts))
                {
                    _updateCheckCts = null;
                }
            }

            checkCts.Dispose();
        }
    }

    private async Task ApplyUpdatesAsync()
    {
        var selected = _updateItems
            .Where(item => item.IsSelected)
            .Select(item => item.Update)
            .ToList();

        if (selected.Count == 0 || IsBusy || IsApplyingUpdates || IsCheckingUpdates || _instanceId.Length == 0)
        {
            return;
        }

        // 全程只认这份快照：切换实例时 Show() 会取消任务，附件路径也仍指向启动时的实例。
        var instanceId = _instanceId;
        var instanceDirectory = _instanceDirectory;
        var tab = _selectedTab;
        var generation = _instanceGeneration;

        var cts = new CancellationTokenSource();
        _applyUpdatesCts = cts;
        var busyOwner = new object();

        IsApplyingUpdates = true;
        EnterBusy(busyOwner);
        IsDownloading = true;
        UpdateProgress = 0;
        UpdateSpeedText = string.Empty;
        HasUpdateResult = false;
        UpdateResultText = string.Empty;
        UpdateResultFailed = false;
        _downloadRows.Clear();

        var succeeded = 0;
        var failures = new List<string>();
        var cancelled = false;

        var progress = new Progress<InstallProgress>(value =>
        {
            // 迟到的进度回调不能再刷到已切换的新实例界面上
            if (!ReferenceEquals(_applyUpdatesCts, cts) || generation != _instanceGeneration)
            {
                return;
            }

            UpdateProgress = value.Fraction;
            UpdateSpeedText = InstallFileItem.FormatSpeed(value.BytesPerSecond);
            UpdateDialogStatus = value.Total > 0
                ? $"{value.Stage} {value.Completed}/{value.Total}"
                : value.Stage;
            StatusText = UpdateDialogStatus;
            _downloadRows.Update(value.ActiveFiles);
        });

        try
        {
            foreach (var update in selected)
            {
                if (cts.IsCancellationRequested
                    || !IsCurrentInstance(instanceId, generation)
                    || !ReferenceEquals(_selectedTab, tab))
                {
                    cancelled = true;
                    break;
                }

                var result = await _stack.ResourceDownloads.DownloadAsync(
                    new ResourceDownloadRequest
                    {
                        Kind = update.Resource.Kind,
                        File = update.File,
                        InstanceDirectory = instanceDirectory,
                        ReplacePath = update.Resource.FilePath,
                    },
                    progress,
                    cts.Token);

                if (result.Success)
                {
                    succeeded++;
                    _stack.Log.Info($"更新资源 {update.Resource.Title} → {update.File.FileName}");
                }
                else
                {
                    failures.Add($"{update.Resource.Title}：{result.Error ?? "下载失败"}");
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            _stack.Log.Error("更新资源失败", ex);
            failures.Add(ex.Message);
        }
        finally
        {
            // 已被新任务接管或切换实例时不要复位它的状态；每个任务只释放自己创建的 CTS。
            if (ReferenceEquals(_applyUpdatesCts, cts))
            {
                _applyUpdatesCts = null;
                IsApplyingUpdates = false;
                IsDownloading = false;
                UpdateSpeedText = string.Empty;
                _downloadRows.Clear();
            }

            ExitBusy(busyOwner);
            cts.Dispose();
        }

        if (cancelled
            || !IsCurrentInstance(instanceId, generation)
            || !ReferenceEquals(_selectedTab, tab))
        {
            // 界面已属于新实例/新页签，旧任务的结果和刷新都不能再落到它身上
            return;
        }

        _updatesByPath = new Dictionary<string, ResourceUpdateInfo>(StringComparer.OrdinalIgnoreCase);
        _updateItems.Clear();
        RefreshUpdateState();
        HasUpdateCheckResult = false;
        HasUpdateResult = true;
        UpdateResultFailed = failures.Count > 0;
        UpdateResultText = failures.Count > 0
            ? $"已更新 {succeeded}/{selected.Count} 个；失败：{string.Join("；", failures)}"
            : $"已更新 {succeeded} 个。";
        UpdateDialogStatus = UpdateResultFailed ? "部分资源更新失败。" : "更新完成。";
        StatusText = UpdateDialogStatus;

        await RefreshAsync();
    }

    private void CloseUpdateDialog()
    {
        if (IsCheckingUpdates || IsApplyingUpdates)
        {
            return;
        }

        IsUpdateDialogOpen = false;
    }

    private void ResetUpdateDialogState()
    {
        _updateItems.Clear();
        HasUpdateCheckResult = false;
        HasUpdateResult = false;
        UpdateResultText = string.Empty;
        UpdateResultFailed = false;
        UpdateDialogStatus = string.Empty;
        UpdateProgress = 0;
        UpdateSpeedText = string.Empty;
        RefreshUpdateState();
    }

    private async Task UpdateResourceAsync(ResourceRowItem? row)
    {
        if (row?.UpdateFile is not { } file || IsBusy || _instanceId.Length == 0)
        {
            return;
        }

        var message = $"更新「{row.Title}」到 {row.UpdateVersionText}？\n\n"
                      + "旧文件会被新下载的文件替换。";
        if (MessageBox.Show(message, "更新资源", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
        {
            return;
        }

        var title = row.Title;
        var instanceId = _instanceId;
        var instanceDirectory = _instanceDirectory;
        var tab = _selectedTab;
        var generation = _instanceGeneration;
        var success = false;

        var cts = new CancellationTokenSource();
        _resourceUpdateCts = cts;
        var busyOwner = new object();

        EnterBusy(busyOwner);
        IsDownloading = true;
        DownloadSpeedText = string.Empty;
        _downloadRows.Clear();
        StatusText = $"正在更新 {title}…";

        try
        {
            var result = await _stack.ResourceDownloads.DownloadAsync(
                new ResourceDownloadRequest
                {
                    Kind = row.Kind,
                    File = file,
                    InstanceDirectory = instanceDirectory,
                    ReplacePath = row.Resource.FilePath,
                },
                new Progress<InstallProgress>(progress =>
                {
                    // 更新途中切了实例或页签，旧实例的进度不能再刷到新实例的状态栏。
                    if (!IsCurrentResourceUpdate(cts, instanceId, generation, tab))
                    {
                        return;
                    }

                    StatusText = progress.Stage;
                    DownloadSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
                    _downloadRows.Update(progress.ActiveFiles);
                }),
                cts.Token);

            if (result.Success)
            {
                success = true;
                _stack.Log.Info($"更新资源 {title} → {file.FileName}");
            }
            else if (IsCurrentResourceUpdate(cts, instanceId, generation, tab))
            {
                StatusText = result.Error ?? "更新失败。";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 切换实例时主动取消，不是失败。
        }
        catch (Exception ex)
        {
            _stack.Log.Error("更新资源失败", ex);
            if (IsCurrentResourceUpdate(cts, instanceId, generation, tab))
            {
                StatusText = "更新失败：" + ex.Message;
            }
        }
        finally
        {
            // 只复位仍属于当前任务的状态；切换实例后新实例的忙碌与下载行不能被旧任务清掉。
            if (ReferenceEquals(_resourceUpdateCts, cts))
            {
                _resourceUpdateCts = null;
                IsDownloading = false;
                DownloadSpeedText = string.Empty;
                _downloadRows.Clear();
            }

            ExitBusy(busyOwner);
            cts.Dispose();
        }

        if (success
            && IsCurrentInstance(instanceId, generation)
            && ReferenceEquals(_selectedTab, tab))
        {
            await RefreshAsync();
            if (IsCurrentInstance(instanceId, generation) && ReferenceEquals(_selectedTab, tab))
            {
                StatusText = $"已更新 {title}：{file.FileName}";
            }
        }
    }

    private bool IsCurrentResourceUpdate(
        CancellationTokenSource cts,
        string instanceId,
        int generation,
        ManageTabItem? tab) =>
        ReferenceEquals(_resourceUpdateCts, cts)
        && IsCurrentInstance(instanceId, generation)
        && ReferenceEquals(_selectedTab, tab);

    private void OpenFolder()
    {
        var tab = SelectedTab;
        if (tab?.Kind is not ResourceKind kind)
        {
            return;
        }

        try
        {
            var directory = ResourceRepository.GetDirectory(_instanceDirectory, kind);
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("打开资源目录失败", ex);
            StatusText = "打开目录失败：" + ex.Message;
        }
    }

    private async Task AddAsync()
    {
        var tab = SelectedTab;
        if (_instanceId.Length == 0 || tab is null || tab.Kind is not ResourceKind kind || IsBusy)
        {
            return;
        }

        // 模态对话框和后台复制期间可能切换实例，后续导入、状态与刷新只认这份快照。
        var instanceId = _instanceId;
        var instanceDirectory = _instanceDirectory;
        var generation = _instanceGeneration;
        var imported = 0;
        var busyOwner = new object();

        EnterBusy(busyOwner);
        try
        {
            if (kind == ResourceKind.World)
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "选择要导入的存档文件夹（包含 level.dat）",
                    Multiselect = false,
                };

                var savesRoot = ResourceRepository.GetDirectory(instanceDirectory, ResourceKind.World);
                if (Directory.Exists(savesRoot))
                {
                    dialog.InitialDirectory = savesRoot;
                }

                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                if (!File.Exists(Path.Combine(dialog.FolderName, "level.dat")))
                {
                    StatusText = "这个文件夹不是有效存档：缺少 level.dat。";
                    return;
                }

                if (await Task.Run(() => _stack.Resources.Import(instanceDirectory, kind, dialog.FolderName)))
                {
                    imported = 1;
                }
            }
            else
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = AddButtonText,
                    Filter = FilterFor(kind),
                    Multiselect = true,
                    CheckFileExists = true,
                };

                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                foreach (var file in dialog.FileNames)
                {
                    // 已切换实例就停止剩余导入，文件始终写进启动时的快照目录。
                    if (!IsCurrentInstance(instanceId, generation))
                    {
                        return;
                    }

                    if (await Task.Run(() => _stack.Resources.Import(instanceDirectory, kind, file)))
                    {
                        imported++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("导入资源失败", ex);
            if (IsCurrentInstance(instanceId, generation))
            {
                StatusText = "导入失败：" + ex.Message;
            }

            return;
        }
        finally
        {
            ExitBusy(busyOwner);
        }

        if (!IsCurrentInstance(instanceId, generation))
        {
            return;
        }

        await RefreshAsync();
        if (IsCurrentInstance(instanceId, generation))
        {
            StatusText = $"已导入 {imported} 个{tab.ShortName}。";
        }
    }

    private void ToggleEnabled(ResourceRowItem? row)
    {
        if (row is null || !row.CanToggle)
        {
            return;
        }

        var target = !row.Resource.Enabled;
        if (_stack.Resources.SetEnabled(row.Resource, target))
        {
            row.SyncEnabled();
            StatusText = $"{(target ? "已启用" : "已禁用")} {row.Title}。";
            _ = RefreshAsync();
        }
        else
        {
            // 切换失败时把复选框恢复为资源真实状态，避免界面显示与实际文件状态不一致。
            row.SyncEnabled();
            StatusText = "切换启用状态失败，请检查文件是否被占用。";
        }
    }

    private async Task DeleteResourceAsync(ResourceRowItem? row)
    {
        if (row is null || IsBusy)
        {
            return;
        }

        var message = row.IsWorld
            ? $"确定删除存档「{row.Title}」？\n\n整个世界文件夹都会被删除，无法恢复。"
            : $"确定删除「{row.Title}」？此操作无法恢复。";

        if (MessageBox.Show(message, "删除" + (SelectedTab?.ShortName ?? ResourceRepository.DisplayName(row.Kind)),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var instanceId = _instanceId;
        var generation = _instanceGeneration;
        var busyOwner = new object();

        EnterBusy(busyOwner);
        StatusText = $"正在删除 {row.Title}…";

        try
        {
            // 大存档/大文件夹的删除是重 IO，不能占 UI 线程
            var deleted = await Task.Run(() => _stack.Resources.Delete(row.Resource));
            if (!IsCurrentInstance(instanceId, generation))
            {
                return;
            }

            StatusText = deleted ? $"已删除 {row.Title}。" : "删除失败，文件可能被占用。";

            if (deleted)
            {
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"删除资源失败：{row.Title}", ex);
            if (IsCurrentInstance(instanceId, generation))
            {
                StatusText = "删除失败：" + ex.Message;
            }
        }
        finally
        {
            ExitBusy(busyOwner);
        }
    }

    private void ShowInfo(ResourceRowItem? row)
    {
        if (row is null)
        {
            return;
        }

        var resource = row.Resource;
        var lines = new List<string>
        {
            $"名称：{resource.Title}",
            $"类型：{ResourceRepository.DisplayName(resource.Kind)}",
            $"状态：{(resource.Enabled ? "已启用" : "已禁用")}",
            $"文件：{resource.FileName}",
            $"大小：{resource.SizeText}",
            $"修改时间：{resource.ModifyText}",
        };

        if (!string.IsNullOrWhiteSpace(resource.Version))
        {
            lines.Add($"版本：{resource.Version}");
        }

        if (!string.IsNullOrWhiteSpace(resource.GameVersion))
        {
            lines.Add($"游戏版本：{resource.GameVersion}");
        }

        if (!string.IsNullOrWhiteSpace(resource.Description))
        {
            lines.Add(string.Empty);
            lines.Add("描述：");
            lines.Add(resource.Description!.Trim());
        }

        lines.Add(string.Empty);
        lines.Add("路径：");
        lines.Add(resource.FilePath);

        DetailTitle = resource.Title;
        DetailSubtitle = $"{ResourceRepository.DisplayName(resource.Kind)} · {(resource.Enabled ? "已启用" : "已禁用")}";
        DetailText = string.Join(Environment.NewLine, lines);
        DetailPath = resource.FilePath;
        IsDetailOpen = true;
    }

    private async Task BackupWorldAsync(ResourceRowItem? row)
    {
        if (row is null || !row.IsWorld || IsBusy)
        {
            return;
        }

        var instanceId = _instanceId;
        var instanceDirectory = _instanceDirectory;
        var generation = _instanceGeneration;
        var backups = Path.Combine(instanceDirectory, "backups");
        var busyOwner = new object();

        EnterBusy(busyOwner);
        StatusText = $"正在备份存档 {row.Title}…";

        try
        {
            var target = await Task.Run(() => _stack.Resources.BackupWorld(row.Resource, backups));
            if (IsCurrentInstance(instanceId, generation))
            {
                StatusText = target is null
                    ? "备份失败，请检查磁盘空间或文件占用。"
                    : $"已备份到 {target}";
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"备份存档失败：{row.Title}", ex);
            if (IsCurrentInstance(instanceId, generation))
            {
                StatusText = "备份失败：" + ex.Message;
            }
        }
        finally
        {
            ExitBusy(busyOwner);
        }
    }

    private void OpenDetailFolder()
    {
        if (string.IsNullOrWhiteSpace(DetailPath))
        {
            return;
        }

        try
        {
            var directory = Directory.Exists(DetailPath)
                ? DetailPath
                : Path.GetDirectoryName(DetailPath);

            if (directory is not null)
            {
                Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("打开资源位置失败", ex);
        }
    }

    private static string FilterFor(ResourceKind kind) => kind switch
    {
        ResourceKind.Mod => "模组 (*.jar)|*.jar|所有文件 (*.*)|*.*",
        ResourceKind.ResourcePack => "资源包 (*.zip;*.mcpack)|*.zip;*.mcpack|所有文件 (*.*)|*.*",
        ResourceKind.ShaderPack => "光影包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
        ResourceKind.Schematic =>
            "原理图 (*.litematic;*.schematic;*.schem;*.nbt)|*.litematic;*.schematic;*.schem;*.nbt|所有文件 (*.*)|*.*",
        _ => "所有文件 (*.*)|*.*",
    };

    public bool IsDetailOpen
    {
        get => _isDetailOpen;
        private set => SetProperty(ref _isDetailOpen, value);
    }

    public string DetailTitle
    {
        get => _detailTitle;
        private set => SetProperty(ref _detailTitle, value);
    }

    public string DetailSubtitle
    {
        get => _detailSubtitle;
        private set => SetProperty(ref _detailSubtitle, value);
    }

    public string DetailText
    {
        get => _detailText;
        private set => SetProperty(ref _detailText, value);
    }

    public string DetailPath
    {
        get => _detailPath;
        private set => SetProperty(ref _detailPath, value);
    }
}
