using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;

namespace MCLauncher.App.ViewModels;

public sealed class EngineComponent
{
    public required string Name { get; init; }

    public required ImageSource Icon { get; init; }

    public ModLoaderKind? Kind { get; init; }

    public bool IsBase { get; init; }

    public bool IsInstalled { get; init; }

    public bool IsBlocked { get; init; }

    public bool IsUnsupported { get; init; }

    public string Status { get; init; } = string.Empty;

    public bool ShowInstall => Kind is not null && !IsBase && !IsInstalled && !IsBlocked && !IsUnsupported;

    public bool ShowUninstall => Kind is not null && !IsBase && IsInstalled;
}

public sealed class EngineManagementViewModel : ViewModelBase
{
    private readonly LauncherStack _stack;
    private readonly DownloadFileRows _installRows = new();

    private InstalledVersionInfo? _instance;
    private string _instanceId = string.Empty;
    private string _baseVersion = string.Empty;
    private string _instanceDisplay = string.Empty;

    private string _statusText = string.Empty;
    private bool _isDialogOpen;
    private bool _isInstalling;
    private bool _isLoadingVersions;
    private double _installProgress;
    private string _installSpeedText = string.Empty;
    private string _installStatus = string.Empty;
    private string _dialogTitle = string.Empty;
    private string _dialogSubtitle = string.Empty;

    private ModLoaderKind? _pendingKind;
    private LoaderVersionOption? _selectedLoaderVersion;
    private string _dialogInstanceId = string.Empty;

    // 关闭对话框时取消仍在进行的版本列表请求，避免安装按钮一直灰到网络超时。
    private CancellationTokenSource? _loaderVersionsCts;
    private int _loaderVersionsSession;

    public EngineManagementViewModel(LauncherStack stack)
    {
        _stack = stack;

        RefreshCommand = new RelayCommand(() => Show(_instanceId));
        OpenInstallCommand = new AsyncRelayCommand<EngineComponent>(OpenInstallAsync);
        ConfirmInstallCommand = new AsyncRelayCommand(InstallAsync);
        CancelInstallCommand = new RelayCommand(CloseDialog);
        UninstallCommand = new AsyncRelayCommand<EngineComponent>(UninstallAsync);
    }

    public string InstanceDisplay
    {
        get => _instanceDisplay;
        private set => SetProperty(ref _instanceDisplay, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public ObservableCollection<EngineComponent> Components { get; } = new();

    public ICommand RefreshCommand { get; }

    public ICommand OpenInstallCommand { get; }

    public ICommand ConfirmInstallCommand { get; }

    public ICommand CancelInstallCommand { get; }

    public ICommand UninstallCommand { get; }

    public void Show(string versionId)
    {
        var instanceChanged = !string.Equals(_instanceId, versionId, StringComparison.OrdinalIgnoreCase);
        var dialogOwnedByOther = _dialogInstanceId.Length > 0
                                 && !string.Equals(_dialogInstanceId, versionId, StringComparison.OrdinalIgnoreCase);

        _instanceId = versionId;
        _instance = _stack.GetInstalledVersions()
            .FirstOrDefault(version => string.Equals(version.Id, versionId, StringComparison.OrdinalIgnoreCase));

        InstanceDisplay = _instance?.Display ?? versionId;
        _baseVersion = _instance?.BaseVersionId ?? versionId;

        if (instanceChanged || dialogOwnedByOther)
        {
            // 切换实例时旧对话框必须立即失效并清理界面状态；正在进行的安装继续写入启动时快照的原实例。
            ResetDialogState();
        }
        else
        {
            CloseDialog();
        }

        BuildComponents();

        StatusText = _instance?.HasLoader == true
            ? $"当前加载器：{_instance?.LoaderText}。卸载后会恢复为原版启动。"
            : "选择要安装的加载器；安装会直接写入当前实例，存档与配置保留。";
    }

    private void BuildComponents()
    {
        Components.Clear();

        var loaderName = _instance?.LoaderName ?? "原版";
        var hasLoader = _instance?.HasLoader == true;

        Components.Add(new EngineComponent
        {
            Name = "Minecraft",
            Icon = LoaderIcons.ForLoader("原版"),
            IsBase = true,
            IsInstalled = true,
            Status = $"已安装 {_baseVersion}",
        });

        AddLoader(ModLoaderKind.Forge, "Forge", loaderName, hasLoader);
        AddLoader(ModLoaderKind.NeoForge, "NeoForge", loaderName, hasLoader);

        Components.Add(new EngineComponent
        {
            Name = "OptiFine",
            Icon = LoaderIcons.ForLoader("OptiFine"),
            Kind = ModLoaderKind.OptiFine,
            IsInstalled = string.Equals(loaderName, "OptiFine", StringComparison.OrdinalIgnoreCase),
            IsBlocked = hasLoader && !string.Equals(loaderName, "OptiFine", StringComparison.OrdinalIgnoreCase),
            IsUnsupported = !hasLoader,
            Status = string.Equals(loaderName, "OptiFine", StringComparison.OrdinalIgnoreCase)
                ? $"已安装 {_instance?.LoaderVersion}".Trim()
                : hasLoader
                    ? $"与 {loaderName} 不兼容"
                    : "需本地 jar，暂不支持",
        });

        AddLoader(ModLoaderKind.Fabric, "Fabric", loaderName, hasLoader);
        AddLoader(ModLoaderKind.Quilt, "Quilt", loaderName, hasLoader);
    }

    private void AddLoader(
        ModLoaderKind kind,
        string name,
        string loaderName,
        bool hasLoader)
    {
        var installed = hasLoader
                        && string.Equals(loaderName, ModLoaderService.DisplayName(kind), StringComparison.OrdinalIgnoreCase);

        var status = installed
            ? string.IsNullOrWhiteSpace(_instance?.LoaderVersion)
                ? "已安装"
                : $"已安装 {_instance?.LoaderVersion}"
            : hasLoader
                ? $"与 {loaderName} 不兼容"
                : "未安装";

        Components.Add(new EngineComponent
        {
            Name = name,
            Icon = LoaderIcons.ForLoader(name),
            Kind = kind,
            IsInstalled = installed,
            IsBlocked = hasLoader && !installed,
            Status = status,
        });
    }

    public ObservableCollection<LoaderVersionOption> LoaderVersions { get; } = new();

    public LoaderVersionOption? SelectedLoaderVersion
    {
        get => _selectedLoaderVersion;
        set
        {
            if (SetProperty(ref _selectedLoaderVersion, value))
            {
                OnPropertyChanged(nameof(CanConfirmInstall));
            }
        }
    }

    public bool IsDialogOpen
    {
        get => _isDialogOpen;
        private set
        {
            if (SetProperty(ref _isDialogOpen, value))
            {
                OnPropertyChanged(nameof(CanConfirmInstall));
            }
        }
    }

    public bool IsInstalling
    {
        get => _isInstalling;
        private set
        {
            if (SetProperty(ref _isInstalling, value))
            {
                OnPropertyChanged(nameof(CanConfirmInstall));
            }
        }
    }

    public bool IsLoadingVersions
    {
        get => _isLoadingVersions;
        private set
        {
            if (SetProperty(ref _isLoadingVersions, value))
            {
                OnPropertyChanged(nameof(CanConfirmInstall));
            }
        }
    }

    public double InstallProgress
    {
        get => _installProgress;
        private set => SetProperty(ref _installProgress, value);
    }

    public string InstallSpeedText
    {
        get => _installSpeedText;
        private set => SetProperty(ref _installSpeedText, value);
    }

    public ObservableCollection<InstallFileItem> InstallFiles => _installRows.Items;

    public string InstallStatus
    {
        get => _installStatus;
        private set => SetProperty(ref _installStatus, value);
    }

    public string DialogTitle
    {
        get => _dialogTitle;
        private set => SetProperty(ref _dialogTitle, value);
    }

    public string DialogSubtitle
    {
        get => _dialogSubtitle;
        private set => SetProperty(ref _dialogSubtitle, value);
    }

    public bool CanConfirmInstall =>
        IsDialogOpen && !IsInstalling && !IsLoadingVersions && SelectedLoaderVersion is not null;

    private bool IsCurrentInstance(string instanceId) =>
        string.Equals(_instanceId, instanceId, StringComparison.OrdinalIgnoreCase);

    private async Task OpenInstallAsync(EngineComponent? component)
    {
        if (IsInstalling || component?.Kind is null || !component.ShowInstall)
        {
            return;
        }

        _pendingKind = component.Kind;
        _dialogInstanceId = _instanceId;
        DialogTitle = $"安装 {component.Name}";
        DialogSubtitle = $"Minecraft {_baseVersion} · 安装到当前实例";
        LoaderVersions.Clear();
        SelectedLoaderVersion = null;
        InstallProgress = 0;
        InstallStatus = "正在获取可用版本…";
        IsDialogOpen = true;
        IsLoadingVersions = true;

        _loaderVersionsSession++;
        var session = _loaderVersionsSession;
        _loaderVersionsCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loaderVersionsCts = cts;

        try
        {
            var versions = await _stack.ModLoaders.ListLoaderVersionsAsync(component.Kind.Value, _baseVersion, cts.Token);
            if (cts.IsCancellationRequested || session != _loaderVersionsSession)
            {
                return;
            }

            foreach (var version in versions)
            {
                LoaderVersions.Add(version);
            }

            SelectedLoaderVersion = versions.FirstOrDefault(version => version.IsRecommended)
                                    ?? versions.FirstOrDefault();
            InstallStatus = versions.Count == 0
                ? "没有找到适用于该 Minecraft 版本的加载器版本。"
                : "选择版本后点「安装」。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 用户关闭了对话框，直接放弃本次结果
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || session != _loaderVersionsSession)
            {
                return;
            }

            _stack.Log.Error($"获取 {component.Name} 版本列表失败", ex);
            InstallStatus = "获取版本列表失败：" + ex.Message;
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_loaderVersionsCts, cts))
            {
                _loaderVersionsCts = null;
            }

            if (session == _loaderVersionsSession)
            {
                IsLoadingVersions = false;
            }
        }
    }

    private async Task InstallAsync()
    {
        if (_pendingKind is null || SelectedLoaderVersion is null || IsInstalling)
        {
            return;
        }

        if (_instance is null)
        {
            InstallStatus = "找不到当前实例，无法安装加载器。";
            return;
        }

        // 安装可能持续数分钟，期间用户可能切到别的实例；所有实例参数在开始时快照，await 后不再读可变字段。
        var kind = _pendingKind.Value;
        var loaderVersion = SelectedLoaderVersion.Version;
        var loaderName = ModLoaderService.DisplayName(kind);
        var instanceId = _instanceId;
        var baseVersionId = _baseVersion;
        var gameRoot = _stack.GameRoot;

        IsInstalling = true;
        InstallProgress = 0;
        _installRows.Clear();
        InstallStatus = $"正在安装 {loaderName} {loaderVersion}…";

        // 原地安装会覆盖版本 JSON，失败时用它恢复原版实例
        var versionJsonPath = VersionRepository.VersionJsonPath(gameRoot, instanceId);
        string? backupJson = null;
        var installed = false;

        try
        {
            if (File.Exists(versionJsonPath))
            {
                backupJson = await File.ReadAllTextAsync(versionJsonPath);
            }

            var progress = new Progress<InstallProgress>(value =>
            {
                // 安装期间切到别的实例后，后台安装继续写入原实例，但不再刷新新实例的界面状态。
                if (!IsCurrentInstance(instanceId))
                {
                    return;
                }

                InstallStatus = string.IsNullOrWhiteSpace(value.Stage)
                    ? InstallStatus
                    : value.Stage;
                InstallSpeedText = InstallFileItem.FormatSpeed(value.BytesPerSecond);
                _installRows.Update(value.ActiveFiles);
                InstallProgress = value.Fraction;
            });

            // 原版 JSON 按需拉取，只在内存里和加载器合并，然后写回当前实例。
            var baseVersion = await _stack.GetBaseVersionJsonAsync(baseVersionId);

            var loaderProfile = kind is ModLoaderKind.Fabric or ModLoaderKind.Quilt
                ? await _stack.ModLoaders.GetFabricLikeProfileAsync(kind, baseVersionId, loaderVersion)
                : await _stack.ModLoaders.GetForgeLikeVersionAsync(
                    kind,
                    gameRoot,
                    baseVersionId,
                    loaderVersion,
                    baseVersion,
                    VersionRepository.VersionJarPath(gameRoot, instanceId),
                    _stack.BuildInstallOptions(),
                    progress);

            var report = await _stack.Installer.InstallInstanceAsync(
                gameRoot, instanceId, baseVersion, loaderProfile,
                _stack.BuildInstallOptions(), progress);

            if (!report.Success)
            {
                throw new InvalidOperationException($"安装失败：{report.Failed} 个文件未能下载");
            }

            installed = true;
            if (IsCurrentInstance(instanceId))
            {
                InstallProgress = 1;
                IsDialogOpen = false;
            }

            _stack.RaiseChanged();
            _stack.Log.Info($"引擎管理安装 {loaderName} {loaderVersion} → 实例 {instanceId}");
        }
        catch (Exception ex)
        {
            // 恢复原版版本 JSON；已下载的共享库保留，不影响原版启动。
            if (backupJson is not null)
            {
                try
                {
                    await File.WriteAllTextAsync(versionJsonPath, backupJson);
                }
                catch (Exception restore)
                {
                    _stack.Log.Warn($"恢复实例 {instanceId} 的版本 JSON 失败", restore);
                }
            }

            _stack.Log.Error($"引擎管理安装 {loaderName} 失败", ex);
            if (IsCurrentInstance(instanceId))
            {
                InstallStatus = "安装失败：" + ex.Message;
            }
        }
        finally
        {
            InstallSpeedText = string.Empty;
            _installRows.Clear();
            IsInstalling = false;
        }

        if (!IsCurrentInstance(instanceId))
        {
            // 安装期间已切到别的实例：无论成功失败都强制清理旧对话框状态，
            // 不调用 Show(instanceId) 强切回旧实例，也不把旧实例状态写进新实例界面。
            ResetDialogState();
            return;
        }

        if (!installed)
        {
            return;
        }

        // 重新读取实例信息，让加载器状态与卸载按钮立即刷新
        Show(instanceId);
        StatusText = $"已为实例 {InstanceDisplay} 安装 {loaderName} {loaderVersion}，卸载后会恢复为原版启动。";
    }

    private void CloseDialog()
    {
        if (IsInstalling)
        {
            return;
        }

        ResetDialogState();
    }

    // 清理对话框界面与待安装状态；不触碰 IsInstalling，也不中断已经启动的后台安装。
    private void ResetDialogState()
    {
        // 让尚未返回的版本列表请求立即作废，安装按钮马上恢复可用。
        _loaderVersionsSession++;
        var cts = _loaderVersionsCts;
        _loaderVersionsCts = null;
        cts?.Cancel();

        IsDialogOpen = false;
        IsLoadingVersions = false;
        InstallSpeedText = string.Empty;
        _installRows.Clear();
        LoaderVersions.Clear();
        SelectedLoaderVersion = null;
        _pendingKind = null;
        _dialogInstanceId = string.Empty;
        DialogTitle = string.Empty;
        DialogSubtitle = string.Empty;
        InstallStatus = string.Empty;
    }

    private async Task UninstallAsync(EngineComponent? component)
    {
        if (component?.Kind is null || !component.ShowUninstall || _instance is null)
        {
            return;
        }

        var loaderName = ModLoaderService.DisplayName(component.Kind.Value);
        var baseVersion = _instance.BaseVersionId;

        if (string.IsNullOrWhiteSpace(baseVersion))
        {
            StatusText = "找不到原版基底，无法卸载加载器。";
            return;
        }

        var message = $"卸载 {loaderName}？\n\n"
                      + $"实例会恢复为原版 {baseVersion} 启动，mods / 存档 / 配置都会保留。";
        if (MessageBox.Show(message, "卸载加载器", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
        {
            return;
        }

        StatusText = $"正在卸载 {loaderName}…";

        try
        {
            if (await _stack.Instances.RemoveLoaderAsync(_stack.GameRoot, _instanceId, baseVersion))
            {
                _stack.RaiseChanged();
                Show(_instanceId);
                StatusText = $"已卸载 {loaderName}，实例已恢复为原版 {baseVersion}。";
            }
            else
            {
                StatusText = "卸载失败：找不到原版基底或版本 JSON 损坏。";
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"卸载 {loaderName} 失败", ex);
            StatusText = "卸载失败：" + ex.Message;
        }
    }
}
