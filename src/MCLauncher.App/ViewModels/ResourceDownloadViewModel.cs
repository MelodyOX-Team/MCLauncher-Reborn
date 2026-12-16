using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Utils;
using Microsoft.Win32;

namespace MCLauncher.App.ViewModels;

public sealed class ResourceDownloadViewModel : ViewModelBase
{
    private const int PageSize = 20;
    private const string AllVersions = "全部";

    private sealed class DetailSnapshot
    {
        public required ResourceProjectSummary Project { get; init; }

        public required IReadOnlyList<ResourceVersionInfo> Versions { get; init; }
    }

    private readonly LauncherStack _stack;
    private readonly AsyncRelayCommand _searchCommand;
    private readonly AsyncRelayCommand<DownloadProjectRow> _downloadCommand;
    private readonly AsyncRelayCommand<DownloadProjectRow> _openDetailCommand;
    private readonly AsyncRelayCommand<DownloadDependencyRow> _openDependencyCommand;
    private readonly AsyncRelayCommand _confirmFileNameCommand;
    private readonly RelayCommand _previousPageCommand;
    private readonly RelayCommand _nextPageCommand;
    private readonly RelayCommand _installCommand;
    private readonly RelayCommand _downloadToFolderCommand;
    private readonly AsyncRelayCommand _installMissingDependenciesCommand;
    private readonly RelayCommand _skipDependencyPromptCommand;

    private readonly Stack<DetailSnapshot> _detailHistory = new();
    private DetailSnapshot? _currentDetail;

    private ResourceKind _kind = ResourceKind.Mod;
    private string _instanceId = string.Empty;
    private string _instanceDirectory = string.Empty;
    private string? _gameVersion;
    private string? _loaderName;
    private IReadOnlyList<string>? _allGameVersions;
    private bool _gameVersionOptionsLoading;

    private bool _isOpen;
    private bool _isBusy;
    private bool _isDownloading;
    private bool _isSearchMode = true;
    private bool _initializingSource;
    private bool _isFilterPanelOpen = true;
    private bool _filterSectionsBuilt;
    private bool _suppressFilterReload;
    private CancellationTokenSource? _filterReloadCts;
    private readonly List<DownloadFilterSection> _modrinthFilterSections = new();
    private readonly List<DownloadFilterSection> _curseForgeFilterSections = new();
    private ResourceKind? _curseForgeSectionsKind;
    private bool _curseForgeCategoriesLoaded;
    private CancellationTokenSource? _categoryCts;
    private string _title = "下载";
    private string _statusText = string.Empty;
    private string _searchText = string.Empty;
    private string? _selectedGameVersion;
    private DownloadSourceOption? _selectedSource;
    private DownloadSortOption? _selectedSort;
    private int _pageIndex;
    private int _totalPages;
    private int _totalCount;
    private double _downloadProgress;
    private string _downloadSpeedText = string.Empty;
    private readonly DownloadFileRows _downloadRows = new();

    private string _detailName = string.Empty;
    private string _detailSummary = string.Empty;
    private string _detailMetaText = string.Empty;
    private string _detailStatusText = string.Empty;
    private IReadOnlyList<string> _detailCategories = Array.Empty<string>();
    private ImageSource? _detailIcon;
    private string _recommendedHeader = "推荐版本";
    private bool _hasRecommended;

    private bool _isVersionDialogOpen;
    private bool _isResolvingDependencies;
    private DownloadVersionRow? _dialogVersion;
    private ResourceVersionInfo? _pendingVersion;
    private string _versionDialogTitle = "下载";
    private string _versionDialogMeta = string.Empty;
    private string _versionDialogStatus = string.Empty;

    private bool _isFileNameDialogOpen;
    private string _fileNameInput = string.Empty;
    private string _fileNameError = string.Empty;
    private bool _canConfirmFileName;

    private bool _isDependencyPromptOpen;
    private bool _isDependencyInstalling;
    private string _dependencyPromptText = string.Empty;
    private string _dependencyStatus = string.Empty;
    private double _dependencyProgress;
    private readonly ObservableCollection<MissingDependencyRow> _missingDependencies = new();

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _downloadCts;
    private readonly object _detailLock = new();
    private readonly object _detailIconLock = new();
    private readonly object _detailLocalizeLock = new();
    private CancellationTokenSource? _detailCts;
    private CancellationTokenSource? _detailIconCts;
    private CancellationTokenSource? _detailLocalizeCts;
    private int _detailIconVersion;
    private int _detailLocalizeVersion;
    private CancellationTokenSource? _resolveCts;
    private CancellationTokenSource? _dependencyCheckCts;
    private CancellationTokenSource? _dependencyInstallCts;

    public ResourceDownloadViewModel(LauncherStack stack)
    {
        _stack = stack;

        _searchCommand = new AsyncRelayCommand(SearchAsync, () => !IsBusy);
        _downloadCommand = new AsyncRelayCommand<DownloadProjectRow>(
            DownloadAsync,
            row => !IsBusy && row is not null);
        _openDetailCommand = new AsyncRelayCommand<DownloadProjectRow>(
            OpenDetailAsync,
            row => !IsBusy && row is not null);
        _openDependencyCommand = new AsyncRelayCommand<DownloadDependencyRow>(
            OpenDependencyAsync,
            row => !IsBusy && row?.Dependency.Project is not null);
        _confirmFileNameCommand = new AsyncRelayCommand(
            ConfirmFileNameAsync,
            () => CanConfirmFileName);
        _previousPageCommand = new RelayCommand(
            () => _ = LoadPageAsync(_pageIndex - 1),
            () => !IsBusy && _pageIndex > 0);
        _nextPageCommand = new RelayCommand(
            () => _ = LoadPageAsync(_pageIndex + 1),
            () => !IsBusy && _pageIndex + 1 < _totalPages);
        _installCommand = new RelayCommand(
            InstallToInstance,
            () => _pendingVersion is not null && !IsDownloading);
        _downloadToFolderCommand = new RelayCommand(
            DownloadToFolder,
            () => _pendingVersion is not null && !IsDownloading);
        _installMissingDependenciesCommand = new AsyncRelayCommand(
            InstallMissingDependenciesAsync,
            () => !IsDependencyInstalling && _missingDependencies.Any(row => row.IsSelected));
        _skipDependencyPromptCommand = new RelayCommand(SkipDependencyPrompt);

        SearchCommand = _searchCommand;
        DownloadCommand = _downloadCommand;
        OpenDetailCommand = _openDetailCommand;
        OpenDependencyCommand = _openDependencyCommand;
        ConfirmFileNameCommand = _confirmFileNameCommand;
        PreviousPageCommand = _previousPageCommand;
        NextPageCommand = _nextPageCommand;
        InstallToInstanceCommand = _installCommand;
        DownloadToFolderCommand = _downloadToFolderCommand;
        InstallMissingDependenciesCommand = _installMissingDependenciesCommand;
        SkipDependencyPromptCommand = _skipDependencyPromptCommand;
        SelectVersionCommand = new RelayCommand<DownloadVersionRow>(SelectVersion, row => row is not null);
        BackCommand = new RelayCommand(GoBack);
        CloseCommand = new RelayCommand(Close);
        CancelVersionDialogCommand = new RelayCommand(CancelVersionDialog);
        CancelFileNameCommand = new RelayCommand(() => IsFileNameDialogOpen = false);
        ToggleFilterPanelCommand = new RelayCommand(ToggleFilterPanel);
        ClearFiltersCommand = new RelayCommand(ClearFilters);

        RebuildSortOptions();
    }

    public event Action? ResourceDownloaded;

    public event Action<string>? ModpackDownloaded;

    public bool IsModpackMode => _kind == ResourceKind.Modpack;

    public string InstallButtonText => IsModpackMode ? "下载并安装" : "安装到当前实例";

    public ObservableCollection<DownloadProjectRow> Results { get; } = new();

    public ObservableCollection<string> GameVersionOptions { get; } = new();

    public ObservableCollection<DownloadSourceOption> Sources { get; } = new();

    public ObservableCollection<DownloadSortOption> SortOptions { get; } = new();

    public ObservableCollection<DownloadFilterSection> FilterSections { get; } = new();

    public ObservableCollection<DownloadVersionRow> RecommendedVersions { get; } = new();

    public ObservableCollection<DownloadVersionGroup> VersionGroups { get; } = new();

    public ObservableCollection<DownloadDependencyRow> RequiredDependencies { get; } = new();

    public ObservableCollection<DownloadDependencyRow> OptionalDependencies { get; } = new();

    public ICommand SearchCommand { get; }

    public ICommand DownloadCommand { get; }

    public ICommand OpenDetailCommand { get; }

    public ICommand OpenDependencyCommand { get; }

    public ICommand ConfirmFileNameCommand { get; }

    public ICommand PreviousPageCommand { get; }

    public ICommand NextPageCommand { get; }

    public ICommand InstallToInstanceCommand { get; }

    public ICommand DownloadToFolderCommand { get; }

    public ICommand InstallMissingDependenciesCommand { get; }

    public ICommand SkipDependencyPromptCommand { get; }

    public ICommand SelectVersionCommand { get; }

    public ICommand BackCommand { get; }

    public ICommand CloseCommand { get; }

    public ICommand CancelVersionDialogCommand { get; }

    public ICommand CancelFileNameCommand { get; }

    public ICommand ToggleFilterPanelCommand { get; }

    public ICommand ClearFiltersCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public bool IsSearchMode
    {
        get => _isSearchMode;
        private set
        {
            if (SetProperty(ref _isSearchMode, value))
            {
                OnPropertyChanged(nameof(IsDetailMode));
            }
        }
    }

    public bool IsDetailMode => !IsSearchMode;

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string SubtitleText => SelectedSource is null ? string.Empty : "从 " + SelectedSource.Label + " 检索并下载";

    public bool IsFilterAvailable => FilterSections.Count > 0;

    public bool IsFilterPanelVisible => IsFilterAvailable && IsFilterPanelOpen;

    public bool IsFilterPanelOpen
    {
        get => _isFilterPanelOpen;
        set
        {
            if (SetProperty(ref _isFilterPanelOpen, value))
            {
                OnPropertyChanged(nameof(IsFilterPanelVisible));
                OnPropertyChanged(nameof(FilterButtonText));
            }
        }
    }

    public string FilterButtonText => IsFilterPanelOpen ? "收起筛选" : "筛选";

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public string? SelectedGameVersion
    {
        get => _selectedGameVersion;
        set
        {
            if (!SetProperty(ref _selectedGameVersion, value))
            {
                return;
            }

            OnFilterChanged();
        }
    }

    public DownloadSourceOption? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (!SetProperty(ref _selectedSource, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SubtitleText));
            ApplyFilterSectionsForSource();
            RebuildSortOptions();

            if (IsOpen && !_initializingSource)
            {
                _ = LoadPageAsync(0);
            }
        }
    }

    public DownloadSortOption? SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (!SetProperty(ref _selectedSort, value))
            {
                return;
            }

            OnFilterChanged();
        }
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
            if (!SetProperty(ref _isBusy, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CanPage));
            _searchCommand.RaiseCanExecuteChanged();
            _downloadCommand.RaiseCanExecuteChanged();
            _openDetailCommand.RaiseCanExecuteChanged();
            _openDependencyCommand.RaiseCanExecuteChanged();
            _previousPageCommand.RaiseCanExecuteChanged();
            _nextPageCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (!SetProperty(ref _isDownloading, value))
            {
                return;
            }

            _installCommand.RaiseCanExecuteChanged();
            _downloadToFolderCommand.RaiseCanExecuteChanged();
        }
    }

    public double DownloadProgress
    {
        get => _downloadProgress;
        private set => SetProperty(ref _downloadProgress, value);
    }

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        private set => SetProperty(ref _downloadSpeedText, value);
    }

    public ObservableCollection<InstallFileItem> DownloadFiles => _downloadRows.Items;

    public bool CanPage => !IsBusy && Results.Count > 0;

    public bool CanSelectSource => Sources.Count > 1;

    public string PageText => _totalCount == 0
        ? "暂无结果"
        : $"第 {_pageIndex + 1} / {Math.Max(_totalPages, 1)} 页 · 共 {_totalCount} 个";

    public string DetailName
    {
        get => _detailName;
        private set => SetProperty(ref _detailName, value);
    }

    public string DetailSummary
    {
        get => _detailSummary;
        private set => SetProperty(ref _detailSummary, value);
    }

    public string DetailMetaText
    {
        get => _detailMetaText;
        private set => SetProperty(ref _detailMetaText, value);
    }

    public string DetailStatusText
    {
        get => _detailStatusText;
        private set => SetProperty(ref _detailStatusText, value);
    }

    public IReadOnlyList<string> DetailCategories
    {
        get => _detailCategories;
        private set => SetProperty(ref _detailCategories, value);
    }

    public ImageSource? DetailIcon
    {
        get => _detailIcon;
        private set
        {
            if (SetProperty(ref _detailIcon, value))
            {
                OnPropertyChanged(nameof(HasDetailIcon));
            }
        }
    }

    public bool HasDetailIcon => DetailIcon is not null;

    public string RecommendedHeader
    {
        get => _recommendedHeader;
        private set => SetProperty(ref _recommendedHeader, value);
    }

    public bool HasRecommended
    {
        get => _hasRecommended;
        private set => SetProperty(ref _hasRecommended, value);
    }

    public bool IsVersionDialogOpen
    {
        get => _isVersionDialogOpen;
        private set => SetProperty(ref _isVersionDialogOpen, value);
    }

    public bool IsResolvingDependencies
    {
        get => _isResolvingDependencies;
        private set => SetProperty(ref _isResolvingDependencies, value);
    }

    public DownloadVersionRow? DialogVersion
    {
        get => _dialogVersion;
        private set => SetProperty(ref _dialogVersion, value);
    }

    public string VersionDialogTitle
    {
        get => _versionDialogTitle;
        private set => SetProperty(ref _versionDialogTitle, value);
    }

    public string VersionDialogMeta
    {
        get => _versionDialogMeta;
        private set => SetProperty(ref _versionDialogMeta, value);
    }

    public string VersionDialogStatus
    {
        get => _versionDialogStatus;
        private set => SetProperty(ref _versionDialogStatus, value);
    }

    public bool HasRequiredDependencies => RequiredDependencies.Count > 0;

    public bool HasOptionalDependencies => OptionalDependencies.Count > 0;

    public ObservableCollection<MissingDependencyRow> MissingDependencies => _missingDependencies;

    public bool IsDependencyPromptOpen
    {
        get => _isDependencyPromptOpen;
        private set => SetProperty(ref _isDependencyPromptOpen, value);
    }

    public string DependencyPromptText
    {
        get => _dependencyPromptText;
        private set => SetProperty(ref _dependencyPromptText, value);
    }

    public string DependencyStatus
    {
        get => _dependencyStatus;
        private set
        {
            if (SetProperty(ref _dependencyStatus, value))
            {
                OnPropertyChanged(nameof(HasDependencyStatus));
            }
        }
    }

    public bool HasDependencyStatus => _dependencyStatus.Length > 0;

    public double DependencyProgress
    {
        get => _dependencyProgress;
        private set => SetProperty(ref _dependencyProgress, value);
    }

    public bool IsDependencyInstalling
    {
        get => _isDependencyInstalling;
        private set
        {
            if (SetProperty(ref _isDependencyInstalling, value))
            {
                _installMissingDependenciesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsFileNameDialogOpen
    {
        get => _isFileNameDialogOpen;
        private set => SetProperty(ref _isFileNameDialogOpen, value);
    }

    public string FileNameInput
    {
        get => _fileNameInput;
        set
        {
            if (SetProperty(ref _fileNameInput, value))
            {
                ValidateFileName();
            }
        }
    }

    public string FileNameError
    {
        get => _fileNameError;
        private set
        {
            if (SetProperty(ref _fileNameError, value))
            {
                OnPropertyChanged(nameof(HasFileNameError));
            }
        }
    }

    public bool HasFileNameError => FileNameError.Length > 0;

    public bool CanConfirmFileName
    {
        get => _canConfirmFileName;
        private set
        {
            if (SetProperty(ref _canConfirmFileName, value))
            {
                _confirmFileNameCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // 实例名当版本号传给资源站会查不到结果，只认真实版本号，否则退回「全部」。
    private static string? NormalizeGameVersion(string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return null;
        }

        var text = gameVersion.Trim();
        return ResourceVersionCatalog.IsGameVersionName(text) ? text : null;
    }

    // 版本筛选下拉框：全部 + 当前实例版本 + 清单里的所有正式版。
    private void RebuildGameVersionOptions(string? preferred)
    {
        var previousSuppress = _suppressFilterReload;
        _suppressFilterReload = true;

        try
        {
            var selected = preferred ?? SelectedGameVersion ?? AllVersions;

            GameVersionOptions.Clear();
            GameVersionOptions.Add(AllVersions);

            // 实例版本可能不是正式版（如快照），先单独放进去避免选不到
            if (_gameVersion is not null && !GameVersionOptions.Contains(_gameVersion))
            {
                GameVersionOptions.Add(_gameVersion);
            }

            if (_allGameVersions is not null)
            {
                foreach (var version in _allGameVersions)
                {
                    if (!GameVersionOptions.Contains(version))
                    {
                        GameVersionOptions.Add(version);
                    }
                }
            }

            if (!GameVersionOptions.Contains(selected))
            {
                selected = _gameVersion ?? AllVersions;
            }

            SelectedGameVersion = selected;
        }
        finally
        {
            _suppressFilterReload = previousSuppress;
        }
    }

    // 启动时已经预热过版本清单，这里通常直接命中缓存，不会额外卡顿。
    private async Task EnsureGameVersionsAsync()
    {
        if (_allGameVersions is not null || _gameVersionOptionsLoading)
        {
            return;
        }

        _gameVersionOptionsLoading = true;

        try
        {
            var manifest = await _stack.Manifests.GetAsync().ConfigureAwait(true);

            _allGameVersions = manifest.Versions
                .Where(entry => entry.IsRelease)
                .Select(entry => entry.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (IsOpen)
            {
                RebuildGameVersionOptions(null);
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("获取游戏版本列表失败，版本筛选暂时只显示「全部」和当前实例版本", ex);
        }
        finally
        {
            _gameVersionOptionsLoading = false;
        }
    }

    public void Show(
        ResourceKind kind,
        string instanceId,
        string instanceDirectory,
        string? gameVersion,
        string? loaderName)
    {
        if (!_filterSectionsBuilt || _kind != kind)
        {
            _kind = kind;
            RebuildFilterSections(kind);
            _filterSectionsBuilt = true;
        }
        else
        {
            // 同一类型换了实例，加载器筛选的默认项要跟着实例走
            ResetCurseForgeFilterSections();
        }

        _instanceId = instanceId;
        _instanceDirectory = instanceDirectory;
        _gameVersion = NormalizeGameVersion(gameVersion);
        _loaderName = loaderName;

        Title = "下载" + ResourceRepository.DisplayName(kind);
        OnPropertyChanged(nameof(IsModpackMode));
        OnPropertyChanged(nameof(InstallButtonText));
        SearchText = string.Empty;
        IsOpen = true;
        IsSearchMode = true;

        _dependencyCheckCts?.Cancel();
        _dependencyCheckCts = null;
        _dependencyInstallCts?.Cancel();
        _dependencyInstallCts = null;
        MissingDependencies.Clear();
        IsDependencyPromptOpen = false;
        IsDependencyInstalling = false;
        DependencyProgress = 0;
        DependencyStatus = string.Empty;

        Results.Clear();
        _pageIndex = 0;
        _totalPages = 0;
        _totalCount = 0;
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(CanPage));

        ResetDetail();

        _suppressFilterReload = true;
        try
        {
            RebuildGameVersionOptions(_gameVersion ?? AllVersions);
            BuildSources(kind);
        }
        finally
        {
            _suppressFilterReload = false;
        }

        IsFilterPanelOpen = true;
        _ = LoadPageAsync(0);
        _ = EnsureGameVersionsAsync();
    }

    public void Close()
    {
        _searchCts?.Cancel();
        _searchCts = null;
        _downloadCts?.Cancel();
        _downloadCts = null;
        CancelDetailRequest();
        _resolveCts?.Cancel();
        _resolveCts = null;
        _filterReloadCts?.Cancel();
        _filterReloadCts = null;
        _categoryCts?.Cancel();
        _categoryCts = null;
        _dependencyCheckCts?.Cancel();
        _dependencyCheckCts = null;
        _dependencyInstallCts?.Cancel();
        _dependencyInstallCts = null;

        MissingDependencies.Clear();
        IsResolvingDependencies = false;
        IsDependencyPromptOpen = false;
        IsDependencyInstalling = false;
        DependencyProgress = 0;
        DependencyStatus = string.Empty;

        IsOpen = false;
        IsBusy = false;
        IsDownloading = false;
        DownloadProgress = 0;
        DownloadSpeedText = string.Empty;
        _downloadRows.Clear();
        IsVersionDialogOpen = false;
        IsFileNameDialogOpen = false;
        CancelVersionDialog();

        ResetDetail();
        IsSearchMode = true;
    }

    private void BuildSources(ResourceKind kind)
    {
        // 首选用设置里的默认源；用户在本页切换过就沿用本页的选择。
        var preferred = _selectedSource?.Source ?? _stack.Config.Settings.DefaultContentSource;
        Sources.Clear();

        if (ModrinthService.SupportsDownload(kind))
        {
            Sources.Add(new DownloadSourceOption { Source = ResourceSource.Modrinth, Label = "Modrinth" });
        }

        Sources.Add(new DownloadSourceOption { Source = ResourceSource.CurseForge, Label = "CurseForge" });

        var target = Sources.FirstOrDefault(option => option.Source == preferred)
                     ?? Sources[0];

        _initializingSource = true;
        SelectedSource = target;
        _initializingSource = false;
        OnPropertyChanged(nameof(CanSelectSource));
    }

    private void RebuildSortOptions()
    {
        SortOptions.Clear();

        if (SelectedSource?.Source == ResourceSource.Modrinth)
        {
            SortOptions.Add(new DownloadSortOption
            {
                Label = "相关度", ModrinthIndex = "relevance", CurseForgeSort = CurseForgeSort.Popularity,
            });
            SortOptions.Add(new DownloadSortOption
            {
                Label = "下载量", ModrinthIndex = "downloads", CurseForgeSort = CurseForgeSort.TotalDownloads,
            });
            SortOptions.Add(new DownloadSortOption
            {
                Label = "最近更新", ModrinthIndex = "updated", CurseForgeSort = CurseForgeSort.LastUpdated,
            });
            SortOptions.Add(new DownloadSortOption
            {
                Label = "最新发布", ModrinthIndex = "newest", CurseForgeSort = CurseForgeSort.LastUpdated,
            });
        }
        else
        {
            SortOptions.Add(new DownloadSortOption { Label = "热度", CurseForgeSort = CurseForgeSort.Popularity });
            SortOptions.Add(new DownloadSortOption { Label = "最近更新", CurseForgeSort = CurseForgeSort.LastUpdated });
            SortOptions.Add(new DownloadSortOption { Label = "总下载量", CurseForgeSort = CurseForgeSort.TotalDownloads });
            SortOptions.Add(new DownloadSortOption { Label = "名称", CurseForgeSort = CurseForgeSort.Name });
        }

        _suppressFilterReload = true;
        SelectedSort = SortOptions[0];
        _suppressFilterReload = false;
    }

    private void RebuildFilterSections(ResourceKind kind)
    {
        FilterSections.Clear();
        ResetCurseForgeFilterSections();

        switch (kind)
        {
            case ResourceKind.Mod:
                AddTagSection("类别",
                    ("冒险", "adventure"),
                    ("诡异", "cursed"),
                    ("装饰", "decoration"),
                    ("经济", "economy"),
                    ("设备", "equipment"),
                    ("食物", "food"),
                    ("游戏机制", "game-mechanics"),
                    ("图书馆", "library"),
                    ("魔法", "magic"),
                    ("管理", "management"),
                    ("小游戏", "minigame"),
                    ("暴徒", "mobs"),
                    ("优化", "optimization"),
                    ("社会", "social"),
                    ("存储", "storage"),
                    ("技术", "technology"),
                    ("交通", "transportation"),
                    ("实用性", "utility"),
                    ("世界生成", "worldgen"));
                AddEnvironmentSection();
                break;

            case ResourceKind.ResourcePack:
                AddTagSection("类别",
                    ("战斗", "combat"),
                    ("诡异", "cursed"),
                    ("装饰", "decoration"),
                    ("模组化", "modded"),
                    ("写实", "realistic"),
                    ("简约", "simplistic"),
                    ("主题化", "themed"),
                    ("调整", "tweaks"),
                    ("实用性", "utility"),
                    ("原版风格", "vanilla-like"));
                AddTagSection("功能",
                    ("音频", "audio"),
                    ("方块", "blocks"),
                    ("核心着色器", "core-shaders"),
                    ("实体", "entities"),
                    ("环境", "environment"),
                    ("装备", "equipment"),
                    ("字体", "fonts"),
                    ("界面", "gui"),
                    ("物品", "items"),
                    ("语言", "locale"),
                    ("模型", "models"));
                AddTagSection("分辨率",
                    ("8x 或更低", "8x-"),
                    ("16x", "16x"),
                    ("32x", "32x"),
                    ("48x", "48x"),
                    ("64x", "64x"),
                    ("128x", "128x"),
                    ("256x", "256x"),
                    ("512x 或更高", "512x+"));
                break;

            case ResourceKind.ShaderPack:
                AddTagSection("类别",
                    ("卡通", "cartoon"),
                    ("诡异", "cursed"),
                    ("幻想", "fantasy"),
                    ("写实", "realistic"),
                    ("半写实", "semi-realistic"),
                    ("原版风格", "vanilla-like"));
                AddTagSection("功能",
                    ("氛围", "atmosphere"),
                    ("泛光", "bloom"),
                    ("彩色光照", "colored-lighting"),
                    ("植被", "foliage"),
                    ("路径追踪", "path-tracing"),
                    ("PBR", "pbr"),
                    ("反射", "reflections"),
                    ("阴影", "shadows"));
                AddTagSection("性能影响",
                    ("极低", "potato"),
                    ("低", "low"),
                    ("中", "medium"),
                    ("高", "high"),
                    ("截图", "screenshot"));
                AddTagSection("加载器",
                    ("Iris", "iris"),
                    ("OptiFine", "optifine"),
                    ("原版", "vanilla"),
                    ("Canvas", "canvas"));
                break;

            case ResourceKind.Modpack:
                AddTagSection("类别",
                    ("冒险", "adventure"),
                    ("挑战", "challenging"),
                    ("战斗", "combat"),
                    ("全能整合", "kitchen-sink"),
                    ("轻量", "lightweight"),
                    ("魔法", "magic"),
                    ("多人", "multiplayer"),
                    ("优化", "optimization"),
                    ("任务", "quests"),
                    ("技术", "technology"));
                AddTagSection("加载器",
                    ("Fabric", "fabric"),
                    ("Forge", "forge"),
                    ("NeoForge", "neoforge"),
                    ("Quilt", "quilt"));
                AddEnvironmentSection();
                break;
        }

        // 这些是 Modrinth 的 facet，先存起来，切到 Modrinth 时再挂到界面上
        _modrinthFilterSections.Clear();
        _modrinthFilterSections.AddRange(FilterSections);
        FilterSections.Clear();
    }

    private void ResetCurseForgeFilterSections()
    {
        _curseForgeFilterSections.Clear();
        _curseForgeSectionsKind = null;
        _curseForgeCategoriesLoaded = false;
        _categoryCts?.Cancel();
        _categoryCts = null;
    }

    private void ApplyFilterSectionsForSource()
    {
        FilterSections.Clear();

        if (SelectedSource?.Source == ResourceSource.CurseForge)
        {
            EnsureCurseForgeFilterSections();
            foreach (var section in _curseForgeFilterSections)
            {
                FilterSections.Add(section);
            }

            if (!_curseForgeCategoriesLoaded)
            {
                _ = LoadCurseForgeCategoriesAsync();
            }
        }
        else
        {
            foreach (var section in _modrinthFilterSections)
            {
                FilterSections.Add(section);
            }
        }

        NotifyFilterAvailability();
    }

    // CurseForge 用分类 + 加载器筛选；modLoaderType 只能取一个值
    private void EnsureCurseForgeFilterSections()
    {
        if (_curseForgeSectionsKind == _kind)
        {
            return;
        }

        _curseForgeSectionsKind = _kind;
        _curseForgeFilterSections.Clear();
        _curseForgeCategoriesLoaded = false;

        if (_kind is not (ResourceKind.Mod or ResourceKind.Modpack))
        {
            return;
        }

        var section = new DownloadFilterSection { Header = "加载器" };
        var presetLoaderType = CurseForgeService.LoaderTypeFor(_loaderName);
        var previousSuppress = _suppressFilterReload;

        _suppressFilterReload = true;
        try
        {
            foreach (var (label, loaderType) in new[]
                     {
                         ("Forge", 1),
                         ("NeoForge", 6),
                         ("Fabric", 4),
                         ("Quilt", 5),
                     })
            {
                DownloadFilterOption option = null!;
                option = new DownloadFilterOption(
                    label,
                    Array.Empty<string>(),
                    () =>
                    {
                        if (option.IsSelected)
                        {
                            foreach (var other in section.Options)
                            {
                                if (!ReferenceEquals(other, option) && other.IsSelected)
                                {
                                    other.IsSelected = false;
                                }
                            }
                        }

                        OnFilterChanged();
                    },
                    curseForgeLoaderType: loaderType);
                section.Options.Add(option);
            }

            // 默认按当前实例的加载器过滤，和 Modrinth 的自动筛选保持一致
            var preset = section.Options.FirstOrDefault(
                option => option.CurseForgeLoaderType == presetLoaderType);
            if (preset is not null)
            {
                preset.IsSelected = true;
            }
        }
        finally
        {
            _suppressFilterReload = previousSuppress;
        }

        _curseForgeFilterSections.Add(section);
    }

    private async Task LoadCurseForgeCategoriesAsync()
    {
        var kind = _kind;
        var classId = CurseForgeService.ClassIdFor(kind);
        if (_curseForgeCategoriesLoaded
            || classId <= 0
            || SelectedSource?.Source != ResourceSource.CurseForge
            || !_stack.CurseForge.IsConfigured)
        {
            return;
        }

        _categoryCts?.Cancel();
        var cts = new CancellationTokenSource();
        _categoryCts = cts;

        try
        {
            var categories = await _stack.CurseForge
                .GetCategoriesAsync(classId, cts.Token)
                .ConfigureAwait(true);

            if (cts.IsCancellationRequested
                || kind != _kind
                || SelectedSource?.Source != ResourceSource.CurseForge)
            {
                return;
            }

            var section = new DownloadFilterSection { Header = "分类" };
            foreach (var category in categories.Where(
                         category => category.ParentCategoryId is null or <= 0))
            {
                section.Options.Add(new DownloadFilterOption(
                    category.Name,
                    Array.Empty<string>(),
                    OnFilterChanged,
                    curseForgeCategoryId: category.Id));
            }

            if (section.Options.Count > 0)
            {
                _curseForgeFilterSections.Insert(0, section);
            }

            _curseForgeCategoriesLoaded = true;
            RefreshFilterSectionsView();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("获取 CurseForge 分类失败", ex);
        }
        finally
        {
            if (ReferenceEquals(_categoryCts, cts))
            {
                _categoryCts = null;
            }

            cts.Dispose();
        }
    }

    private void RefreshFilterSectionsView()
    {
        if (SelectedSource?.Source != ResourceSource.CurseForge)
        {
            return;
        }

        FilterSections.Clear();
        foreach (var section in _curseForgeFilterSections)
        {
            FilterSections.Add(section);
        }

        NotifyFilterAvailability();
    }

    private void NotifyFilterAvailability()
    {
        OnPropertyChanged(nameof(IsFilterAvailable));
        OnPropertyChanged(nameof(IsFilterPanelVisible));
    }

    private void AddTagSection(string header, params (string Label, string Slug)[] tags)
    {
        var section = new DownloadFilterSection { Header = header };

        foreach (var (label, slug) in tags)
        {
            section.Options.Add(new DownloadFilterOption(
                label,
                new[] { "categories:" + slug },
                OnFilterChanged));
        }

        FilterSections.Add(section);
    }

    private void AddEnvironmentSection()
    {
        var section = new DownloadFilterSection { Header = "环境" };
        section.Options.Add(new DownloadFilterOption(
            "客户端",
            new[] { "client_side:required", "client_side:optional" },
            OnFilterChanged));
        section.Options.Add(new DownloadFilterOption(
            "服务器",
            new[] { "server_side:required", "server_side:optional" },
            OnFilterChanged));
        FilterSections.Add(section);
    }

    private IReadOnlyList<IReadOnlyList<string>> BuildExtraFacets()
    {
        var groups = new List<IReadOnlyList<string>>();

        foreach (var section in FilterSections)
        {
            var values = section.Options
                .Where(option => option.IsSelected)
                .SelectMany(option => option.Facets)
                .ToList();

            if (values.Count > 0)
            {
                groups.Add(values);
            }
        }

        return groups;
    }

    private void ToggleFilterPanel()
    {
        IsFilterPanelOpen = !IsFilterPanelOpen;
    }

    private void ClearFilters()
    {
        if (!FilterSections.Any(section => section.Options.Any(option => option.IsSelected)))
        {
            return;
        }

        _suppressFilterReload = true;
        try
        {
            foreach (var option in FilterSections.SelectMany(section => section.Options))
            {
                option.IsSelected = false;
            }
        }
        finally
        {
            _suppressFilterReload = false;
        }

        OnFilterChanged();
    }

    private void OnFilterChanged()
    {
        if (!IsOpen || _suppressFilterReload)
        {
            return;
        }

        _ = ReloadForFilterAsync();
    }

    private async Task ReloadForFilterAsync()
    {
        _filterReloadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _filterReloadCts = cts;

        try
        {
            try
            {
                await Task.Delay(300, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cts.IsCancellationRequested || !IsOpen)
            {
                return;
            }

            try
            {
                _pageIndex = 0;
                await LoadPageAsync(0);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AsyncCommandErrors.Report(ex);
            }
        }
        finally
        {
            // 先摘字段再 Dispose，别把已经属于新请求的 CTS 回收掉。
            if (ReferenceEquals(_filterReloadCts, cts))
            {
                _filterReloadCts = null;
            }

            cts.Dispose();
        }
    }

    private Task SearchAsync()
    {
        _pageIndex = 0;
        return LoadPageAsync(0);
    }

    private async Task LoadPageAsync(int pageIndex)
    {
        if (!IsOpen || SelectedSource is null)
        {
            return;
        }

        var source = SelectedSource.Source;
        if (source == ResourceSource.CurseForge && !_stack.CurseForge.IsConfigured)
        {
            // 切到未配置的 CurseForge 时也要取消上一次检索并清空旧来源结果，避免 Modrinth 行残留。
            var previous = _searchCts;
            _searchCts = null;
            if (previous is not null)
            {
                previous.Cancel();
                IsBusy = false;
            }

            _pageIndex = 0;
            _totalPages = 0;
            _totalCount = 0;
            Results.Clear();
            StatusText = "CurseForge 检索暂时不可用，请改用 Modrinth。";
            OnPropertyChanged(nameof(PageText));
            OnPropertyChanged(nameof(CanPage));
            _previousPageCommand.RaiseCanExecuteChanged();
            _nextPageCommand.RaiseCanExecuteChanged();
            return;
        }

        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        _pageIndex = Math.Max(pageIndex, 0);
        IsBusy = true;
        StatusText = "正在从 " + (SelectedSource?.Label ?? "资源站") + " 检索…";
        Results.Clear();
        OnPropertyChanged(nameof(PageText));

        try
        {
            var gameVersion = string.Equals(SelectedGameVersion, AllVersions, StringComparison.Ordinal)
                ? null
                : SelectedGameVersion;

            // 中文关键词先经 MC百科换成英文名，再检索资源站；否则资源站按中文检索不到结果。
            var query = SearchText?.Trim() ?? string.Empty;
            McmodSearchItem? mcmodMatch = null;
            var mcmodLinks = McmodProjectLinks.Empty;
            var mcmodMatched = false;

            if (_kind is ResourceKind.Mod or ResourceKind.Modpack && McmodService.ContainsChinese(query))
            {
                StatusText = "正在通过 MC百科匹配中文名…";
                var mcmodMatches = await _stack.Mcmod.SearchAsync(query, cts.Token).ConfigureAwait(true);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                var expectedKind = _kind == ResourceKind.Modpack ? "modpack" : "class";
                mcmodMatch = mcmodMatches.FirstOrDefault(item =>
                    string.Equals(item.Kind, expectedKind, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(item.EnglishName));

                if (mcmodMatch is null)
                {
                    Results.Clear();
                    StatusText = mcmodMatches.Count == 0
                        ? "MC百科没有找到匹配的项目，请换个关键词。"
                        : "MC百科匹配到的项目没有英文名，无法在资源站检索。";
                    return;
                }

                // 抓一次项目页拿到 CurseForge / Modrinth slug，避免同名项目被一起改名。
                StatusText = "正在匹配 MC百科项目链接…";
                mcmodLinks = await _stack.Mcmod
                    .GetProjectLinksAsync(mcmodMatch, cts.Token)
                    .ConfigureAwait(true);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                query = mcmodMatch.EnglishName;
                mcmodMatched = true;
            }

            if (source == ResourceSource.Modrinth)
            {
                var page = await _stack.Modrinth.SearchAsync(
                    _kind,
                    query,
                    gameVersion,
                    SelectedSort?.ModrinthIndex ?? "relevance",
                    _loaderName,
                    BuildExtraFacets(),
                    _pageIndex,
                    PageSize,
                    cts.Token);

                if (cts.IsCancellationRequested)
                {
                    return;
                }

                _totalCount = page.TotalCount;
                _totalPages = page.TotalPages;

                var mcmodTitleApplied = false;
                foreach (var project in page.Projects)
                {
                    var row = DownloadProjectRow.FromModrinth(project);
                    if (!mcmodTitleApplied)
                    {
                        mcmodTitleApplied = ApplyMcmodTitle(
                            row, project.Name, project.Slug, ResourceSource.Modrinth, mcmodMatch, mcmodLinks);
                    }

                    Results.Add(row);
                    _ = LoadIconAsync(row, cts.Token);
                }

                StatusText = page.Projects.Count == 0
                    ? "没有找到结果，换个关键词或把游戏版本切到「全部」试试。"
                    : $"共 {_totalCount} 个结果。" + (mcmodMatched ? $"（MC百科匹配：{query}）" : string.Empty);
            }
            else
            {
                var categoryIds = FilterSections
                    .SelectMany(section => section.Options)
                    .Where(option => option.IsSelected && option.CurseForgeCategoryId > 0)
                    .Select(option => option.CurseForgeCategoryId)
                    .Distinct()
                    .ToList();
                var modLoaderType = FilterSections
                    .SelectMany(section => section.Options)
                    .FirstOrDefault(option => option.IsSelected && option.CurseForgeLoaderType > 0)
                    ?.CurseForgeLoaderType ?? 0;

                var page = await _stack.CurseForge.SearchAsync(
                    _kind,
                    query,
                    gameVersion,
                    SelectedSort?.CurseForgeSort ?? CurseForgeSort.Popularity,
                    categoryIds,
                    modLoaderType,
                    _pageIndex,
                    PageSize,
                    cts.Token);

                if (cts.IsCancellationRequested)
                {
                    return;
                }

                _totalCount = page.TotalCount;
                _totalPages = page.TotalPages;

                var mcmodTitleApplied = false;
                foreach (var project in page.Projects)
                {
                    var row = DownloadProjectRow.FromCurseForge(project);
                    if (!mcmodTitleApplied)
                    {
                        mcmodTitleApplied = ApplyMcmodTitle(
                            row, project.Name, project.Slug, ResourceSource.CurseForge, mcmodMatch, mcmodLinks);
                    }

                    Results.Add(row);
                    _ = LoadIconAsync(row, cts.Token);
                }

                StatusText = page.Projects.Count == 0
                    ? "没有找到结果，换个关键词或把游戏版本切到「全部」试试。"
                    : $"共 {_totalCount} 个结果。" + (mcmodMatched ? $"（MC百科匹配：{query}）" : string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(_searchCts, cts))
            {
                return;
            }

            _stack.Log.Warn($"{(source == ResourceSource.Modrinth ? "Modrinth" : "CurseForge")} 检索失败", ex);
            StatusText = "检索失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                IsBusy = false;
                _searchCts = null;
            }

            cts.Dispose();
            OnPropertyChanged(nameof(PageText));
            OnPropertyChanged(nameof(CanPage));
            _previousPageCommand.RaiseCanExecuteChanged();
            _nextPageCommand.RaiseCanExecuteChanged();
        }
    }

    // 同名项目很多，只按 MC百科给出的 slug 精确匹配；拿不到链接时只认第一个完全同名项目。
    private static bool ApplyMcmodTitle(
        DownloadProjectRow row,
        string projectName,
        string projectSlug,
        ResourceSource source,
        McmodSearchItem? match,
        McmodProjectLinks links)
    {
        if (match is null)
        {
            return false;
        }

        if (links.HasAnySlug)
        {
            var expectedSlug = source == ResourceSource.Modrinth
                ? links.ModrinthSlug
                : links.CurseForgeSlug;

            if (!string.IsNullOrWhiteSpace(expectedSlug)
                && string.Equals(projectSlug, expectedSlug, StringComparison.OrdinalIgnoreCase))
            {
                row.Name = match.Title;
                return true;
            }

            return false;
        }

        if (NamesEqual(projectName, match.EnglishName))
        {
            row.Name = match.Title;
            return true;
        }

        return false;
    }

    private static bool NamesEqual(string left, string right) =>
        string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.Ordinal);

    private static string NormalizeName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    // 详情页只在用户主动打开时补一次中文名，优先复用搜索结果缓存。
    private void StartLocalizeDetailName(ResourceProjectSummary project)
    {
        CancelDetailLocalizeRequest();
        var cts = new CancellationTokenSource();
        lock (_detailLocalizeLock)
        {
            _detailLocalizeCts = cts;
        }

        var version = Volatile.Read(ref _detailLocalizeVersion);
        _ = LocalizeDetailNameAsync(project, cts, version);
    }

    private void CancelDetailLocalizeRequest()
    {
        Interlocked.Increment(ref _detailLocalizeVersion);
        CancellationTokenSource? previous;
        lock (_detailLocalizeLock)
        {
            previous = _detailLocalizeCts;
            _detailLocalizeCts = null;
        }

        // 令牌交给原任务在 finally 里释放，避免后台仍在使用时提前 Dispose。
        CancelQuietly(previous);
    }

    private async Task LocalizeDetailNameAsync(ResourceProjectSummary project, CancellationTokenSource cts, int version)
    {
        try
        {
            if (!_stack.Mcmod.TryGetCached(project.Name, out var items))
            {
                items = await _stack.Mcmod.SearchAsync(project.Name, cts.Token).ConfigureAwait(true);
            }

            var match = items.FirstOrDefault(item =>
                item.EnglishName.Length > 0 && NamesEqual(project.Name, item.EnglishName));

            // 用户可能已经切到别的项目，标题被改过就不要再覆盖。
            if (match is not null && version == Volatile.Read(ref _detailLocalizeVersion) && DetailName == project.Name)
            {
                DetailName = match.Title;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 这是 fire-and-forget 调用：网络异常漏出去会变成未观察任务，也不能让标题一直无提示。
            if (version == Volatile.Read(ref _detailLocalizeVersion))
            {
                _stack.Log.Warn("补全项目中文名失败", ex);
            }
        }
        finally
        {
            lock (_detailLocalizeLock)
            {
                if (ReferenceEquals(_detailLocalizeCts, cts))
                {
                    _detailLocalizeCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private async Task LoadIconAsync(DownloadProjectRow row, CancellationToken ct)
    {
        var url = row.IconUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            var bytes = await _stack.Downloader.GetBytesAsync(url!, ct).ConfigureAwait(false);
            var image = DecodeImage(bytes);
            if (image is null)
            {
                return;
            }

            UiThread.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    row.Icon = image;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _stack.Log.Trace($"加载项目图标失败：{url}");
        }
    }

    private async Task LoadDependencyIconAsync(DownloadDependencyRow row, string url, CancellationToken ct)
    {
        try
        {
            var bytes = await _stack.Downloader.GetBytesAsync(url, ct).ConfigureAwait(false);
            var image = DecodeImage(bytes);
            if (image is null)
            {
                return;
            }

            UiThread.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    row.Icon = image;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _stack.Log.Trace($"加载前置项目图标失败：{url}");
        }
    }

    private void StartLoadDetailIcon(string? url)
    {
        CancelDetailIconRequest();
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_detailIconLock)
        {
            _detailIconCts = cts;
        }

        var version = Volatile.Read(ref _detailIconVersion);
        _ = LoadDetailIconAsync(url!, cts, version);
    }

    private void CancelDetailIconRequest()
    {
        Interlocked.Increment(ref _detailIconVersion);
        CancellationTokenSource? previous;
        lock (_detailIconLock)
        {
            previous = _detailIconCts;
            _detailIconCts = null;
        }

        // 令牌交给原任务在 finally 里释放，避免后台仍在使用时提前 Dispose。
        CancelQuietly(previous);
    }

    // 后台任务可能刚好在 finally 里释放了 CTS，界面线程再取消时忽略 ObjectDisposedException。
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
        }
    }

    private async Task LoadDetailIconAsync(string url, CancellationTokenSource cts, int version)
    {
        try
        {
            var bytes = await _stack.Downloader.GetBytesAsync(url, cts.Token).ConfigureAwait(false);
            var image = DecodeImage(bytes);
            if (image is null)
            {
                return;
            }

            UiThread.Post(() =>
            {
                // 切换项目后旧图标任务不能再回写共享的 DetailIcon。
                if (version == Volatile.Read(ref _detailIconVersion))
                {
                    DetailIcon = image;
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (version == Volatile.Read(ref _detailIconVersion))
            {
                _stack.Log.Trace($"加载项目图标失败：{url}");
            }
        }
        finally
        {
            lock (_detailIconLock)
            {
                if (ReferenceEquals(_detailIconCts, cts))
                {
                    _detailIconCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private static ImageSource? DecodeImage(byte[] bytes)
    {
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
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or IOException or FileFormatException)
        {
            return null;
        }
    }

    private async Task OpenDetailAsync(DownloadProjectRow? row)
    {
        if (row is null || IsBusy)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        StartDetailRequest(cts);

        IsBusy = true;
        _detailHistory.Clear();
        DetailStatusText = "正在获取项目信息…";

        try
        {
            ResourceProjectSummary? project = null;

            if (!string.IsNullOrWhiteSpace(row.ModrinthId))
            {
                project = await _stack.Modrinth
                    .GetProjectAsync(row.ModrinthId!, cts.Token)
                    .ConfigureAwait(true);
            }
            else if (row.CurseForgeId > 0)
            {
                var curseForgeProject = await _stack.CurseForge
                    .GetProjectAsync(row.CurseForgeId, cts.Token)
                    .ConfigureAwait(true);

                project = ToSummary(curseForgeProject);
            }

            if (project is null || cts.IsCancellationRequested)
            {
                if (IsCurrentDetailRequest(cts))
                {
                    DetailStatusText = "无法获取项目信息。";
                }

                return;
            }

            await LoadProjectAsync(
                project,
                pushHistory: false,
                localizeName: true,
                cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("获取项目详情失败", ex);
            if (IsCurrentDetailRequest(cts))
            {
                DetailStatusText = "获取项目详情失败：" + ex.Message;
            }
        }
        finally
        {
            if (ClearDetailRequest(cts))
            {
                IsBusy = false;
            }

            cts.Dispose();
        }
    }

    private async Task LoadProjectAsync(
        ResourceProjectSummary project,
        bool pushHistory,
        bool localizeName,
        CancellationToken ct)
    {
        PrepareDetail(project);

        if (localizeName)
        {
            StartLocalizeDetailName(project);
        }

        try
        {
            var versions = project.Source == ResourceSource.Modrinth
                ? await _stack.Modrinth.GetVersionInfosAsync(project.ModrinthId!, _kind, ct).ConfigureAwait(true)
                : await _stack.CurseForge.GetVersionInfosAsync(project.CurseForgeId, _kind, ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (pushHistory && _currentDetail is not null)
            {
                _detailHistory.Push(_currentDetail);
            }

            _currentDetail = new DetailSnapshot { Project = project, Versions = versions };
            RenderVersions(versions);

            DetailStatusText = versions.Count == 0
                ? "该项目没有可下载的文件，换一个项目试试。"
                : $"共 {versions.Count} 个版本，点击任意版本开始下载。";

            StartLoadDetailIcon(project.IconUrl);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            _stack.Log.Warn("获取版本列表失败", ex);
            DetailStatusText = "获取版本列表失败：" + ex.Message;
        }
    }

    private void PrepareDetail(ResourceProjectSummary project)
    {
        CancelDetailIconRequest();
        CancelDetailLocalizeRequest();

        DetailName = project.Name;
        DetailSummary = project.Summary;
        DetailCategories = project.Categories;
        DetailMetaText = BuildMetaText(project);
        DetailIcon = null;

        RecommendedVersions.Clear();
        VersionGroups.Clear();
        HasRecommended = false;
        RecommendedHeader = string.IsNullOrWhiteSpace(_gameVersion)
            ? "推荐版本"
            : "推荐版本 - Minecraft " + _gameVersion;
        DetailStatusText = "正在获取版本列表…";

        IsSearchMode = false;
    }

    private void RenderVersions(IReadOnlyList<ResourceVersionInfo> versions)
    {
        RecommendedVersions.Clear();
        HasRecommended = false;

        var recommended = ResourceVersionCatalog.PickRecommended(versions, _kind, _gameVersion, _loaderName);
        if (recommended is not null)
        {
            RecommendedVersions.Add(new DownloadVersionRow { Version = recommended });
            HasRecommended = true;
        }

        VersionGroups.Clear();

        var anyExpanded = false;
        foreach (var group in ResourceVersionCatalog.GroupByGameVersion(versions))
        {
            var expanded = string.Equals(group.GameVersion, _gameVersion, StringComparison.OrdinalIgnoreCase);
            anyExpanded |= expanded;

            DownloadVersionGroup? row = null;
            row = new DownloadVersionGroup
            {
                Header = "Minecraft " + group.GameVersion,
                CountText = group.Versions.Count + " 个版本",
                Versions = group.Versions
                    .Select(version => new DownloadVersionRow { Version = version })
                    .ToList(),
                IsExpanded = expanded,
                ToggleCommand = new RelayCommand(() => row!.IsExpanded = !row.IsExpanded),
            };

            VersionGroups.Add(row);
        }

        // 当前实例版本不在支持列表里就展开最近一组，免得一屏全是折叠条。
        if (!anyExpanded && VersionGroups.Count > 0)
        {
            VersionGroups[0].IsExpanded = true;
        }
    }

    private void GoBack()
    {
        IsVersionDialogOpen = false;
        IsFileNameDialogOpen = false;

        // 这里会换掉 _detailCts，旧请求的 finally 因引用不匹配会跳过复位，
        // 不先手动收尾 IsBusy 会永远停在 true；但下载还在跑时不能替它复位。
        CancelDetailRequest();
        if (!IsDownloading)
        {
            IsBusy = false;
        }

        if (_detailHistory.Count == 0)
        {
            ResetDetail();
            IsSearchMode = true;
            return;
        }

        var snapshot = _detailHistory.Pop();
        _currentDetail = snapshot;

        PrepareDetail(snapshot.Project);
        RenderVersions(snapshot.Versions);
        DetailStatusText = $"共 {snapshot.Versions.Count} 个版本，点击任意版本开始下载。";
        StartLoadDetailIcon(snapshot.Project.IconUrl);
    }

    private void StartDetailRequest(CancellationTokenSource cts)
    {
        CancellationTokenSource? previous;
        lock (_detailLock)
        {
            previous = _detailCts;
            _detailCts = cts;
        }

        CancelQuietly(previous);
    }

    private bool IsCurrentDetailRequest(CancellationTokenSource cts)
    {
        lock (_detailLock)
        {
            return ReferenceEquals(_detailCts, cts);
        }
    }

    private bool ClearDetailRequest(CancellationTokenSource cts)
    {
        lock (_detailLock)
        {
            if (!ReferenceEquals(_detailCts, cts))
            {
                return false;
            }

            _detailCts = null;
            return true;
        }
    }

    private void CancelDetailRequest()
    {
        CancellationTokenSource? previous;
        lock (_detailLock)
        {
            previous = _detailCts;
            _detailCts = null;
        }

        // 令牌可能仍被在途请求持有，Dispose 交给拥有它的任务在 finally 里执行。
        CancelQuietly(previous);
    }

    private void ResetDetail()
    {
        CancelDetailRequest();
        CancelDetailIconRequest();
        CancelDetailLocalizeRequest();

        // 检索页和详情页共用 IsBusy，旧请求已经放弃，得手动清。
        IsBusy = false;
        _detailHistory.Clear();
        _currentDetail = null;
        RecommendedVersions.Clear();
        VersionGroups.Clear();
        HasRecommended = false;
        DetailName = string.Empty;
        DetailSummary = string.Empty;
        DetailMetaText = string.Empty;
        DetailStatusText = string.Empty;
        DetailCategories = Array.Empty<string>();
        DetailIcon = null;
        RequiredDependencies.Clear();
        OptionalDependencies.Clear();
        OnPropertyChanged(nameof(HasRequiredDependencies));
        OnPropertyChanged(nameof(HasOptionalDependencies));
    }

    private static string BuildMetaText(ResourceProjectSummary project)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(project.Author))
        {
            parts.Add("作者：" + project.Author);
        }

        if (project.DownloadCount > 0)
        {
            parts.Add(project.DownloadText + " 次下载");
        }

        return parts.Count == 0
            ? (project.Source == ResourceSource.Modrinth ? "Modrinth 项目" : "CurseForge 项目")
            : string.Join(" · ", parts);
    }

    private static ResourceProjectSummary ToSummary(CurseForgeProject project) => new()
    {
        Source = ResourceSource.CurseForge,
        CurseForgeId = project.Id,
        Name = project.Name,
        Summary = project.Summary,
        IconUrl = project.LogoUrl,
        Author = project.Author,
        Categories = project.Categories,
        DownloadCount = project.DownloadCount,
        WebsiteUrl = project.WebsiteUrl,
    };

    private void SelectVersion(DownloadVersionRow? row)
    {
        if (row is null)
        {
            return;
        }

        // 换版本时先取消上一次前置解析，否则旧请求会继续占用忙碌状态并回写新对话框。
        CancelResolveDependencies();

        DialogVersion = row;
        _pendingVersion = row.Version;
        VersionDialogTitle = ResourceRepository.DisplayName(_kind) + "下载 - " + row.Name;
        VersionDialogMeta = row.DateText
                            + (row.HasLoaderText ? " · " + row.LoaderText : string.Empty);
        VersionDialogStatus = row.Version.Dependencies.Count == 0
            ? string.Empty
            : "正在获取前置内容…";

        RequiredDependencies.Clear();
        OptionalDependencies.Clear();
        OnPropertyChanged(nameof(HasRequiredDependencies));
        OnPropertyChanged(nameof(HasOptionalDependencies));

        IsVersionDialogOpen = true;
        _installCommand.RaiseCanExecuteChanged();
        _downloadToFolderCommand.RaiseCanExecuteChanged();

        if (row.Version.Dependencies.Count > 0)
        {
            _ = ResolveDependenciesAsync(row.Version);
        }
    }

    private async Task ResolveDependenciesAsync(ResourceVersionInfo version)
    {
        _resolveCts?.Cancel();
        var cts = new CancellationTokenSource();
        _resolveCts = cts;
        IsResolvingDependencies = true;

        try
        {
            var dependencies = version.Dependencies;

            if (version.Source == ResourceSource.Modrinth)
            {
                var ids = dependencies
                    .Select(dependency => dependency.ModrinthProjectId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var projects = await _stack.Modrinth.GetProjectsAsync(ids, cts.Token).ConfigureAwait(true);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                var map = projects
                    .Where(project => !string.IsNullOrWhiteSpace(project.ModrinthId))
                    .ToDictionary(project => project.ModrinthId!, StringComparer.OrdinalIgnoreCase);

                foreach (var dependency in dependencies)
                {
                    if (dependency.ModrinthProjectId is { } id
                        && map.TryGetValue(id, out var project))
                    {
                        dependency.Project = project;
                    }
                }
            }
            else
            {
                var ids = dependencies
                    .Select(dependency => dependency.CurseForgeProjectId)
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();

                var projects = await _stack.CurseForge.GetProjectsAsync(ids, cts.Token).ConfigureAwait(true);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                var map = projects.ToDictionary(project => project.Id);

                foreach (var dependency in dependencies)
                {
                    if (dependency.CurseForgeProjectId > 0
                        && map.TryGetValue(dependency.CurseForgeProjectId, out var project))
                    {
                        dependency.Project = ToSummary(project);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("获取前置内容失败", ex);

            if (ReferenceEquals(_resolveCts, cts)
                && IsVersionDialogOpen
                && DialogVersion is not null
                && ReferenceEquals(DialogVersion.Version, version))
            {
                VersionDialogStatus = "前置内容获取失败：" + ex.Message;
            }
        }
        finally
        {
            // 只有当前请求能复位共享状态，被取消/被替换的旧请求别把新请求的忙碌标记清掉
            var isCurrent = ReferenceEquals(_resolveCts, cts);
            if (isCurrent)
            {
                _resolveCts = null;
                IsResolvingDependencies = false;
            }

            cts.Dispose();

            if (isCurrent
                && IsVersionDialogOpen
                && DialogVersion is not null
                && ReferenceEquals(DialogVersion.Version, version))
            {
                BuildDependencyRows(version);
            }
        }
    }

    private void BuildDependencyRows(ResourceVersionInfo version)
    {
        RequiredDependencies.Clear();
        OptionalDependencies.Clear();

        foreach (var dependency in version.Dependencies)
        {
            var row = new DownloadDependencyRow { Dependency = dependency };
            var target = dependency.Kind == ResourceDependencyKind.Required
                ? RequiredDependencies
                : OptionalDependencies;

            target.Add(row);

            if (dependency.Project?.IconUrl is { Length: > 0 } url)
            {
                _ = LoadDependencyIconAsync(row, url, CancellationToken.None);
            }
        }

        OnPropertyChanged(nameof(HasRequiredDependencies));
        OnPropertyChanged(nameof(HasOptionalDependencies));

        if (VersionDialogStatus.StartsWith("正在获取前置内容", StringComparison.Ordinal))
        {
            VersionDialogStatus = string.Empty;
        }

        _openDependencyCommand.RaiseCanExecuteChanged();
    }

    private async Task OpenDependencyAsync(DownloadDependencyRow? row)
    {
        if (row?.Dependency.Project is not { } project || IsBusy)
        {
            return;
        }

        IsVersionDialogOpen = false;
        IsFileNameDialogOpen = false;

        var cts = new CancellationTokenSource();
        StartDetailRequest(cts);

        IsBusy = true;

        try
        {
            await LoadProjectAsync(project, pushHistory: true, localizeName: false, cts.Token).ConfigureAwait(true);
        }
        finally
        {
            if (ClearDetailRequest(cts))
            {
                IsBusy = false;
            }

            cts.Dispose();
        }
    }

    private void CancelResolveDependencies()
    {
        var previous = _resolveCts;
        _resolveCts = null;
        // 旧任务的令牌由它自己在 finally 里释放；这里只取消并复位状态。
        previous?.Cancel();

        // 旧请求的 finally 会因引用不匹配跳过复位，这里不手动清会永远卡在「解析中」
        IsResolvingDependencies = false;
    }

    private void CancelVersionDialog()
    {
        IsVersionDialogOpen = false;
        IsFileNameDialogOpen = false;
        CancelResolveDependencies();

        // 取消详情对话框时如果正在下载，要真正停掉下载，不能只关界面
        if (IsDownloading)
        {
            _downloadCts?.Cancel();
        }
    }

    private void InstallToInstance()
    {
        if (_pendingVersion is null)
        {
            return;
        }

        if (_kind is ResourceKind.World or ResourceKind.Modpack)
        {
            _ = DownloadSelectedAsync(null);
            return;
        }

        FileNameInput = Path.GetFileName(_pendingVersion.File.FileName);
        IsFileNameDialogOpen = true;
        ValidateFileName();
    }

    private void ValidateFileName()
    {
        var name = (FileNameInput ?? string.Empty).Trim();

        if (name.Length == 0)
        {
            FileNameError = "请输入文件名";
            CanConfirmFileName = false;
            return;
        }

        if (!PathUtil.IsValidFileName(name))
        {
            FileNameError = "文件名包含非法字符";
            CanConfirmFileName = false;
            return;
        }

        var directory = ResourceRepository.GetDirectory(_instanceDirectory, _kind);
        var exists = File.Exists(Path.Combine(directory, name))
                     || File.Exists(Path.Combine(directory, name + ResourceRepository.DisabledSuffix));

        if (exists)
        {
            FileNameError = "该名称已存在";
            CanConfirmFileName = false;
            return;
        }

        FileNameError = string.Empty;
        CanConfirmFileName = _pendingVersion is not null;
    }

    private async Task ConfirmFileNameAsync()
    {
        if (!CanConfirmFileName || _pendingVersion is null)
        {
            return;
        }

        var fileName = FileNameInput.Trim();
        IsFileNameDialogOpen = false;
        await DownloadSelectedAsync(fileName).ConfigureAwait(true);
    }

    private void DownloadToFolder()
    {
        if (_pendingVersion is null)
        {
            return;
        }

        var initial = ResourceRepository.GetDirectory(_instanceDirectory, _kind);
        var dialog = new OpenFolderDialog
        {
            Title = "选择下载目录",
            Multiselect = false,
            InitialDirectory = Directory.Exists(initial) ? initial : _instanceDirectory,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _ = DownloadToFolderAsync(dialog.FolderName);
    }

    private async Task DownloadSelectedAsync(string? targetFileName)
    {
        if (_pendingVersion is null)
        {
            return;
        }

        var version = _pendingVersion;

        _downloadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;

        IsBusy = true;
        IsDownloading = true;
        DownloadProgress = 0;
        DownloadSpeedText = string.Empty;
        _downloadRows.Clear();
        VersionDialogStatus = "正在准备下载…";

        try
        {
            var result = await _stack.ResourceDownloads.DownloadAsync(
                new ResourceDownloadRequest
                {
                    Kind = _kind,
                    File = version.File,
                    InstanceDirectory = _instanceDirectory,
                    TargetFileName = targetFileName,
                },
                new Progress<InstallProgress>(progress =>
                {
                    DownloadProgress = progress.Total > 0
                        ? (double)progress.Completed / progress.Total
                        : 0;
                    DownloadSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
                    _downloadRows.Update(progress.ActiveFiles);
                    VersionDialogStatus = progress.Stage;
                }),
                cts.Token).ConfigureAwait(true);

            if (result.Success)
            {
                DownloadProgress = 1;
                var installedName = Path.GetFileName(result.InstalledPath ?? string.Empty);
                _stack.Log.Info($"下载 {ResourceRepository.DisplayName(_kind)}：{installedName}");
                ResourceDownloaded?.Invoke();

                if (_kind == ResourceKind.Modpack && result.InstalledPath is { Length: > 0 } archive)
                {
                    ModpackDownloaded?.Invoke(archive);
                    Close();
                }
                else
                {
                    IsVersionDialogOpen = false;
                    IsFileNameDialogOpen = false;
                    var message = installedName.Length == 0
                        ? "安装完成，可继续下载其它资源。"
                        : $"已安装 {installedName}，可继续下载其它资源。";
                    StatusText = message;
                    DetailStatusText = message;

                    if (_kind == ResourceKind.Mod
                        && version.Dependencies.Any(dependency =>
                            dependency.Kind == ResourceDependencyKind.Required))
                    {
                        _ = SuggestMissingDependenciesAsync(result.InstalledPath);
                    }
                }
            }
            else
            {
                VersionDialogStatus = result.Error ?? "下载失败。";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Error("下载资源失败", ex);
            VersionDialogStatus = "下载失败：" + ex.Message;
        }
        finally
        {
            // 只有当前请求能复位共享状态，被取消的旧请求别把新任务的行和忙碌标记清掉。
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
                DownloadSpeedText = string.Empty;
                _downloadRows.Clear();
                IsBusy = false;
                IsDownloading = false;
            }

            cts.Dispose();
        }
    }

    private async Task DownloadToFolderAsync(string folder)
    {
        if (_pendingVersion is null)
        {
            return;
        }

        var version = _pendingVersion;

        _downloadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;

        IsBusy = true;
        IsDownloading = true;
        DownloadProgress = 0;
        DownloadSpeedText = string.Empty;
        _downloadRows.Clear();
        VersionDialogStatus = "正在准备下载…";

        try
        {
            var result = await _stack.ResourceDownloads.DownloadToFolderAsync(
                version.File,
                folder,
                new Progress<InstallProgress>(progress =>
                {
                    DownloadProgress = progress.Total > 0
                        ? (double)progress.Completed / progress.Total
                        : 0;
                    DownloadSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
                    _downloadRows.Update(progress.ActiveFiles);
                    VersionDialogStatus = progress.Stage;
                }),
                cts.Token).ConfigureAwait(true);

            if (result.Success)
            {
                DownloadProgress = 1;
                IsVersionDialogOpen = false;
                DetailStatusText = "已下载到：" + result.InstalledPath;
            }
            else
            {
                VersionDialogStatus = result.Error ?? "下载失败。";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Error("下载资源到指定目录失败", ex);
            VersionDialogStatus = "下载失败：" + ex.Message;
        }
        finally
        {
            // 只有当前请求能复位共享状态，被取消的旧请求别把新任务的行和忙碌标记清掉。
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
                DownloadSpeedText = string.Empty;
                _downloadRows.Clear();
                IsBusy = false;
                IsDownloading = false;
            }

            cts.Dispose();
        }
    }

    private async Task SuggestMissingDependenciesAsync(string? installedPath)
    {
        if (!IsOpen || _kind != ResourceKind.Mod || _instanceDirectory.Length == 0 || IsDependencyPromptOpen)
        {
            return;
        }

        _dependencyCheckCts?.Cancel();
        var cts = new CancellationTokenSource();
        _dependencyCheckCts = cts;
        StatusText = "正在检查前置模组…";

        try
        {
            var installed = await _stack.ResourceDependencies
                .InspectInstalledModsAsync(
                    _instanceDirectory,
                    _stack.Config.Settings.DefaultContentSource,
                    cts.Token)
                .ConfigureAwait(true);

            var seeds = installedPath is { Length: > 0 }
                        && installed.DependenciesByPath.TryGetValue(installedPath, out var installedDependencies)
                ? installedDependencies
                : installed.RequiredDependencies;

            var missing = await _stack.ResourceDependencies
                .FindMissingAsync(
                    installed,
                    seeds,
                    _gameVersion,
                    _loaderName,
                    cts.Token)
                .ConfigureAwait(true);

            if (cts.IsCancellationRequested || !IsOpen)
            {
                return;
            }

            if (missing.Count == 0)
            {
                StatusText = "前置模组已齐全。";
                return;
            }

            MissingDependencies.Clear();
            foreach (var dependency in missing)
            {
                MissingDependencies.Add(new MissingDependencyRow(
                    dependency,
                    () => _installMissingDependenciesCommand.RaiseCanExecuteChanged()));
            }

            DependencyPromptText = $"检测到 {missing.Count} 个必需的模组前置尚未安装，是否一并安装？";
            DependencyStatus = string.Empty;
            DependencyProgress = 0;
            StatusText = $"发现 {missing.Count} 个缺失的前置模组。";
            IsDependencyPromptOpen = true;
            _installMissingDependenciesCommand.RaiseCanExecuteChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Warn("检查前置模组失败", ex);
            StatusText = "前置检测失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_dependencyCheckCts, cts))
            {
                _dependencyCheckCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task InstallMissingDependenciesAsync()
    {
        var rows = MissingDependencies.Where(row => row.IsSelected).ToList();
        if (rows.Count == 0 || IsDependencyInstalling)
        {
            return;
        }

        _dependencyInstallCts?.Cancel();
        var cts = new CancellationTokenSource();
        _dependencyInstallCts = cts;

        IsDependencyInstalling = true;
        DependencyProgress = 0;
        DependencyStatus = "正在安装前置模组…";

        var succeeded = 0;
        var failures = new List<string>();

        try
        {
            var progress = new Progress<InstallProgress>(value =>
            {
                DependencyProgress = value.Fraction;
                DependencyStatus = value.Stage;
            });

            foreach (var row in rows)
            {
                var dependency = row.Dependency;

                var result = await _stack.ResourceDownloads.DownloadAsync(
                    new ResourceDownloadRequest
                    {
                        Kind = ResourceKind.Mod,
                        File = dependency.File,
                        InstanceDirectory = _instanceDirectory,
                    },
                    progress,
                    cts.Token).ConfigureAwait(true);

                if (result.Success)
                {
                    succeeded++;
                    MissingDependencies.Remove(row);
                }
                else
                {
                    failures.Add($"{dependency.Name}：{result.Error ?? "下载失败"}");
                }
            }

            if (failures.Count == 0)
            {
                IsDependencyPromptOpen = false;
                StatusText = $"已安装 {succeeded} 个前置模组。";
            }
            else
            {
                DependencyStatus =
                    $"已安装 {succeeded}/{rows.Count} 个；失败：{string.Join("；", failures)}";
            }

            ResourceDownloaded?.Invoke();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Error("安装前置模组失败", ex);
            DependencyStatus = "安装失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_dependencyInstallCts, cts))
            {
                _dependencyInstallCts = null;
            }

            cts.Dispose();
            IsDependencyInstalling = false;
        }
    }

    private void SkipDependencyPrompt()
    {
        IsDependencyPromptOpen = false;
        MissingDependencies.Clear();
    }

    private async Task DownloadAsync(DownloadProjectRow? row)
    {
        if (row is null || IsBusy || SelectedSource is null)
        {
            return;
        }

        var source = SelectedSource.Source;
        var gameVersion = string.Equals(SelectedGameVersion, AllVersions, StringComparison.Ordinal)
            ? null
            : SelectedGameVersion;

        IsBusy = true;
        IsDownloading = true;
        DownloadProgress = 0;
        DownloadSpeedText = string.Empty;
        _downloadRows.Clear();
        StatusText = $"正在获取 {row.Name} 的文件…";

        _downloadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;

        try
        {
            ResourceFile? file;
            if (source == ResourceSource.Modrinth)
            {
                file = row.ModrinthId is null
                    ? null
                    : await _stack.Modrinth.PickFileAsync(
                        row.ModrinthId, _kind, gameVersion, _loaderName, cts.Token);
            }
            else
            {
                var picked = await _stack.CurseForge.PickBestFileAsync(
                    row.CurseForgeId, _kind, gameVersion, _loaderName, cts.Token);
                file = picked is null ? null : ResourceFile.FromCurseForge(picked);
            }

            if (file is null)
            {
                StatusText = "没有找到适用于当前游戏版本 / 加载器的文件。";
                return;
            }

            var result = await _stack.ResourceDownloads.DownloadAsync(
                new ResourceDownloadRequest
                {
                    Kind = _kind,
                    File = file,
                    InstanceDirectory = _instanceDirectory,
                },
                new Progress<InstallProgress>(progress =>
                {
                    DownloadProgress = progress.Total > 0
                        ? (double)progress.Completed / progress.Total
                        : 0;
                    DownloadSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
                    _downloadRows.Update(progress.ActiveFiles);
                    StatusText = progress.Stage;
                }),
                cts.Token);

            if (result.Success)
            {
                DownloadProgress = 1;
                StatusText = $"已下载 {file.FileName}。";
                _stack.Log.Info($"下载 {ResourceRepository.DisplayName(_kind)}（{source}）：{file.FileName}");
                ResourceDownloaded?.Invoke();

                if (_kind == ResourceKind.Modpack && result.InstalledPath is { Length: > 0 } archive)
                {
                    ModpackDownloaded?.Invoke(archive);
                    Close();
                }
                else if (_kind == ResourceKind.Mod)
                {
                    _ = SuggestMissingDependenciesAsync(result.InstalledPath);
                }
            }
            else
            {
                StatusText = result.Error ?? "下载失败。";
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Error("下载资源失败", ex);
            StatusText = "下载失败：" + ex.Message;
        }
        finally
        {
            // 只有当前请求能复位共享状态，被取消的旧请求别把新任务的行和忙碌标记清掉。
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
                DownloadSpeedText = string.Empty;
                _downloadRows.Clear();
                IsBusy = false;
                IsDownloading = false;
            }

            cts.Dispose();
        }
    }
}
