using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Media;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;

namespace MCLauncher.App.ViewModels;

public sealed class InstanceSettingsViewModel : ViewModelBase
{
    private static readonly Regex WindowSizePattern =
        new(@"^\s*(\d{2,5})\s*[xX×*]\s*(\d{2,5})\s*$", RegexOptions.Compiled);

    private const string FollowGlobal = "跟随全局";
    private const string DefaultStatus = "留空表示跟随全局；点「保存实例设置」生效。";

    private readonly LauncherStack _stack;

    private string _instanceId = string.Empty;
    private InstalledVersionInfo? _instance;
    private string? _loadedInstanceId;
    private string _instanceDisplay = string.Empty;
    private string _instanceDirectory = string.Empty;
    private string _status = DefaultStatus;

    private string _displayName = string.Empty;
    private string _selectedIsolationOption = FollowGlobal;
    private string _maxMemory = string.Empty;
    private string _minMemory = string.Empty;
    private string _javaPath = string.Empty;
    private string _extraJvmArgs = string.Empty;
    private string _extraGameArgs = string.Empty;
    private string _selectedWindowMode = FollowGlobal;
    private string _windowSize = string.Empty;
    private string _versionType = string.Empty;
    private bool _forceVersionTypeDisplay;
    private string _iconPath = string.Empty;
    private ImageSource _iconPreview = LoaderIcons.ForLoader(null);

    public InstanceSettingsViewModel(LauncherStack stack)
    {
        _stack = stack;

        SaveCommand = new RelayCommand(Save);
        ResetCommand = new RelayCommand(Reset);
        BrowseJavaCommand = new RelayCommand(BrowseJava);
        BrowseIconCommand = new RelayCommand(BrowseIcon);
        ResetIconCommand = new RelayCommand(() => IconPath = string.Empty);
        OpenFolderCommand = new RelayCommand(OpenFolder);
    }

    public event EventHandler? Saved;

    public string InstanceId => _instanceId;

    public string InstanceDisplay
    {
        get => _instanceDisplay;
        private set => SetProperty(ref _instanceDisplay, value);
    }

    public string InstanceDirectory
    {
        get => _instanceDirectory;
        private set => SetProperty(ref _instanceDirectory, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public void Show(string versionId)
    {
        _instanceId = versionId;
        _instance = _stack.GetInstalledVersions()
            .FirstOrDefault(version => string.Equals(version.Id, versionId, StringComparison.OrdinalIgnoreCase));

        InstanceDisplay = _instance?.Display ?? versionId;
        InstanceDirectory = _stack.GetInstanceDirectory(versionId, _stack.IsIsolated(versionId));
        OnPropertyChanged(nameof(GlobalMemoryHint));

        // 每次进入都按磁盘值重读：上次未保存的编辑不能跨页面残留，否则保存会写入陈旧值。
        LoadFields();

        Status = DefaultStatus;
    }

    public IReadOnlyList<string> IsolationOptions { get; } = new[] { FollowGlobal, "开启", "关闭" };

    public IReadOnlyList<string> InstanceWindowModeOptions { get; } = new[]
    {
        FollowGlobal, "窗口化", "全屏", "最大化",
    };

    public IReadOnlyList<string> WindowSizePresets { get; } = new[]
    {
        "854x480",
        "1280x720",
        "1600x900",
        "1920x1080",
        "2560x1440",
        "3840x2160",
    };

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string SelectedIsolationOption
    {
        get => _selectedIsolationOption;
        set => SetProperty(ref _selectedIsolationOption, value);
    }

    public string MaxMemory
    {
        get => _maxMemory;
        set => SetProperty(ref _maxMemory, value);
    }

    public string MinMemory
    {
        get => _minMemory;
        set => SetProperty(ref _minMemory, value);
    }

    public string JavaPath
    {
        get => _javaPath;
        set => SetProperty(ref _javaPath, value);
    }

    public string ExtraJvmArgs
    {
        get => _extraJvmArgs;
        set => SetProperty(ref _extraJvmArgs, value);
    }

    public string ExtraGameArgs
    {
        get => _extraGameArgs;
        set => SetProperty(ref _extraGameArgs, value);
    }

    public string SelectedWindowMode
    {
        get => _selectedWindowMode;
        set
        {
            if (SetProperty(ref _selectedWindowMode, value))
            {
                OnPropertyChanged(nameof(IsWindowSizeEnabled));
            }
        }
    }

    // 只有明确选择窗口化时窗口大小才可编辑；全屏 / 最大化 / 跟随全局下不生效。
    public bool IsWindowSizeEnabled => SelectedWindowMode == "窗口化";

    public string WindowSize
    {
        get => _windowSize;
        set => SetProperty(ref _windowSize, value);
    }

    public string VersionType
    {
        get => _versionType;
        set => SetProperty(ref _versionType, value);
    }

    // Fabric/Forge 等加载器实例默认不显示版本类型，勾选后允许生成临时客户端副本
    public bool ForceVersionTypeDisplay
    {
        get => _forceVersionTypeDisplay;
        set => SetProperty(ref _forceVersionTypeDisplay, value);
    }

    // 自定义实例图标；留空时按实例加载器使用内置 logo。
    public string IconPath
    {
        get => _iconPath;
        set
        {
            if (SetProperty(ref _iconPath, value))
            {
                UpdateIconPreview();
            }
        }
    }

    public ImageSource IconPreview
    {
        get => _iconPreview;
        private set => SetProperty(ref _iconPreview, value);
    }

    public string GlobalMemoryHint =>
        $"全局：最大 {_stack.Config.Settings.MaxMemoryMb} MB / 初始 {_stack.Config.Settings.MinMemoryMb} MB";

    public ICommand SaveCommand { get; }

    public ICommand ResetCommand { get; }

    public ICommand BrowseJavaCommand { get; }

    public ICommand BrowseIconCommand { get; }

    public ICommand ResetIconCommand { get; }

    public ICommand OpenFolderCommand { get; }

    private void LoadFields()
    {
        _loadedInstanceId = _instanceId;
        var config = _stack.Instances.Load(_stack.GameRoot, _instanceId);

        DisplayName = _instanceId;
        SelectedIsolationOption = config.Isolated switch
        {
            true => "开启",
            false => "关闭",
            _ => FollowGlobal,
        };
        MaxMemory = config.MaxMemoryMb?.ToString() ?? string.Empty;
        MinMemory = config.MinMemoryMb?.ToString() ?? string.Empty;
        JavaPath = config.JavaPath ?? string.Empty;
        ExtraJvmArgs = config.ExtraJvmArgs ?? string.Empty;
        ExtraGameArgs = config.ExtraGameArgs ?? string.Empty;
        SelectedWindowMode = config.WindowMode switch
        {
            GameWindowMode.Windowed => "窗口化",
            GameWindowMode.Fullscreen => "全屏",
            GameWindowMode.Maximized => "最大化",
            _ => FollowGlobal,
        };
        // 只有窗口化模式会保留实例尺寸；其它模式读到的旧宽高视为无效，不显示禁用输入框里的残留值。
        WindowSize = config.WindowMode == GameWindowMode.Windowed
                     && config.Width > 0
                     && config.Height > 0
            ? $"{config.Width}x{config.Height}"
            : string.Empty;
        VersionType = config.VersionType ?? string.Empty;
        ForceVersionTypeDisplay = config.ForceVersionTypeDisplay == true;
        IconPath = config.IconPath ?? string.Empty;
        UpdateIconPreview();

        Status = DefaultStatus;
    }

    private void Save()
    {
        if (_instanceId.Length == 0)
        {
            return;
        }

        if (!TryParseOptionalPositiveInt(MaxMemory, "最大内存", out var maxMemory) ||
            !TryParseOptionalPositiveInt(MinMemory, "初始内存", out var minMemory))
        {
            return;
        }

        // 窗口尺寸只在窗口化模式下生效；其它模式输入框被禁用，不再校验也不保存旧宽高。
        var isWindowed = SelectedWindowMode == "窗口化";
        int? width = null;
        int? height = null;
        if (isWindowed && !TryParseOptionalWindowSize(WindowSize, out width, out height))
        {
            return;
        }

        var desiredName = DisplayName.Trim();
        var renamed = false;

        try
        {
            // 实例名就是 versions 下的目录名，改名要连目录和版本文件一起动。
            if (desiredName.Length > 0 &&
                !string.Equals(desiredName, _instanceId, StringComparison.OrdinalIgnoreCase))
            {
                var previousId = _instanceId;
                var newId = _stack.Instances.RenameInstance(_stack.GameRoot, previousId, desiredName);

                if (!string.Equals(newId, previousId, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(_stack.Config.Settings.SelectedInstanceId, previousId,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        _stack.Config.Settings.SelectedInstanceId = newId;
                    }

                    _instanceId = newId;
                    _loadedInstanceId = newId;
                    DisplayName = newId;
                    renamed = true;
                }
            }

            var config = _stack.Instances.Load(_stack.GameRoot, _instanceId);

            config.Isolated = SelectedIsolationOption switch
            {
                "开启" => true,
                "关闭" => false,
                _ => null,
            };
            config.MaxMemoryMb = maxMemory;
            config.MinMemoryMb = minMemory;
            config.JavaPath = NormalizeOptional(JavaPath);
            config.ExtraJvmArgs = NormalizeOptional(ExtraJvmArgs);
            config.ExtraGameArgs = NormalizeOptional(ExtraGameArgs);
            config.WindowMode = SelectedWindowMode switch
            {
                "窗口化" => GameWindowMode.Windowed,
                "全屏" => GameWindowMode.Fullscreen,
                "最大化" => GameWindowMode.Maximized,
                _ => null,
            };
            // 跟随全局 / 全屏 / 最大化的实例不保留窗口尺寸，避免启动时继续覆盖全局默认宽高。
            config.Width = isWindowed ? width : (int?)null;
            config.Height = isWindowed ? height : (int?)null;
            config.VersionType = NormalizeOptional(VersionType);
            config.ForceVersionTypeDisplay = ForceVersionTypeDisplay ? true : null;
            config.IconPath = NormalizeOptional(IconPath);

            _stack.Instances.Save(_stack.GameRoot, _instanceId, config);

            _instance = _stack.GetInstalledVersions()
                .FirstOrDefault(version => string.Equals(version.Id, _instanceId, StringComparison.OrdinalIgnoreCase));
            InstanceDisplay = _instance?.Display ?? _instanceId;
            InstanceDirectory = _stack.GetInstanceDirectory(_instanceId, _stack.IsIsolated(_instanceId));

            Status = renamed
                ? $"实例已重命名为 {_instanceId}，版本目录已同步。"
                : $"实例设置已保存，下次启动 {InstanceDisplay} 时生效。";
            _stack.Log.Info($"已保存实例设置：{_instanceId}");
            _stack.RaiseChanged();
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"保存实例设置失败：{_instanceId}", ex);
            Status = "保存失败：" + ex.Message;
        }
    }

    private void Reset()
    {
        if (_instanceId.Length == 0)
        {
            return;
        }

        try
        {
            var config = _stack.Instances.Load(_stack.GameRoot, _instanceId);

            config.Isolated = null;
            config.MaxMemoryMb = null;
            config.MinMemoryMb = null;
            config.JavaPath = null;
            config.ExtraJvmArgs = null;
            config.ExtraGameArgs = null;
            config.WindowMode = null;
            config.Width = null;
            config.Height = null;
            config.VersionType = null;
            config.ForceVersionTypeDisplay = null;
            config.IconPath = null;

            _stack.Instances.Save(_stack.GameRoot, _instanceId, config);

            _loadedInstanceId = null;
            _instance = _stack.GetInstalledVersions()
                .FirstOrDefault(version => string.Equals(version.Id, _instanceId, StringComparison.OrdinalIgnoreCase));
            InstanceDisplay = _instance?.Display ?? _instanceId;
            InstanceDirectory = _stack.GetInstanceDirectory(_instanceId, _stack.IsIsolated(_instanceId));
            LoadFields();

            Status = "已恢复默认，全部跟随全局设置。";
            _stack.RaiseChanged();
            Saved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _stack.Log.Error($"重置实例设置失败：{_instanceId}", ex);
            Status = "重置失败：" + ex.Message;
        }
    }

    private bool TryParseOptionalPositiveInt(string text, string label, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!int.TryParse(text.Trim(), out var parsed) || parsed <= 0)
        {
            Status = $"{label}需要是正整数，留空表示跟随全局。";
            return false;
        }

        value = parsed;
        return true;
    }

    private bool TryParseOptionalWindowSize(string text, out int? width, out int? height)
    {
        width = null;
        height = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var match = WindowSizePattern.Match(text);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out var parsedWidth)
            || !int.TryParse(match.Groups[2].Value, out var parsedHeight)
            || parsedWidth < 100 || parsedHeight < 100)
        {
            Status = "窗口大小需要写成「宽x高」，例如 1280x720；留空表示跟随全局。";
            return false;
        }

        width = parsedWidth;
        height = parsedHeight;
        return true;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void UpdateIconPreview() =>
        IconPreview = LoaderIcons.ForInstance(IconPath, _instance?.LoaderName);

    private void BrowseIcon()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择实例图标",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            IconPath = dialog.FileName;
        }
    }

    private void BrowseJava()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择该实例使用的 java 可执行文件",
            Filter = "java 可执行文件|java.exe;javaw.exe|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            JavaPath = dialog.FileName;
        }
    }

    private void OpenFolder()
    {
        if (_instanceId.Length == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(InstanceDirectory);
            Process.Start(new ProcessStartInfo { FileName = InstanceDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开实例目录失败：{_instanceId}", ex);
            Status = "打开目录失败：" + ex.Message;
        }
    }
}
