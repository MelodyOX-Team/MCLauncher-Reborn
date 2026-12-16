using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;
using MCLauncher.Core.Utils;

namespace MCLauncher.App.ViewModels;

public sealed class GameFolderItem
{
    public required string Path { get; init; }

    public required string Name { get; init; }

    public bool IsBuiltIn { get; init; }

    public bool CanRemove => !IsBuiltIn;
}

public sealed class InstanceRowItem : ViewModelBase
{
    private bool _isCurrent;

    public required InstalledVersionInfo Info { get; init; }

    public required VersionsViewModel Owner { get; init; }

    public required ImageSource Icon { get; init; }

    public string Id => Info.Id;

    public string Display => Info.Display;

    public string Subtitle => Info.Subtitle;

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }
}

public sealed class LoaderCardItem : ViewModelBase
{
    private string _status = "不安装";
    private bool _isSelected;

    public required ModLoaderKind Kind { get; init; }

    public required string Title { get; init; }

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class InstallFileItem : ViewModelBase
{
    private double _progress;
    private string _detail = string.Empty;

    public InstallFileItem(string name)
    {
        Name = name;
        DisplayName = Path.GetFileName(name);
    }

    public string Name { get; }

    public string DisplayName { get; }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public string Detail
    {
        get => _detail;
        private set => SetProperty(ref _detail, value);
    }

    public void Update(long received, long total)
    {
        Progress = total > 0 ? Math.Clamp((double)received / total, 0d, 1d) : 0d;
        Detail = total > 0
            ? $"{FormatBytes(received)} / {FormatBytes(total)}"
            : FormatBytes(received);
    }

    public static string FormatBytes(double bytes)
    {
        var value = Math.Max(0, bytes);
        string[] units = { "B", "KB", "MB", "GB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} B" : $"{value:0.0} {units[unit]}";
    }

    public static string FormatSpeed(double bytesPerSecond) =>
        bytesPerSecond > 0 ? $"下载速度 {FormatBytes(bytesPerSecond)}/s" : string.Empty;
}

public sealed class ModpackPhaseItem : ViewModelBase
{
    private readonly DownloadFileRows _rows = new();
    private bool _isVisible;
    private double _progress;
    private string _statusText = string.Empty;
    private string _speedText = string.Empty;

    public ModpackPhaseItem(string title) => Title = title;

    public string Title { get; }

    public ObservableCollection<InstallFileItem> Files => _rows.Items;

    public bool HasFiles => _rows.Items.Count > 0;

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SpeedText
    {
        get => _speedText;
        private set
        {
            if (SetProperty(ref _speedText, value))
            {
                OnPropertyChanged(nameof(HasSpeed));
            }
        }
    }

    public bool HasSpeed => _speedText.Length > 0;

    public double BytesPerSecond { get; private set; }

    public void Reset()
    {
        Progress = 0;
        StatusText = string.Empty;
        SpeedText = string.Empty;
        BytesPerSecond = 0;
        _rows.Clear();
        OnPropertyChanged(nameof(HasFiles));
    }

    public void Update(InstallProgress progress)
    {
        Progress = progress.Fraction;
        StatusText = progress.Total > 0
            ? $"{progress.Stage} {progress.Completed}/{progress.Total}"
            : progress.Stage;
        SpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
        BytesPerSecond = progress.BytesPerSecond;
        _rows.Update(progress.ActiveFiles);
        OnPropertyChanged(nameof(HasFiles));
    }
}

public sealed class VersionsViewModel : ViewModelBase
{
    private readonly LauncherStack _stack;
    private readonly Action _openGlobalSettings;
    private readonly Action<string?> _openInstanceSettings;
    private readonly Action<string> _launchInstance;
    private readonly Action<string> _openInstanceManage;

    private readonly AsyncRelayCommand _installGameCommand;
    private readonly AsyncRelayCommand _installModpackCommand;
    private readonly AsyncRelayCommand _openInstallDialogCommand;
    private readonly AsyncRelayCommand _downloadModpackUrlCommand;

    private readonly List<InstalledVersionInfo> _allInstances = new();
    private IReadOnlyList<VersionManifestEntry> _allVersions = Array.Empty<VersionManifestEntry>();

    private GameFolderItem? _selectedFolder;
    private InstanceRowItem? _selectedInstance;
    private string _searchText = string.Empty;
    private string _statusText = "选择左侧游戏目录查看实例。";
    private double _progress;
    private string _progressSpeedText = string.Empty;
    private bool _isBusy;

    private bool _isInstallDialogOpen;
    private string _newInstanceName = string.Empty;
    private bool _instanceNameTouched;
    private bool _suppressNameTouch;
    private string? _selectedMinecraftVersion;
    private bool _includeReleases = true;
    private bool _includeSnapshots;
    private bool _includeAprilFools;
    private bool _includeOldVersions;
    private LoaderCardItem? _selectedLoaderCard;
    private LoaderVersionOption? _selectedLoaderVersion;
    private string _installStatus = string.Empty;
    private bool _isInstalling;
    private CancellationTokenSource? _installCts;
    private int _installSession;
    private double _installProgress;
    private string _installSpeedText = string.Empty;
    private readonly Dictionary<string, InstallFileItem> _installFileRows = new(StringComparer.Ordinal);
    private bool _isLoadingLoaderVersions;
    private int _loaderVersionRequest;

    private bool _isModpackDialogOpen;
    private bool _isModpackPickerOpen;
    private bool _isModpackUrlDialogOpen;
    private string _modpackPath = string.Empty;
    private ModpackInfo? _modpackInfo;
    private string _modpackTitle = string.Empty;
    private string _modpackDetail = string.Empty;
    private string _modpackNote = string.Empty;
    private string _modpackInstanceName = string.Empty;
    private string _modpackStatus = string.Empty;
    private bool _isModpackInstalling;
    private double _modpackProgress;
    private string _modpackUrl = string.Empty;
    private string _modpackUrlStatus = string.Empty;
    private bool _isModpackDownloading;
    private double _modpackDownloadProgress;
    private string _modpackDownloadSpeedText = string.Empty;
    private string _modpackSpeedText = string.Empty;
    private readonly DownloadFileRows _modpackRows = new();
    private CancellationTokenSource? _modpackDownloadCts;

    // 安装/确认框各有会话代号：关闭对话框或开始新会话后，旧任务的回写一律丢弃。
    private CancellationTokenSource? _modpackInstallCts;
    private int _modpackInstallSession;
    private int _modpackConfirmVersion;

    // 整合包并行安装：原版 / 加载器 / 整合包内容各自维护独立进度。
    private bool _isParallelModpackInstall;
    private bool _acceptModpackProgress;
    private readonly ObservableCollection<string> _modpackFailures = new();
    private ModpackInstallState? _pendingModpackState;
    private bool _suppressStackChanged;

    // 安装中途失败时保留现场，用来「重试失败项」而不是重新建一个实例。
    private sealed class ModpackInstallState
    {
        public required string ArchivePath { get; init; }

        public required string InstanceId { get; init; }

        public required string InstanceDirectory { get; init; }

        public required GameVersionJson BaseVersion { get; init; }

        public required InstallOptions Options { get; init; }

        public required ModLoaderKind? LoaderKind { get; init; }

        public required string? LoaderVersion { get; init; }

        public required string LoaderLabel { get; init; }

        public GameVersionJson? LoaderProfile { get; set; }

        public bool GameDone { get; set; }

        public bool LoaderDone { get; set; }

        public bool ImportDone { get; set; }

        public bool InstanceCreated { get; set; }

        public ModpackImportResult? Import { get; set; }
    }

    public VersionsViewModel(
        LauncherStack stack,
        Action openGlobalSettings,
        Action<string?> openInstanceSettings,
        Action<string> launchInstance,
        Action<string> openInstanceManage)
    {
        _stack = stack;
        _openGlobalSettings = openGlobalSettings;
        _openInstanceSettings = openInstanceSettings;
        _launchInstance = launchInstance;
        _openInstanceManage = openInstanceManage;

        RefreshCommand = new RelayCommand(RefreshAll);
        AddFolderCommand = new RelayCommand(AddGameFolder);
        RemoveFolderCommand = new RelayCommand<GameFolderItem>(RemoveGameFolder);
        SetCurrentCommand = new RelayCommand<InstanceRowItem>(SetCurrent);
        DeleteCommand = new AsyncRelayCommand<InstanceRowItem>(DeleteInstanceAsync);
        OpenFolderCommand = new RelayCommand<InstanceRowItem>(OpenInstanceFolder);
        InstanceSettingsCommand = new RelayCommand<InstanceRowItem>(row =>
        {
            if (row is not null)
            {
                _openInstanceSettings(row.Id);
            }
        });
        LaunchRowCommand = new RelayCommand<InstanceRowItem>(LaunchInstance);
        ManageCommand = new RelayCommand<InstanceRowItem>(ManageInstance);
        CompleteInstanceCommand = new RelayCommand<InstanceRowItem>(row => _ = CompleteInstanceAsync(row));
        CleanupLibrariesCommand = new AsyncRelayCommand(CleanupLibrariesAsync);
        OpenGlobalSettingsCommand = new RelayCommand(_openGlobalSettings);
        OpenModpackCommand = new RelayCommand(OpenModpackPicker);
        OpenLocalModpackCommand = new AsyncRelayCommand(ImportLocalModpackAsync);
        OpenModpackUrlCommand = new RelayCommand(OpenModpackUrlDialog);
        BrowseModpackCommand = new RelayCommand(OpenModpackBrowser);
        SelectLoaderCommand = new RelayCommand<LoaderCardItem>(SelectLoader);
        CloseDialogsCommand = new RelayCommand(CloseDialogs);
        CancelInstallCommand = new RelayCommand(CancelInstallAndClose);

        Download = new ResourceDownloadViewModel(stack);
        Download.ModpackDownloaded += archive =>
            UiThread.Post(() => _ = ShowModpackConfirmAsync(archive));

        _openInstallDialogCommand = new AsyncRelayCommand(OpenInstallDialogAsync);
        OpenInstallCommand = _openInstallDialogCommand;
        _installGameCommand = new AsyncRelayCommand(InstallGameAsync, () => CanConfirmInstall);
        ConfirmInstallCommand = _installGameCommand;
        _installModpackCommand = new AsyncRelayCommand(InstallModpackAsync, () => CanConfirmModpack);
        ConfirmModpackCommand = _installModpackCommand;
        _downloadModpackUrlCommand = new AsyncRelayCommand(DownloadModpackFromUrlAsync, () => CanDownloadModpackUrl);
        DownloadModpackUrlCommand = _downloadModpackUrlCommand;

        foreach (var kind in new[] { ModLoaderKind.Forge, ModLoaderKind.NeoForge, ModLoaderKind.Fabric, ModLoaderKind.Quilt })
        {
            LoaderCards.Add(new LoaderCardItem { Kind = kind, Title = ModLoaderService.DisplayName(kind) });
        }

        ParallelPhases = new[] { GamePhase, LoaderPhase, ImportPhase };

        _stack.Changed += (_, _) =>
        {
            if (!_suppressStackChanged)
            {
                UiThread.Post(RefreshAll);
            }
        };

        RefreshAll();
    }

    public ObservableCollection<GameFolderItem> Folders { get; } = new();

    public ObservableCollection<InstanceRowItem> Instances { get; } = new();

    public GameFolderItem? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (!SetProperty(ref _selectedFolder, value) || value is null)
            {
                return;
            }

            if (LauncherStack.IsSameGameFolder(_stack.GameRoot, value.Path))
            {
                return;
            }

            _stack.Config.Settings.SelectedGameFolder = value.Path;
            _stack.Config.Save();
            RefreshInstances();
            NotifyChanged();
            StatusText = $"已切换到 {value.Name}";
        }
    }

    public InstanceRowItem? SelectedInstance
    {
        get => _selectedInstance;
        set
        {
            if (!SetProperty(ref _selectedInstance, value))
            {
                return;
            }

            if (value is not null)
            {
                // ApplyFilterCore 每次重建行都会重新赋值选中项，Id 没变就别反复写盘。
                if (!string.Equals(_stack.Config.Settings.SelectedInstanceId, value.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _stack.Config.Settings.SelectedInstanceId = value.Id;
                    _stack.Config.Save();
                }
            }

            foreach (var row in Instances)
            {
                row.IsCurrent = value is not null && row.Id == value.Id;
            }

            NotifyChanged();
        }
    }

    public bool HasInstances => Instances.Count > 0;

    public bool ShowEmptyHint => Instances.Count == 0;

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

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public string ProgressSpeedText
    {
        get => _progressSpeedText;
        private set => SetProperty(ref _progressSpeedText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public ObservableCollection<string> MinecraftVersions { get; } = new();

    public ObservableCollection<LoaderCardItem> LoaderCards { get; } = new();

    public ObservableCollection<LoaderVersionOption> LoaderVersions { get; } = new();

    public bool IsInstallDialogOpen
    {
        get => _isInstallDialogOpen;
        private set
        {
            if (SetProperty(ref _isInstallDialogOpen, value))
            {
                OnPropertyChanged(nameof(IsAnyDialogOpen));
            }
        }
    }

    public string NewInstanceName
    {
        get => _newInstanceName;
        set
        {
            if (!SetProperty(ref _newInstanceName, value))
            {
                return;
            }

            if (!_suppressNameTouch)
            {
                _instanceNameTouched = true;
            }
        }
    }

    public string? SelectedMinecraftVersion
    {
        get => _selectedMinecraftVersion;
        set
        {
            if (!SetProperty(ref _selectedMinecraftVersion, value) || value is null)
            {
                return;
            }

            if (!_instanceNameTouched)
            {
                SetDefaultInstanceName(DefaultInstanceName(value, _selectedLoaderCard?.Kind));
            }

            // 换了 Minecraft 版本，旧加载器版本肯定不适用，先清掉，别让确认安装时带进去。
            SelectedLoaderVersion = null;
            LoaderVersions.Clear();

            if (_selectedLoaderCard is not null)
            {
                _ = LoadLoaderVersionsAsync();
            }

            RaiseInstallState();
        }
    }

    public bool IncludeReleases
    {
        get => _includeReleases;
        set
        {
            if (SetProperty(ref _includeReleases, value)) BuildMinecraftVersionList();
        }
    }

    public bool IncludeSnapshots
    {
        get => _includeSnapshots;
        set
        {
            if (SetProperty(ref _includeSnapshots, value)) BuildMinecraftVersionList();
        }
    }

    public bool IncludeAprilFools
    {
        get => _includeAprilFools;
        set
        {
            if (SetProperty(ref _includeAprilFools, value)) BuildMinecraftVersionList();
        }
    }

    public bool IncludeOldVersions
    {
        get => _includeOldVersions;
        set
        {
            if (SetProperty(ref _includeOldVersions, value)) BuildMinecraftVersionList();
        }
    }

    public LoaderCardItem? SelectedLoaderCard
    {
        get => _selectedLoaderCard;
        private set
        {
            if (SetProperty(ref _selectedLoaderCard, value))
            {
                OnPropertyChanged(nameof(HasSelectedLoader));
                RaiseInstallState();
            }
        }
    }

    public bool HasSelectedLoader => _selectedLoaderCard is not null;

    public LoaderVersionOption? SelectedLoaderVersion
    {
        get => _selectedLoaderVersion;
        set
        {
            if (SetProperty(ref _selectedLoaderVersion, value))
            {
                if (_selectedLoaderCard is not null)
                {
                    _selectedLoaderCard.Status = value?.Display ?? "选择版本";
                }

                RaiseInstallState();
            }
        }
    }

    public string InstallStatus
    {
        get => _installStatus;
        private set => SetProperty(ref _installStatus, value);
    }

    public bool IsInstalling
    {
        get => _isInstalling;
        private set
        {
            if (SetProperty(ref _isInstalling, value))
            {
                RaiseInstallState();
            }
        }
    }

    public double InstallProgress
    {
        get => _installProgress;
        private set => SetProperty(ref _installProgress, value);
    }

    public ObservableCollection<InstallFileItem> InstallFiles { get; } = new();

    public string InstallSpeedText
    {
        get => _installSpeedText;
        private set => SetProperty(ref _installSpeedText, value);
    }

    public bool CanConfirmInstall =>
        !IsInstalling &&
        !_isLoadingLoaderVersions &&
        !string.IsNullOrWhiteSpace(SelectedMinecraftVersion) &&
        (_selectedLoaderCard is null || SelectedLoaderVersion is not null);

    public bool IsModpackDialogOpen
    {
        get => _isModpackDialogOpen;
        private set
        {
            if (SetProperty(ref _isModpackDialogOpen, value))
            {
                OnPropertyChanged(nameof(IsAnyDialogOpen));
            }
        }
    }

    public bool IsModpackPickerOpen
    {
        get => _isModpackPickerOpen;
        private set
        {
            if (SetProperty(ref _isModpackPickerOpen, value))
            {
                OnPropertyChanged(nameof(IsAnyDialogOpen));
            }
        }
    }

    public bool IsModpackUrlDialogOpen
    {
        get => _isModpackUrlDialogOpen;
        private set
        {
            if (SetProperty(ref _isModpackUrlDialogOpen, value))
            {
                OnPropertyChanged(nameof(IsAnyDialogOpen));
            }
        }
    }

    public string ModpackUrl
    {
        get => _modpackUrl;
        set
        {
            if (!SetProperty(ref _modpackUrl, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CanDownloadModpackUrl));
            _downloadModpackUrlCommand?.RaiseCanExecuteChanged();
        }
    }

    public string ModpackUrlStatus
    {
        get => _modpackUrlStatus;
        private set => SetProperty(ref _modpackUrlStatus, value);
    }

    public bool IsModpackDownloading
    {
        get => _isModpackDownloading;
        private set
        {
            if (SetProperty(ref _isModpackDownloading, value))
            {
                OnPropertyChanged(nameof(CanDownloadModpackUrl));
                _downloadModpackUrlCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public double ModpackDownloadProgress
    {
        get => _modpackDownloadProgress;
        private set => SetProperty(ref _modpackDownloadProgress, value);
    }

    public string ModpackDownloadSpeedText
    {
        get => _modpackDownloadSpeedText;
        private set => SetProperty(ref _modpackDownloadSpeedText, value);
    }

    public bool CanDownloadModpackUrl =>
        !IsModpackDownloading && !string.IsNullOrWhiteSpace(_modpackUrl);

    public string ModpackTitle
    {
        get => _modpackTitle;
        private set => SetProperty(ref _modpackTitle, value);
    }

    public string ModpackDetail
    {
        get => _modpackDetail;
        private set => SetProperty(ref _modpackDetail, value);
    }

    public string ModpackNote
    {
        get => _modpackNote;
        private set => SetProperty(ref _modpackNote, value);
    }

    public bool HasModpackNote => !string.IsNullOrWhiteSpace(_modpackNote);

    public string ModpackInstanceName
    {
        get => _modpackInstanceName;
        set => SetProperty(ref _modpackInstanceName, value);
    }

    public string ModpackStatus
    {
        get => _modpackStatus;
        private set => SetProperty(ref _modpackStatus, value);
    }

    public bool IsModpackInstalling
    {
        get => _isModpackInstalling;
        private set
        {
            if (SetProperty(ref _isModpackInstalling, value))
            {
                _installModpackCommand.RaiseCanExecuteChanged();
                // 确认按钮的 IsEnabled 直接绑定 CanConfirmModpack，必须一起刷新。
                OnPropertyChanged(nameof(CanConfirmModpack));
                OnPropertyChanged(nameof(IsModpackInstanceNameReadOnly));
            }
        }
    }

    public ObservableCollection<string> ModpackFailures => _modpackFailures;

    public bool HasModpackFailures => _modpackFailures.Count > 0;

    public bool IsModpackInstanceNameReadOnly => IsModpackInstalling || _pendingModpackState is not null;

    public string ModpackPrimaryText => _pendingModpackState is null ? "安装" : "重试失败项";

    public string ModpackCancelText => HasModpackFailures ? "忽略" : "取消";

    public double ModpackProgress
    {
        get => _modpackProgress;
        private set => SetProperty(ref _modpackProgress, value);
    }

    public string ModpackSpeedText
    {
        get => _modpackSpeedText;
        private set => SetProperty(ref _modpackSpeedText, value);
    }

    public ObservableCollection<InstallFileItem> ModpackFiles => _modpackRows.Items;

    public ModpackPhaseItem GamePhase { get; } = new("原版游戏文件");

    public ModpackPhaseItem LoaderPhase { get; } = new("模组加载器");

    public ModpackPhaseItem ImportPhase { get; } = new("整合包内容");

    public IReadOnlyList<ModpackPhaseItem> ParallelPhases { get; }

    public bool CanConfirmModpack =>
        !IsModpackInstalling &&
        _modpackInfo is not null &&
        _modpackInfo.Kind is not (ModpackKind.Unknown or ModpackKind.Rar) &&
        !string.IsNullOrWhiteSpace(_modpackInfo.GameVersion);

    public bool IsAnyDialogOpen =>
        IsInstallDialogOpen || IsModpackDialogOpen || IsModpackPickerOpen || IsModpackUrlDialogOpen;

    public ICommand RefreshCommand { get; }

    public ICommand AddFolderCommand { get; }

    public ICommand RemoveFolderCommand { get; }

    public ICommand SetCurrentCommand { get; }

    public ICommand DeleteCommand { get; }

    public ICommand OpenFolderCommand { get; }

    public ICommand InstanceSettingsCommand { get; }

    public ICommand LaunchRowCommand { get; }

    public ICommand ManageCommand { get; }

    public ICommand CompleteInstanceCommand { get; }

    public ICommand CleanupLibrariesCommand { get; }

    public ICommand OpenGlobalSettingsCommand { get; }

    public ICommand OpenInstallCommand { get; }

    public ICommand OpenModpackCommand { get; }

    public ICommand OpenLocalModpackCommand { get; }

    public ICommand OpenModpackUrlCommand { get; }

    public ICommand BrowseModpackCommand { get; }

    public ICommand DownloadModpackUrlCommand { get; }

    public ResourceDownloadViewModel Download { get; }

    public ICommand SelectLoaderCommand { get; }

    public ICommand CloseDialogsCommand { get; }

    public ICommand CancelInstallCommand { get; }

    public ICommand ConfirmInstallCommand { get; }

    public ICommand ConfirmModpackCommand { get; }

    public void RefreshAll()
    {
        RefreshFolders();
        RefreshInstances();
    }

    private void RefreshFolders()
    {
        var before = _stack.Config.Settings.GameFolders.Count;
        _stack.Config.EnsureKnownGameFolders(AppContext.BaseDirectory);
        if (_stack.Config.Settings.GameFolders.Count != before)
        {
            _stack.Config.Save();
        }

        var selectedPath = _stack.GameRoot;
        var launcherFolder = Path.Combine(AppContext.BaseDirectory, ".minecraft");

        Folders.Clear();

        foreach (var path in _stack.Config.Settings.GameFolders.Where(Directory.Exists))
        {
            var name = LauncherStack.IsSameGameFolder(path, launcherFolder)
                ? "当前文件夹"
                : LauncherStack.IsSameGameFolder(path, LauncherStack.OfficialGameFolder)
                    ? "官方启动器文件夹"
                    : new DirectoryInfo(path).Name;

            Folders.Add(new GameFolderItem
            {
                Path = path,
                Name = name,
                IsBuiltIn = LauncherStack.IsSameGameFolder(path, launcherFolder) ||
                            LauncherStack.IsSameGameFolder(path, LauncherStack.OfficialGameFolder),
            });
        }

        var selected = Folders.FirstOrDefault(folder => LauncherStack.IsSameGameFolder(folder.Path, selectedPath))
                       ?? Folders.FirstOrDefault();

        if (selected is not null && !LauncherStack.IsSameGameFolder(selected.Path, selectedPath))
        {
            _stack.Config.Settings.SelectedGameFolder = selected.Path;
            _stack.Config.Save();
        }

        SetProperty(ref _selectedFolder, selected, nameof(SelectedFolder));
    }

    private void RefreshInstances(string? selectId = null)
    {
        // 以配置里的当前实例为准；SelectedInstance 可能已被搜索过滤回退成别的行
        var previousId = selectId ?? _stack.Config.Settings.SelectedInstanceId ?? SelectedInstance?.Id;
        var currentId = _stack.Config.Settings.SelectedInstanceId;

        _allInstances.Clear();
        _allInstances.AddRange(_stack.GetInstalledVersions());

        ApplyFilterCore(previousId, currentId);
    }

    private void ApplyFilter()
    {
        // 过滤只影响可见行，不能顺手把「当前实例」改成被过滤后的第一个
        ApplyFilterCore(
            _stack.Config.Settings.SelectedInstanceId,
            _stack.Config.Settings.SelectedInstanceId);
    }

    private void ApplyFilterCore(string? selectedId, string? currentId)
    {
        var filter = SearchText.Trim();

        Instances.Clear();
        foreach (var info in _allInstances)
        {
            if (filter.Length > 0 &&
                !info.Display.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !info.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !(info.LoaderText?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                continue;
            }

            Instances.Add(new InstanceRowItem
            {
                Info = info,
                Owner = this,
                Icon = LoaderIcons.ForInstance(
                    _stack.Instances.Load(_stack.GameRoot, info.Id).IconPath,
                    info.LoaderName),
                IsCurrent = string.Equals(info.Id, currentId, StringComparison.OrdinalIgnoreCase),
            });
        }

        OnPropertyChanged(nameof(HasInstances));
        OnPropertyChanged(nameof(ShowEmptyHint));

        _selectedInstance = null;
        OnPropertyChanged(nameof(SelectedInstance));

        if (Instances.Count == 0)
        {
            return;
        }

        var target = Instances.FirstOrDefault(row =>
                         string.Equals(row.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                     ?? Instances.FirstOrDefault(row => row.IsCurrent)
                     ?? Instances[0];

        // 直接赋值而不是走 SelectedInstance setter：过滤回退不能写回 SelectedInstanceId，
        // 否则每次输入搜索词都会触发全局刷新并改掉当前实例。
        _selectedInstance = target;
        OnPropertyChanged(nameof(SelectedInstance));

        foreach (var row in Instances)
        {
            row.IsCurrent = string.Equals(row.Id, currentId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void NotifyChanged()
    {
        if (_suppressStackChanged)
        {
            return;
        }

        _suppressStackChanged = true;
        try
        {
            _stack.RaiseChanged();
        }
        finally
        {
            _suppressStackChanged = false;
        }
    }

    private void AddGameFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择游戏目录（.minecraft）",
            Multiselect = false,
        };

        if (Directory.Exists(_stack.GameRoot))
        {
            dialog.InitialDirectory = _stack.GameRoot;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!_stack.AddGameFolder(dialog.FolderName))
        {
            StatusText = "这个目录已经在列表里了。";
            return;
        }

        RefreshFolders();
        SelectedFolder = Folders.FirstOrDefault(folder =>
            LauncherStack.IsSameGameFolder(folder.Path, dialog.FolderName));
        StatusText = $"已添加游戏目录：{dialog.FolderName}";
    }

    private void RemoveGameFolder(GameFolderItem? folder)
    {
        if (folder is null)
        {
            return;
        }

        if (!_stack.RemoveGameFolder(folder.Path))
        {
            StatusText = "至少保留一个游戏目录。";
            return;
        }

        RefreshAll();
        StatusText = $"已从列表移除：{folder.Name}";
    }

    private void SetCurrent(InstanceRowItem? row)
    {
        if (row is null)
        {
            return;
        }

        SelectedInstance = row;
        StatusText = $"已把 {row.Display} 设为当前实例。";
    }

    private void LaunchInstance(InstanceRowItem? row)
    {
        if (row is null)
        {
            return;
        }

        SelectedInstance = row;
        _launchInstance(row.Id);
    }

    private void ManageInstance(InstanceRowItem? row)
    {
        if (row is null)
        {
            return;
        }

        SelectedInstance = row;
        _openInstanceManage(row.Id);
    }

    private void OpenInstanceFolder(InstanceRowItem? row)
    {
        if (row is null)
        {
            return;
        }

        var directory = _stack.GetInstanceDirectory(row.Id, _stack.IsIsolated(row.Id));

        try
        {
            Directory.CreateDirectory(directory);

            // 直接把目录交给外壳打开；用 ShellExecute 启动 explorer.exe 会在部分环境被拒绝访问（Win32 5）
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开实例目录失败：{directory}", ex);
            StatusText = "打开目录失败：" + ex.Message;
        }
    }

    private async Task DeleteInstanceAsync(InstanceRowItem? row)
    {
        if (row is null || IsBusy)
        {
            return;
        }

        var result = MessageBox.Show(
            $"确定删除实例「{row.Display}」？\n\n整个版本目录（含 mods / 存档）都会被删除，且不可恢复。",
            "删除实例",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        Progress = 0;
        ProgressSpeedText = string.Empty;
        StatusText = $"正在删除实例 {row.Display} …";

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                Progress = p.Total > 0 ? (double)p.Completed / p.Total : 0;
                StatusText = p.Total > 0
                    ? $"{p.Stage} {p.Completed}/{p.Total}（{row.Display}）"
                    : $"{p.Stage}（{row.Display}）";
            });

            if (await _stack.Instances.DeleteAsync(_stack.GameRoot, row.Id, progress))
            {
                if (string.Equals(_stack.Config.Settings.SelectedInstanceId, row.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _stack.Config.Settings.SelectedInstanceId = null;
                }

                _stack.Config.Save();
                StatusText = $"已删除实例：{row.Display}";
                RefreshInstances();
                NotifyChanged();
            }
            else
            {
                StatusText = "删除失败：目录不存在。";
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"删除实例 {row.Id} 失败", ex);
            StatusText = "删除失败：" + ex.Message;
        }
        finally
        {
            ProgressSpeedText = string.Empty;
            Progress = 0;
            IsBusy = false;
        }
    }

    private async Task CompleteInstanceAsync(InstanceRowItem? row)
    {
        if (row is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        Progress = 0;
        ProgressSpeedText = string.Empty;
        StatusText = $"正在校验并补全 {row.Display} …";

        try
        {
            var report = await _stack.CompleteVersionAsync(
                row.Id,
                new Progress<InstallProgress>(p =>
                {
                    Progress = p.Fraction;
                    ProgressSpeedText = InstallFileItem.FormatSpeed(p.BytesPerSecond);
                    StatusText = p.Total > 0
                        ? $"{p.Stage} {p.Completed}/{p.Total}"
                        : p.Stage;
                }));

            StatusText = !report.Success
                ? $"补全失败：{report.Failed} 个文件未能下载"
                : report.Failures.Count > 0
                    ? $"补全完成，但 {report.Failures.Count} 个 natives 解压失败，游戏可能缺少 DLL"
                    : $"补全完成：新下载 {report.Downloaded} 个，跳过 {report.Skipped} 个";
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"补全 {row.Id} 失败", ex);
            StatusText = "补全失败：" + ex.Message;
        }
        finally
        {
            Progress = 1;
            ProgressSpeedText = string.Empty;
            IsBusy = false;
        }
    }

    private async Task CleanupLibrariesAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var gameRoot = _stack.GameRoot;
        var result = MessageBox.Show(
            $"确定清理当前游戏目录的未使用库？\n\n目录：{gameRoot}\n\n"
            + "只会删除 libraries 下没有任何已安装实例引用的 .jar 文件；删除后下次需要时会重新下载。",
            "清理未使用库",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        Progress = 0;
        ProgressSpeedText = string.Empty;
        StatusText = "正在扫描未使用库…";

        try
        {
            var report = await Task.Run(() => _stack.Instances.CleanupUnusedLibraries(gameRoot));
            var size = InstallFileItem.FormatBytes(report.DeletedBytes);

            if (report.DeletedFiles == 0 && report.FailedFiles.Count == 0)
            {
                StatusText = "没有发现未使用库，libraries 已是最简。";
            }
            else if (report.FailedFiles.Count == 0)
            {
                StatusText = $"清理完成：删除 {report.DeletedFiles} 个未使用库，释放 {size}，保留 {report.KeptFiles} 个。";
            }
            else
            {
                StatusText = $"清理完成：删除 {report.DeletedFiles} 个未使用库，释放 {size}；"
                             + $"{report.FailedFiles.Count} 个文件正在被占用，已跳过。";
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("清理未使用库失败", ex);
            StatusText = "清理失败：" + ex.Message;
        }
        finally
        {
            Progress = 0;
            IsBusy = false;
        }
    }

    private async Task OpenInstallDialogAsync()
    {
        if (IsInstalling)
        {
            // 取消后旧任务还要退出下载与清理，这里给明确反馈，避免看起来没反应。
            StatusText = _installCts?.IsCancellationRequested == true
                ? "正在取消上一次安装，请稍候再试。"
                : "上一次安装仍在收尾，请稍候再试。";
            return;
        }

        IsBusy = true;
        StatusText = "正在获取版本清单…";

        try
        {
            await EnsureManifestAsync();
            BuildMinecraftVersionList();

            _instanceNameTouched = false;
            // 走属性 setter，才能同步通知 HasSelectedLoader 收起上次残留的加载器下拉行。
            SelectedLoaderCard = null;
            SelectedLoaderVersion = null;
            LoaderVersions.Clear();
            ResetLoaderCards();

            var latest = MinecraftVersions.FirstOrDefault();
            _selectedMinecraftVersion = latest;
            OnPropertyChanged(nameof(SelectedMinecraftVersion));
            SetDefaultInstanceName(latest ?? string.Empty);

            InstallStatus = latest is null ? "没有可安装的正式版版本。" : "选择版本与要一并安装的加载器。";
            InstallProgress = 0;
            IsInstallDialogOpen = true;
            RaiseInstallState();
            StatusText = "安装新游戏：选择 Minecraft 版本与加载器。";
        }
        catch (Exception ex)
        {
            _stack.Log.Error("打开安装新游戏失败", ex);
            StatusText = "获取版本清单失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EnsureManifestAsync()
    {
        if (_allVersions.Count > 0)
        {
            return;
        }

        var manifest = await _stack.Manifests.GetAsync();
        _allVersions = manifest.Versions
            .GroupBy(version => version.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderByDescending(version => version.ReleaseTime ?? version.Time ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private void BuildMinecraftVersionList()
    {
        var previous = SelectedMinecraftVersion;

        MinecraftVersions.Clear();
        foreach (var entry in _allVersions)
        {
            var include = entry switch
            {
                { IsRelease: true } => IncludeReleases,
                { IsSnapshot: true, IsAprilFools: true } => IncludeAprilFools,
                { IsSnapshot: true } => IncludeSnapshots,
                { IsOld: true } => IncludeOldVersions,
                _ => IncludeOldVersions,
            };

            if (!include) continue;

            MinecraftVersions.Add(entry.Id);
        }

        if (previous is not null && MinecraftVersions.Contains(previous))
        {
            _selectedMinecraftVersion = previous;
        }
        else
        {
            _selectedMinecraftVersion = MinecraftVersions.FirstOrDefault();
        }

        OnPropertyChanged(nameof(SelectedMinecraftVersion));

        // 用户手动改过名字就别再拿默认名覆盖。
        if (!_instanceNameTouched)
        {
            SetDefaultInstanceName(DefaultInstanceName(_selectedMinecraftVersion, _selectedLoaderCard?.Kind));
        }

        // 过滤后选中的版本被换掉了，旧版本的加载器版本要清掉重拉。
        if (IsInstallDialogOpen && !string.Equals(previous, _selectedMinecraftVersion, StringComparison.Ordinal))
        {
            SelectedLoaderVersion = null;
            LoaderVersions.Clear();

            if (_selectedLoaderCard is not null)
            {
                _ = LoadLoaderVersionsAsync();
            }
        }

        RaiseInstallState();
    }

    private void SelectLoader(LoaderCardItem? card)
    {
        if (card is null || IsInstalling)
        {
            return;
        }

        if (card.IsSelected)
        {
            card.IsSelected = false;
            SelectedLoaderCard = null;
            SelectedLoaderVersion = null;
            LoaderVersions.Clear();
            ResetLoaderCards();

            if (!_instanceNameTouched)
            {
                SetDefaultInstanceName(DefaultInstanceName(SelectedMinecraftVersion, null));
            }

            InstallStatus = "未选择加载器，将只安装原版。";
            return;
        }

        foreach (var item in LoaderCards)
        {
            item.IsSelected = item.Kind == card.Kind;
        }

        SelectedLoaderCard = card;
        SelectedLoaderVersion = null;
        LoaderVersions.Clear();
        UpdateLoaderCards();

        if (!_instanceNameTouched)
        {
            SetDefaultInstanceName(DefaultInstanceName(SelectedMinecraftVersion, card.Kind));
        }

        _ = LoadLoaderVersionsAsync();
    }

    private void ResetLoaderCards()
    {
        foreach (var card in LoaderCards)
        {
            card.IsSelected = false;
            card.Status = "不安装";
        }
    }

    private void UpdateLoaderCards()
    {
        var selected = SelectedLoaderCard;
        foreach (var card in LoaderCards)
        {
            if (selected is null)
            {
                card.Status = "不安装";
            }
            else if (card.Kind == selected.Kind)
            {
                card.Status = SelectedLoaderVersion?.Display ?? "正在获取版本…";
            }
            else
            {
                card.Status = "点击切换";
            }
        }
    }

    private async Task LoadLoaderVersionsAsync()
    {
        var card = SelectedLoaderCard;
        var gameVersion = SelectedMinecraftVersion;

        if (card is null || string.IsNullOrWhiteSpace(gameVersion))
        {
            return;
        }

        // 并发请求只让最后一次更新界面和忙碌状态。
        var request = ++_loaderVersionRequest;
        var kind = card.Kind;
        _isLoadingLoaderVersions = true;
        RaiseInstallState();

        LoaderVersions.Clear();
        SelectedLoaderVersion = null;
        card.Status = "正在获取版本…";
        InstallStatus = $"正在获取 {card.Title} 支持 {gameVersion} 的版本…";

        try
        {
            var versions = await Task.Run(() => _stack.ModLoaders.ListLoaderVersionsAsync(kind, gameVersion!));

            if (request != _loaderVersionRequest
                || SelectedLoaderCard?.Kind != kind
                || SelectedMinecraftVersion != gameVersion)
            {
                return;
            }

            foreach (var option in versions)
            {
                LoaderVersions.Add(option);
            }

            SelectedLoaderVersion = LoaderVersions.FirstOrDefault(version => version.IsRecommended)
                                    ?? LoaderVersions.FirstOrDefault();

            card.Status = SelectedLoaderVersion?.Display
                          ?? (LoaderVersions.Count == 0 ? "不可用" : "选择版本");

            InstallStatus = LoaderVersions.Count == 0
                ? $"{card.Title} 没有支持 {gameVersion} 的版本，请换一个加载器或原版版本。"
                : $"共 {LoaderVersions.Count} 个 {card.Title} 版本可用于 {gameVersion}。";
        }
        catch (Exception ex)
        {
            // 已被新请求取代，别再改界面。
            if (request != _loaderVersionRequest)
            {
                return;
            }

            _stack.Log.Error($"获取 {card.Title} 版本失败", ex);
            card.Status = "获取失败";
            InstallStatus = $"获取 {card.Title} 版本失败：{ex.Message}";
        }
        finally
        {
            // 旧请求不能复位这个标志，否则新请求没回来就被当成加载完了。
            if (request == _loaderVersionRequest)
            {
                _isLoadingLoaderVersions = false;
                UpdateLoaderCards();
                RaiseInstallState();
            }
        }
    }

    private async Task InstallGameAsync()
    {
        var gameVersion = SelectedMinecraftVersion;
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            InstallStatus = "请选择 Minecraft 版本。";
            return;
        }

        var card = SelectedLoaderCard;
        var loaderVersion = SelectedLoaderVersion?.Version;

        if (card is not null && string.IsNullOrWhiteSpace(loaderVersion))
        {
            InstallStatus = "请选择加载器版本。";
            return;
        }

        var session = ++_installSession;
        var cts = new CancellationTokenSource();
        _installCts = cts;
        var ct = cts.Token;

        // 取消会作废当前会话，排队中的进度回调不能再改界面。
        var progress = new Progress<InstallProgress>(p =>
        {
            if (session == _installSession)
            {
                ReportInstallProgress(p);
            }
        });

        IsInstalling = true;
        InstallProgress = 0;
        ClearInstallFiles();
        InstallStatus = $"准备安装 {gameVersion}…";

        try
        {
            var trimmedName = NewInstanceName.Trim();
            var loaderName = card?.Title;

            if (card is null &&
                (trimmedName.Length == 0 || string.Equals(trimmedName, gameVersion, StringComparison.OrdinalIgnoreCase)))
            {
                // 不装加载器且名字就是版本号，直接装进 versions/<版本号>。
                InstallStatus = $"正在安装原版 {gameVersion}…";
                var baseVersion = await _stack.GetBaseVersionJsonAsync(gameVersion!, ct);
                var vanillaReport = await _stack.Installer.InstallInstanceAsync(
                    _stack.GameRoot, gameVersion!, baseVersion, null,
                    _stack.BuildInstallOptions(), progress, ct);

                if (!vanillaReport.Success)
                {
                    throw new InvalidOperationException(
                        $"原版 {gameVersion} 安装失败：{vanillaReport.Failed} 个文件未能下载");
                }

                _stack.Config.Settings.SelectedInstanceId = gameVersion;
                _stack.Config.Save();
                InstallStatus = vanillaReport.Failures.Count > 0
                    ? $"已安装原版 {gameVersion}，但 {vanillaReport.Failures.Count} 个 natives 解压失败，游戏可能缺少 DLL。"
                    : $"已安装原版 {gameVersion}，并设为当前实例。";
            }
            else
            {
                var fallback = card is null
                    ? gameVersion!
                    : $"{loaderName}{gameVersion}";
                var instanceId = _stack.Instances.CreateUniqueInstanceId(
                    _stack.GameRoot, trimmedName, fallback);

                // 原版和加载器在内存里合并后直接写实例目录，versions 下不会留临时原版基底目录；
                // Forge / NeoForge 的处理器也在这一步跑。
                InstallStatus = card is null
                    ? $"正在安装原版 {gameVersion}…"
                    : $"正在安装 {loaderName} {loaderVersion}…";

                var baseVersion = await _stack.GetBaseVersionJsonAsync(gameVersion!, ct);
                GameVersionJson? loaderProfile = null;
                InstallReport? report = null;

                try
                {
                    if (card is not null)
                    {
                        loaderProfile = card.Kind is ModLoaderKind.Fabric or ModLoaderKind.Quilt
                            ? await _stack.ModLoaders.GetFabricLikeProfileAsync(
                                card.Kind, gameVersion!, loaderVersion!, ct)
                            : await _stack.ModLoaders.GetForgeLikeVersionAsync(
                                card.Kind,
                                _stack.GameRoot,
                                gameVersion!,
                                loaderVersion!,
                                baseVersion,
                                VersionRepository.VersionJarPath(_stack.GameRoot, instanceId),
                                _stack.BuildInstallOptions(),
                                progress,
                                ct);
                    }

                    report = await _stack.Installer.InstallInstanceAsync(
                        _stack.GameRoot, instanceId, baseVersion, loaderProfile,
                        _stack.BuildInstallOptions(), progress, ct);

                    if (!report.Success)
                    {
                        throw new InvalidOperationException(
                            $"安装失败：{report.Failed} 个文件未能下载");
                    }
                }
                catch
                {
                    // 半成品会当成普通实例出现在列表里，失败就整个删掉；libraries/assets 是共享的。
                    try
                    {
                        await _stack.Instances.DeleteAsync(_stack.GameRoot, instanceId);
                    }
                    catch (Exception cleanup)
                    {
                        _stack.Log.Warn($"清理未完成的实例 {instanceId} 失败", cleanup);
                    }

                    throw;
                }

                _stack.Instances.SetIsolation(_stack.GameRoot, instanceId, true);

                _stack.Config.Settings.SelectedInstanceId = instanceId;
                _stack.Config.Save();
                var nativeFailureCount = report?.Failures.Count ?? 0;
                InstallStatus = nativeFailureCount > 0
                    ? $"已安装实例 {instanceId}，但 {nativeFailureCount} 个 natives 解压失败，游戏可能缺少 DLL。"
                    : $"已安装实例 {instanceId}。";
            }

            // 对话框已关闭并开始新会话时，旧任务的结果作废。
            if (session != _installSession)
            {
                return;
            }

            InstallProgress = 1;
            CloseDialogs();
            RefreshInstances(_stack.Config.Settings.SelectedInstanceId);
            NotifyChanged();
            StatusText = InstallStatus;
        }
        catch (OperationCanceledException)
        {
            if (session == _installSession)
            {
                InstallStatus = "已取消安装。";
                StatusText = InstallStatus;
            }
        }
        catch (Exception ex)
        {
            if (session == _installSession)
            {
                _stack.Log.Error("安装新游戏失败", ex);
                InstallStatus = "安装失败：" + ex.Message;
            }
        }
        finally
        {
            // 取消时 _installCts 仍指向当前任务，等任务真正退出再复位界面；
            // 提前复位会让 AsyncRelayCommand 仍处于执行中，重新打开对话框后安装按钮点不动。
            if (ReferenceEquals(_installCts, cts))
            {
                _installCts = null;
                IsInstalling = false;
                ClearInstallFiles();

                if (cts.IsCancellationRequested)
                {
                    InstallStatus = "已取消安装。";
                    StatusText = InstallStatus;
                }
            }

            cts.Dispose();
        }
    }

    private void ReportInstallProgress(InstallProgress progress)
    {
        InstallProgress = progress.Fraction;
        UpdateInstallFiles(progress.ActiveFiles);

        InstallSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);

        if (progress.Total > 0)
        {
            InstallStatus = $"{progress.Stage} {progress.Completed}/{progress.Total}";
        }
        else if (!string.IsNullOrWhiteSpace(progress.Stage))
        {
            InstallStatus = progress.Stage;
        }
    }

    private void UpdateInstallFiles(IReadOnlyList<DownloadFileProgress> files)
    {
        if (files.Count == 0)
        {
            if (InstallFiles.Count > 0)
            {
                ClearInstallFiles();
            }

            return;
        }

        var alive = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            alive.Add(file.Name);

            if (!_installFileRows.TryGetValue(file.Name, out var row))
            {
                row = new InstallFileItem(file.Name);
                _installFileRows[file.Name] = row;
                InstallFiles.Add(row);
            }

            row.Update(file.BytesReceived, file.TotalBytes);
        }

        foreach (var stale in _installFileRows.Keys.Where(key => !alive.Contains(key)).ToList())
        {
            InstallFiles.Remove(_installFileRows[stale]);
            _installFileRows.Remove(stale);
        }
    }

    private void ClearInstallFiles()
    {
        _installFileRows.Clear();
        InstallFiles.Clear();
        InstallSpeedText = string.Empty;
    }

    private void SetDefaultInstanceName(string value)
    {
        _suppressNameTouch = true;
        try
        {
            NewInstanceName = value;
        }
        finally
        {
            _suppressNameTouch = false;
            _instanceNameTouched = false;
        }
    }

    private static string DefaultInstanceName(string? gameVersion, ModLoaderKind? loader)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return string.Empty;
        }

        return loader is null
            ? gameVersion
            : $"{ModLoaderService.DisplayName(loader.Value)}{gameVersion}";
    }

    private void RaiseInstallState()
    {
        OnPropertyChanged(nameof(CanConfirmInstall));
        _installGameCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(IsAnyDialogOpen));
    }

    private void OpenModpackPicker()
    {
        CloseDialogs();
        ModpackUrl = string.Empty;
        ModpackUrlStatus = string.Empty;
        ModpackDownloadProgress = 0;
        IsModpackPickerOpen = true;
    }

    private async Task ImportLocalModpackAsync()
    {
        IsModpackPickerOpen = false;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择整合包",
            Filter = "整合包 (*.zip;*.mrpack)|*.zip;*.mrpack|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await ShowModpackConfirmAsync(dialog.FileName);
    }

    private void OpenModpackUrlDialog()
    {
        IsModpackPickerOpen = false;
        ModpackUrl = string.Empty;
        ModpackUrlStatus = "填写整合包的下载链接（.zip / .mrpack）。";
        ModpackDownloadProgress = 0;
        IsModpackUrlDialogOpen = true;
    }

    private void OpenModpackBrowser()
    {
        IsModpackPickerOpen = false;
        IsModpackUrlDialogOpen = false;
        OnPropertyChanged(nameof(IsAnyDialogOpen));

        var cacheDirectory = Path.Combine(_stack.Config.ConfigDirectory, "cache");
        Download.Show(ResourceKind.Modpack, string.Empty, cacheDirectory, null, null);
    }

    private async Task DownloadModpackFromUrlAsync()
    {
        var url = ModpackUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ModpackUrlStatus = "请输入 http(s) 开头的整合包下载链接。";
            return;
        }

        var directory = Path.Combine(_stack.Config.ConfigDirectory, "cache", "modpacks");
        Directory.CreateDirectory(directory);

        _modpackDownloadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _modpackDownloadCts = cts;

        IsModpackDownloading = true;
        ModpackDownloadProgress = 0;
        ModpackDownloadSpeedText = string.Empty;
        _modpackRows.Clear();
        ModpackUrlStatus = "正在下载整合包…";

        try
        {
            var result = await _stack.ResourceDownloads.DownloadToFolderAsync(
                new ResourceFile
                {
                    FileName = BuildModpackFileName(uri),
                    DownloadUrl = uri.AbsoluteUri,
                },
                directory,
                new Progress<InstallProgress>(progress =>
                {
                    // 旧会话被取消后的排队进度不能再覆盖新下载的进度显示。
                    if (!ReferenceEquals(_modpackDownloadCts, cts))
                    {
                        return;
                    }

                    ModpackDownloadProgress = progress.Total > 0
                        ? (double)progress.Completed / progress.Total
                        : 0;
                    ModpackDownloadSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
                    _modpackRows.Update(progress.ActiveFiles);
                    ModpackUrlStatus = progress.Stage;
                }),
                cts.Token);

            // 下载期间对话框被关闭或又开了新下载：旧结果不能再抢界面。
            if (!ReferenceEquals(_modpackDownloadCts, cts))
            {
                return;
            }

            if (!result.Success || string.IsNullOrWhiteSpace(result.InstalledPath))
            {
                ModpackUrlStatus = result.Error ?? "下载失败。";
                return;
            }

            ModpackDownloadProgress = 1;
            ModpackUrlStatus = "下载完成，正在识别整合包…";
            await ShowModpackConfirmAsync(result.InstalledPath);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stack.Log.Error("下载整合包失败", ex);

            if (ReferenceEquals(_modpackDownloadCts, cts))
            {
                ModpackUrlStatus = "下载失败：" + ex.Message;
            }
        }
        finally
        {
            // 只有当前下载会话能复位共享状态，旧任务的收尾不能清掉新下载的进度与按钮状态。
            if (ReferenceEquals(_modpackDownloadCts, cts))
            {
                _modpackDownloadCts = null;
                ModpackDownloadSpeedText = string.Empty;
                _modpackRows.Clear();
                IsModpackDownloading = false;
            }

            cts.Dispose();
        }
    }

    private static string BuildModpackFileName(Uri uri)
    {
        var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(name) || !PathUtil.IsValidFileName(name))
        {
            return "modpack.zip";
        }

        return Path.GetExtension(name).Length == 0 ? name + ".zip" : name;
    }

    public async Task OpenDroppedModpackAsync(string archivePath)
    {
        CloseDialogs();
        await ShowModpackConfirmAsync(archivePath);
    }

    private async Task ShowModpackConfirmAsync(string archivePath)
    {
        // 新选择的整合包会作废上一轮的失败重试状态，否则主按钮会去重试旧整合包。
        _pendingModpackState = null;
        SetModpackFailures(Array.Empty<string>());

        var version = ++_modpackConfirmVersion;

        try
        {
            var info = await Task.Run(() => _stack.Modpacks.Inspect(archivePath));

            // 检查期间用户又选了别的整合包或关掉了对话框，这次结果不能再抢界面。
            if (version != _modpackConfirmVersion)
            {
                return;
            }

            _modpackPath = archivePath;
            _modpackInfo = info;
            ModpackTitle = string.IsNullOrWhiteSpace(info.Name)
                ? Path.GetFileNameWithoutExtension(archivePath)
                : info.Name!;
            ModpackDetail = $"{info.KindName} · 游戏版本 {info.GameVersion ?? "未知"} · "
                            + $"加载器 {info.Loader ?? "无"} · 文件 {info.FileCount} 个";
            ModpackNote = info.Note ?? string.Empty;
            OnPropertyChanged(nameof(HasModpackNote));
            ModpackInstanceName = ModpackTitle;
            ModpackStatus = info.Kind switch
            {
                ModpackKind.Unknown => "无法识别这个压缩包。",
                ModpackKind.Rar => "不支持 .rar，请先转成 .zip。",
                _ when string.IsNullOrWhiteSpace(info.GameVersion) =>
                    "整合包没有声明游戏版本，暂无法自动创建实例。",
                _ => "确认实例名后开始安装。",
            };
            ModpackProgress = 0;
            IsModpackPickerOpen = false;
            IsModpackUrlDialogOpen = false;
            IsModpackDialogOpen = true;
            OnPropertyChanged(nameof(CanConfirmModpack));
            _installModpackCommand.RaiseCanExecuteChanged();
        }
        catch (Exception ex)
        {
            _stack.Log.Error("读取整合包失败", ex);

            if (version != _modpackConfirmVersion)
            {
                return;
            }

            StatusText = "读取整合包失败：" + ex.Message;

            if (IsModpackUrlDialogOpen)
            {
                ModpackUrlStatus = "读取整合包失败：" + ex.Message;
            }
        }
    }

    private async Task InstallModpackAsync()
    {
        if (_pendingModpackState is { } pending)
        {
            await RetryModpackAsync(pending);
            return;
        }

        var info = _modpackInfo;
        var archivePath = _modpackPath;

        if (info is null || string.IsNullOrWhiteSpace(archivePath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(info.GameVersion))
        {
            ModpackStatus = "整合包没有声明游戏版本，无法创建可用实例。";
            return;
        }

        // 关闭对话框会作废本会话并取消安装，旧任务结束后不能再把状态写回界面。
        var session = ++_modpackInstallSession;
        _modpackInstallCts?.Cancel();
        var cts = new CancellationTokenSource();
        _modpackInstallCts = cts;

        IsModpackInstalling = true;
        _acceptModpackProgress = true;
        ModpackProgress = 0;
        _modpackRows.Clear();
        SetModpackFailures(Array.Empty<string>());
        ModpackStatus = "准备安装…";

        string? instanceId = null;

        try
        {
            var loader = ModLoaderService.ParseLoaderDescription(info.Loader);
            if (!string.IsNullOrWhiteSpace(info.Loader) && loader is null)
            {
                throw new InvalidOperationException($"暂不支持自动安装这个加载器：{info.Loader}");
            }

            var fallback = string.IsNullOrWhiteSpace(ModpackInstanceName) ? ModpackTitle : ModpackInstanceName.Trim();
            instanceId = _stack.Instances.CreateUniqueInstanceId(_stack.GameRoot, ModpackInstanceName, fallback);
            var options = _stack.BuildInstallOptions();
            var instanceDirectory = VersionRepository.VersionDirectory(_stack.GameRoot, instanceId);

            var baseVersion = await _stack.GetBaseVersionJsonAsync(info.GameVersion!);

            var state = new ModpackInstallState
            {
                ArchivePath = archivePath,
                InstanceId = instanceId,
                InstanceDirectory = instanceDirectory,
                BaseVersion = baseVersion,
                Options = options,
                LoaderKind = loader?.Kind,
                LoaderVersion = loader?.Version,
                LoaderLabel = loader is null
                    ? "模组加载器"
                    : $"{ModLoaderService.DisplayName(loader.Value.Kind)} {loader.Value.Version}".Trim(),
            };

            // 三路并行：原版、加载器、整合包内容互不等待；单路失败只记录，不再取消其他两路。
            ResetParallelProgress(loader is not null);
            ModpackStatus = "并行安装：原版、加载器与整合包内容同时开始…";

            var failures = await RunModpackPipelineAsync(state, firstAttempt: true, cts.Token);
            _acceptModpackProgress = false;

            if (session != _modpackInstallSession)
            {
                // 用户已关闭对话框或开始了新安装：丢弃结果并清理这次没装完的实例。
                if (instanceId is not null)
                {
                    await DeleteInstanceQuietlyAsync(instanceId);
                }

                return;
            }

            if (state.InstanceCreated)
            {
                FinalizeModpackInstance(state);
            }

            if (failures.Count == 0)
            {
                var import = state.Import;
                ModpackProgress = 1;
                ModpackStatus = $"已安装整合包实例 {state.InstanceId}："
                                + $"下载 {import?.Downloaded ?? 0} 个，覆盖 {import?.Overwritten ?? 0} 个。";

                var warnings = import?.Warnings ?? Array.Empty<string>();
                CloseDialogs();
                StatusText = warnings.Count == 0
                    ? ModpackStatus
                    : ModpackStatus + $" 有 {warnings.Count} 条提示：" + string.Join("；", warnings.Take(3));
            }
            else
            {
                _pendingModpackState = state;
                SetModpackFailures(failures);
                ModpackStatus = $"安装完成，但有 {failures.Count} 个资源处理失败。可以重试失败项，或忽略后直接使用。";
                RaiseModpackRetryUi();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 用户关闭对话框：停止后清理这次没装完的实例
            if (instanceId is not null)
            {
                await DeleteInstanceQuietlyAsync(instanceId);
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("安装整合包失败", ex);

            if (session == _modpackInstallSession)
            {
                ModpackStatus = "安装失败：" + ex.Message;
            }

            if (instanceId is not null)
            {
                await DeleteInstanceQuietlyAsync(instanceId);
            }
        }
        finally
        {
            _acceptModpackProgress = false;

            // 已被新安装接管时不要复位它的状态
            if (ReferenceEquals(_modpackInstallCts, cts))
            {
                _modpackInstallCts = null;
                _isParallelModpackInstall = false;
                ModpackSpeedText = string.Empty;
                _modpackRows.Clear();
                IsModpackInstalling = false;
            }

            cts.Dispose();
        }
    }

    private async Task RetryModpackAsync(ModpackInstallState state)
    {
        var session = ++_modpackInstallSession;
        _modpackInstallCts?.Cancel();
        var cts = new CancellationTokenSource();
        _modpackInstallCts = cts;

        IsModpackInstalling = true;
        _acceptModpackProgress = true;
        ModpackProgress = 0;
        ModpackSpeedText = string.Empty;
        _modpackRows.Clear();
        ModpackStatus = "准备重试失败的资源…";

        try
        {
            ResetParallelProgress(state.LoaderKind is not null);
            GamePhase.IsVisible = !state.GameDone;
            LoaderPhase.IsVisible = state.LoaderKind is not null && !state.LoaderDone;
            ImportPhase.IsVisible = !state.ImportDone;

            var failures = await RunModpackPipelineAsync(state, firstAttempt: false, cts.Token);
            _acceptModpackProgress = false;

            if (session != _modpackInstallSession)
            {
                return;
            }

            if (state.InstanceCreated)
            {
                FinalizeModpackInstance(state);
            }

            if (failures.Count == 0)
            {
                _pendingModpackState = null;
                SetModpackFailures(Array.Empty<string>());
                ModpackProgress = 1;
                ModpackStatus = $"重试完成，整合包实例 {state.InstanceId} 已可用。";

                var warnings = state.Import?.Warnings ?? Array.Empty<string>();
                CloseDialogs();
                StatusText = warnings.Count == 0
                    ? ModpackStatus
                    : ModpackStatus + $" 有 {warnings.Count} 条提示：" + string.Join("；", warnings.Take(3));
            }
            else
            {
                _pendingModpackState = state;
                SetModpackFailures(failures);
                ModpackStatus = $"仍有 {failures.Count} 个资源处理失败。可以再次重试，或忽略后直接使用。";
                RaiseModpackRetryUi();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 用户关闭对话框：保留已装好的实例，不再回写状态
        }
        catch (Exception ex)
        {
            _stack.Log.Error("重试整合包安装失败", ex);

            if (session == _modpackInstallSession)
            {
                ModpackStatus = "重试失败：" + ex.Message;

                if (_pendingModpackState is null)
                {
                    _pendingModpackState = state;
                    RaiseModpackRetryUi();
                }
            }
        }
        finally
        {
            _acceptModpackProgress = false;

            if (ReferenceEquals(_modpackInstallCts, cts))
            {
                _modpackInstallCts = null;
                _isParallelModpackInstall = false;
                ModpackSpeedText = string.Empty;
                _modpackRows.Clear();
                IsModpackInstalling = false;
            }

            cts.Dispose();
        }
    }

    private async Task<List<string>> RunModpackPipelineAsync(
        ModpackInstallState state,
        bool firstAttempt,
        CancellationToken ct)
    {
        var failures = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gate = new object();

        void AddFailure(string message)
        {
            lock (gate)
            {
                if (seen.Add(message))
                {
                    failures.Add(message);
                }
            }
        }

        void AddReportFailures(InstallReport report, string label)
        {
            if (report.Failures.Count == 0)
            {
                if (report.Failed > 0)
                {
                    AddFailure($"{label}：{report.Failed} 个文件下载失败");
                }

                return;
            }

            foreach (var failure in report.Failures)
            {
                AddFailure($"{label} {failure.Name}：{failure.Error}");
            }
        }

        async Task RunPhaseAsync(Func<Task> action, Action<Exception> onError)
        {
            try
            {
                await action();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                onError(ex);
            }
        }

        var tasks = new List<Task>(3);
        var gameVersion = state.BaseVersion.Id ?? string.Empty;

        // 1) 原版：铺客户端 jar、依赖库和资源。失败只记录，后续仍然继续合并或导入。
        if (!state.GameDone)
        {
            tasks.Add(RunPhaseAsync(async () =>
            {
                var report = await _stack.Installer.InstallInstanceAsync(
                    _stack.GameRoot,
                    state.InstanceId,
                    state.BaseVersion,
                    firstAttempt ? null : state.LoaderProfile,
                    state.Options,
                    new Progress<InstallProgress>(ReportInstallPhase),
                    ct);

                state.InstanceCreated = true;

                if (report.Success)
                {
                    // natives 是否解压成功留给最终合并阶段判断：那里会再解压一次，
                    // 在这里记失败只会留下每次重试都消不掉的"幽灵失败项"。
                    state.GameDone = true;
                }
                else
                {
                    AddReportFailures(report, "游戏文件");
                }
            }, ex =>
            {
                _stack.Log.Warn("整合包原版文件安装失败", ex);
                AddFailure("原版游戏文件：" + ex.Message);
            }));
        }

        // 2) 加载器：Fabric / Quilt 只取 profile；Forge / NeoForge 要下载安装器并跑处理器。
        if (state.LoaderKind is { } loaderKind && !state.LoaderDone)
        {
            tasks.Add(RunPhaseAsync(async () =>
            {
                var loaderVersion = state.LoaderVersion;

                if (string.IsNullOrWhiteSpace(loaderVersion))
                {
                    var versions = await _stack.ModLoaders
                        .ListLoaderVersionsAsync(loaderKind, gameVersion, ct);

                    loaderVersion = (versions.FirstOrDefault(option => option.IsRecommended)
                                     ?? versions.FirstOrDefault())?.Version
                                    ?? throw new InvalidOperationException(
                                        $"{ModLoaderService.DisplayName(loaderKind)} 没有支持 {gameVersion} 的版本");
                }

                state.LoaderProfile = loaderKind is ModLoaderKind.Fabric or ModLoaderKind.Quilt
                    ? await _stack.ModLoaders.GetFabricLikeProfileAsync(
                        loaderKind, gameVersion, loaderVersion, ct)
                    : await _stack.ModLoaders.GetForgeLikeVersionAsync(
                        loaderKind,
                        _stack.GameRoot,
                        gameVersion,
                        loaderVersion,
                        state.BaseVersion,
                        clientJarPath: null,
                        options: state.Options,
                        progress: new Progress<InstallProgress>(ReportLoaderPhase),
                        ct: ct);

                state.LoaderDone = true;
            }, ex =>
            {
                _stack.Log.Warn("整合包加载器安装失败", ex);
                AddFailure(state.LoaderLabel + "：" + ex.Message);
            }));
        }

        // 3) 整合包内容：下载失败的条目逐条记录，压缩包本身损坏等结构性错误仍然终止。
        if (!state.ImportDone)
        {
            // Progress 必须在 UI 线程创建，否则回调落回后台线程直接改绑定属性。
            var importProgress = new Progress<InstallProgress>(ReportImportPhase);

            tasks.Add(Task.Run(async () =>
            {
                var importRequest = new ModpackImportRequest
                {
                    ArchivePath = state.ArchivePath,
                    GameRoot = _stack.GameRoot,
                    InstanceDirectory = state.InstanceDirectory,
                    DownloadFiles = true,
                    CurseForgeApiKey = _stack.Config.ResolveCurseForgeApiKey(),
                };

                var result = await _stack.Modpacks.ImportAsync(
                    importRequest,
                    importProgress,
                    ct);

                state.Import = result;

                if (result.Failures.Count > 0)
                {
                    foreach (var failure in result.Failures)
                    {
                        AddFailure($"整合包文件 {failure.Name}：{failure.Error}");
                    }

                    return;
                }

                if (result.Failed > 0)
                {
                    AddFailure($"整合包文件：{result.Failed} 个文件下载失败");
                    return;
                }

                if (!result.Success)
                {
                    throw new InvalidOperationException(result.Error ?? "整合包文件导入失败");
                }

                state.ImportDone = true;
            }, ct));
        }

        await Task.WhenAll(tasks);

        _isParallelModpackInstall = false;
        ModpackStatus = state.LoaderProfile is null
            ? "正在合并原版文件…"
            : $"正在合并原版与 {state.LoaderLabel}…";

        // 三路已各自校验过，合并阶段只补缺失文件，不再重算几十万个文件的哈希。
        var finalOptions = new InstallOptions
        {
            DownloadAssets = state.Options.DownloadAssets,
            ExtractNatives = state.Options.ExtractNatives,
            CreateLauncherProfiles = state.Options.CreateLauncherProfiles,
            MaxParallel = state.Options.MaxParallel,
            VerifyExisting = false,
        };

        try
        {
            var finalReport = await _stack.Installer.InstallInstanceAsync(
                _stack.GameRoot,
                state.InstanceId,
                state.BaseVersion,
                state.LoaderProfile,
                finalOptions,
                new Progress<InstallProgress>(ReportModpackProgress),
                ct);

            state.InstanceCreated = true;

            if (finalReport.Success)
            {
                state.GameDone = true;

                if (state.LoaderProfile is not null)
                {
                    state.LoaderDone = true;
                }

                // 合并阶段是最后一次解压机会：natives 失败就在这里报出来，让用户能重试。
                if (finalReport.Failures.Count > 0)
                {
                    state.GameDone = false;
                    AddReportFailures(finalReport, "游戏文件");
                }
            }
            else
            {
                AddReportFailures(finalReport, "游戏文件");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _stack.Log.Error("整合包合并安装失败", ex);
            AddFailure("游戏文件：" + ex.Message);
        }

        return failures;
    }

    private void FinalizeModpackInstance(ModpackInstallState state)
    {
        if (!state.InstanceCreated)
        {
            return;
        }

        _stack.Instances.SetIsolation(_stack.GameRoot, state.InstanceId, true);
        _stack.Config.Settings.SelectedInstanceId = state.InstanceId;
        _stack.Config.Save();
        RefreshInstances(state.InstanceId);
        NotifyChanged();
    }

    private void SetModpackFailures(IReadOnlyList<string> failures)
    {
        _modpackFailures.Clear();

        foreach (var failure in failures)
        {
            _modpackFailures.Add(failure);
        }

        RaiseModpackRetryUi();
        _installModpackCommand.RaiseCanExecuteChanged();
    }

    private void RaiseModpackRetryUi()
    {
        OnPropertyChanged(nameof(HasModpackFailures));
        OnPropertyChanged(nameof(ModpackPrimaryText));
        OnPropertyChanged(nameof(ModpackCancelText));
        OnPropertyChanged(nameof(IsModpackInstanceNameReadOnly));
    }

    private async Task DeleteInstanceQuietlyAsync(string instanceId)
    {
        try
        {
            await _stack.Instances.DeleteAsync(_stack.GameRoot, instanceId);
        }
        catch (Exception cleanup)
        {
            _stack.Log.Warn($"清理未完成的整合包实例 {instanceId} 失败", cleanup);
        }
    }

    private void ReportModpackProgress(InstallProgress progress)
    {
        // 安装结束后可能还有排队的进度回调，别让它覆盖最终结果文案。
        if (!_acceptModpackProgress)
        {
            return;
        }

        ModpackProgress = progress.Fraction;
        ModpackSpeedText = InstallFileItem.FormatSpeed(progress.BytesPerSecond);
        _modpackRows.Update(progress.ActiveFiles);

        if (progress.Total > 0)
        {
            ModpackStatus = $"{progress.Stage} {progress.Completed}/{progress.Total}";
        }
        else if (!string.IsNullOrWhiteSpace(progress.Stage))
        {
            ModpackStatus = progress.Stage;
        }
    }

    private void ResetParallelProgress(bool hasLoader)
    {
        GamePhase.Reset();
        GamePhase.IsVisible = true;
        LoaderPhase.Reset();
        LoaderPhase.IsVisible = hasLoader;
        ImportPhase.Reset();
        ImportPhase.IsVisible = true;
        _isParallelModpackInstall = true;
    }

    private void ReportInstallPhase(InstallProgress progress)
    {
        if (!_isParallelModpackInstall)
        {
            return;
        }

        GamePhase.Update(progress);
        UpdateParallelStatus();
    }

    private void ReportLoaderPhase(InstallProgress progress)
    {
        if (!_isParallelModpackInstall)
        {
            return;
        }

        LoaderPhase.Update(progress);
        UpdateParallelStatus();
    }

    private void ReportImportPhase(InstallProgress progress)
    {
        if (!_isParallelModpackInstall)
        {
            return;
        }

        ImportPhase.Update(progress);
        UpdateParallelStatus();
    }

    private void UpdateParallelStatus()
    {
        if (!_isParallelModpackInstall)
        {
            return;
        }

        var visible = ParallelPhases.Where(phase => phase.IsVisible).ToList();
        ModpackProgress = visible.Count == 0 ? 0 : visible.Average(phase => phase.Progress);
        ModpackSpeedText = InstallFileItem.FormatSpeed(visible.Sum(phase => phase.BytesPerSecond));

        ModpackStatus = LoaderPhase.IsVisible
            ? "并行安装进行中：原版、加载器与整合包内容同时下载…"
            : "并行安装进行中：原版与整合包内容同时下载…";
    }

    private void HideParallelPhases()
    {
        foreach (var phase in ParallelPhases)
        {
            phase.Reset();
            phase.IsVisible = false;
        }
    }

    private void CancelInstallAndClose()
    {
        var cts = _installCts;
        if (cts is not null && IsInstalling)
        {
            // 作废当前会话，旧任务的进度与结果不再回写界面；
            // IsInstalling 留给任务退出后的 finally 复位，避免命令仍在执行时按钮状态错乱。
            _installSession++;
            cts.Cancel();
            InstallStatus = "正在取消安装…";
            StatusText = InstallStatus;
        }

        CloseDialogs();
    }

    private void CloseDialogs()
    {
        // 关闭对话框即作废在途的安装/确认会话：旧任务结束后不能再回写界面或关闭新对话框。
        _modpackInstallSession++;
        _modpackConfirmVersion++;
        _modpackInstallCts?.Cancel();

        _modpackDownloadCts?.Cancel();
        _modpackDownloadCts = null;

        // 有失败项时点「忽略」：保留已经装好的实例，只关闭对话框。
        if (_pendingModpackState is { } pending && HasModpackFailures)
        {
            StatusText = $"已忽略 {_modpackFailures.Count} 个处理失败的资源，实例 {pending.InstanceId} 仍可使用。";
        }

        _pendingModpackState = null;
        SetModpackFailures(Array.Empty<string>());

        IsInstallDialogOpen = false;
        IsModpackDialogOpen = false;
        IsModpackPickerOpen = false;
        IsModpackUrlDialogOpen = false;
        IsModpackDownloading = false;
        ModpackDownloadProgress = 0;
        ModpackDownloadSpeedText = string.Empty;
        ModpackSpeedText = string.Empty;
        _modpackRows.Clear();
        HideParallelPhases();
        Download.Close();
        OnPropertyChanged(nameof(IsAnyDialogOpen));
    }
}
