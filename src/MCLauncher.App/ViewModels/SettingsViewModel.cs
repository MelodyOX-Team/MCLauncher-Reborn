using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Threading;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services;

namespace MCLauncher.App.ViewModels;

public sealed class DownloadSourceChoice
{
    public required DownloadSourcePreference Value { get; init; }

    public required string Label { get; init; }
}

public sealed class ContentSourceChoice
{
    public required ResourceSource Value { get; init; }

    public required string Label { get; init; }
}

public sealed class ProcessPriorityChoice
{
    public required GameProcessPriority Value { get; init; }

    public required string Label { get; init; }
}

public sealed class LauncherVisibilityChoice
{
    public required LauncherVisibilityMode Value { get; init; }

    public required string Label { get; init; }
}

public sealed class SettingsViewModel : ViewModelBase
{
    private static readonly Regex WindowSizePattern =
        new(@"^\s*(\d{2,5})\s*[xX×*]\s*(\d{2,5})\s*$", RegexOptions.Compiled);

    // 内存输入允许的范围（MB），越界值在读写时统一钳制。
    private const int MemoryFloorMb = 512;
    private const int MemoryCapMb = 32768;

    private readonly LauncherStack _stack;
    private readonly AsyncRelayCommand _detectJavaCommand;
    private readonly DispatcherTimer _backgroundApplyTimer;

    private string _statusText = "修改会立即生效，点「保存设置」可立即写入磁盘";
    private bool _isBusy;
    private DetectedJava? _selectedJava;

    public SettingsViewModel(LauncherStack stack)
    {
        _stack = stack;

        // 输入框逐字符触发，网络模式下会刷出大量请求，停手 600ms 再应用。
        _backgroundApplyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _backgroundApplyTimer.Tick += OnBackgroundApplyTimerTick;

        SaveCommand = new RelayCommand(Save);
        BrowseGameFolderCommand = new RelayCommand(BrowseGameFolder);
        BrowseJavaCommand = new RelayCommand(BrowseJava);
        BrowseBackgroundFileCommand = new RelayCommand(BrowseBackgroundFile);
        BrowseBackgroundFolderCommand = new RelayCommand(BrowseBackgroundFolder);
        OpenBackgroundFolderCommand = new RelayCommand(OpenBackgroundFolder);
        BrowseWorkingDirectoryCommand = new RelayCommand(BrowseWorkingDirectory);
        OpenLogDirectoryCommand = new RelayCommand(OpenLogDirectory);
        _detectJavaCommand = new AsyncRelayCommand(DetectJavaAsync);
        DetectJavaCommand = _detectJavaCommand;

        foreach (var java in _stack.Config.Settings.DetectedJavas)
        {
            Javas.Add(java);
        }

        SyncSelectedJava();
    }

    public ObservableCollection<DetectedJava> Javas { get; } = new();

    public int MaxMemoryMb
    {
        get => Math.Clamp(_stack.Config.Settings.MaxMemoryMb, MemoryFloorMb, MemoryCapMb);
        set
        {
            var clamped = Math.Clamp(value, MemoryFloorMb, MemoryCapMb);
            if (_stack.Config.Settings.MaxMemoryMb == clamped)
            {
                // 输入越界但实际值未变时也要通知界面回写，避免输入框继续显示被钳制前的数字。
                if (value != clamped)
                {
                    OnPropertyChanged();
                }

                return;
            }

            _stack.Config.Settings.MaxMemoryMb = clamped;
            OnPropertyChanged();
        }
    }

    public int MinMemoryMb
    {
        get => Math.Clamp(_stack.Config.Settings.MinMemoryMb, MemoryFloorMb, MemoryCapMb);
        set
        {
            var clamped = Math.Clamp(value, MemoryFloorMb, MemoryCapMb);
            if (_stack.Config.Settings.MinMemoryMb == clamped)
            {
                // 输入越界但实际值未变时也要通知界面回写，避免输入框继续显示被钳制前的数字。
                if (value != clamped)
                {
                    OnPropertyChanged();
                }

                return;
            }

            _stack.Config.Settings.MinMemoryMb = clamped;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<DownloadSourceChoice> DownloadSourceChoices { get; } = new[]
    {
        new DownloadSourceChoice
        {
            Value = DownloadSourcePreference.Auto,
            Label = "自动选择下载源",
        },
        new DownloadSourceChoice
        {
            Value = DownloadSourcePreference.Official,
            Label = "尽量使用官方源",
        },
        new DownloadSourceChoice
        {
            Value = DownloadSourcePreference.Mirror,
            Label = "尽量使用镜像源",
        },
    };

    public IReadOnlyList<ContentSourceChoice> ContentSourceChoices { get; } = new[]
    {
        new ContentSourceChoice { Value = ResourceSource.Modrinth, Label = "Modrinth" },
        new ContentSourceChoice { Value = ResourceSource.CurseForge, Label = "CurseForge" },
    };

    public DownloadSourcePreference VersionListSource
    {
        get => _stack.Config.Settings.VersionListSource;
        set
        {
            if (_stack.Config.Settings.VersionListSource == value)
            {
                return;
            }

            _stack.Config.Settings.VersionListSource = value;
            _stack.Resolver.VersionListSource = value;
            OnPropertyChanged();
        }
    }

    public DownloadSourcePreference FileSource
    {
        get => _stack.Config.Settings.FileSource;
        set
        {
            if (_stack.Config.Settings.FileSource == value)
            {
                return;
            }

            _stack.Config.Settings.FileSource = value;
            _stack.Resolver.FileSource = value;
            OnPropertyChanged();
        }
    }

    public ResourceSource DefaultContentSource
    {
        get => _stack.Config.Settings.DefaultContentSource;
        set
        {
            if (_stack.Config.Settings.DefaultContentSource == value)
            {
                return;
            }

            _stack.Config.Settings.DefaultContentSource = value;
            OnPropertyChanged();
        }
    }

    public string VersionType
    {
        get => _stack.Config.Settings.VersionType;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (string.Equals(_stack.Config.Settings.VersionType, trimmed, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.VersionType = trimmed;
            OnPropertyChanged();
        }
    }

    public bool AutoDownloadThreads
    {
        get => _stack.Config.Settings.AutoDownloadThreads;
        set
        {
            if (_stack.Config.Settings.AutoDownloadThreads == value)
            {
                return;
            }

            _stack.Config.Settings.AutoDownloadThreads = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CustomDownloadThreads));
            OnPropertyChanged(nameof(DownloadThreadsText));
        }
    }

    public bool CustomDownloadThreads
    {
        get => !_stack.Config.Settings.AutoDownloadThreads;
        set => AutoDownloadThreads = !value;
    }

    public int DownloadThreads
    {
        get => Math.Clamp(_stack.Config.Settings.DownloadThreads, 1, AppSettings.MaxThreadCount);
        set
        {
            var clamped = Math.Clamp(value, 1, AppSettings.MaxThreadCount);
            if (_stack.Config.Settings.DownloadThreads == clamped)
            {
                return;
            }

            _stack.Config.Settings.DownloadThreads = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadThreadsText));
        }
    }

    public string DownloadThreadsText => _stack.Config.Settings.AutoDownloadThreads
        ? $"自动（{AppSettings.AutoThreadCount} 线程）"
        : $"{_stack.Config.Settings.DownloadThreads} 线程";

    public string BackgroundFolderPath => BackgroundPicker.FolderPath(AppContext.BaseDirectory);

    public bool IsThemeSystem
    {
        get => _stack.Config.Settings.Theme == AppTheme.System;
        set
        {
            if (value)
            {
                SetTheme(AppTheme.System);
            }
        }
    }

    public bool IsThemeLight
    {
        get => _stack.Config.Settings.Theme == AppTheme.Light;
        set
        {
            if (value)
            {
                SetTheme(AppTheme.Light);
            }
        }
    }

    public bool IsThemeDark
    {
        get => _stack.Config.Settings.Theme == AppTheme.Dark;
        set
        {
            if (value)
            {
                SetTheme(AppTheme.Dark);
            }
        }
    }

    private void SetTheme(AppTheme theme)
    {
        _stack.Config.Settings.Theme = theme;
        ThemeService.Apply(theme);

        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
    }

    public bool IsBackgroundDefault
    {
        get => _stack.Config.Settings.BackgroundMode == BackgroundMode.None;
        set
        {
            if (value)
            {
                SetBackgroundMode(BackgroundMode.None);
            }
        }
    }

    public bool IsBackgroundFolder
    {
        get => _stack.Config.Settings.BackgroundMode == BackgroundMode.Folder;
        set
        {
            if (value)
            {
                SetBackgroundMode(BackgroundMode.Folder);
            }
        }
    }

    public bool IsBackgroundCustom
    {
        get => _stack.Config.Settings.BackgroundMode == BackgroundMode.Custom;
        set
        {
            if (value)
            {
                SetBackgroundMode(BackgroundMode.Custom);
            }
        }
    }

    public bool IsBackgroundNetwork
    {
        get => _stack.Config.Settings.BackgroundMode == BackgroundMode.Network;
        set
        {
            if (value)
            {
                SetBackgroundMode(BackgroundMode.Network);
            }
        }
    }

    public string BackgroundCustomPath
    {
        get => _stack.Config.Settings.BackgroundCustomPath ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.BackgroundCustomPath, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.BackgroundCustomPath = normalized;
            OnPropertyChanged();
            ScheduleBackgroundApply();
        }
    }

    public string BackgroundUrl
    {
        get => _stack.Config.Settings.BackgroundUrl ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.BackgroundUrl, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.BackgroundUrl = normalized;
            OnPropertyChanged();
            ScheduleBackgroundApply();
        }
    }

    private bool _backgroundDirty;

    // 每次切页都重设背景在网络模式下等于重新下载一次，离开设置页时才刷新。
    public bool IsBackgroundDirty => _backgroundDirty;

    public void ClearBackgroundDirty() => _backgroundDirty = false;

    private void ApplyBackgroundNow()
    {
        _backgroundApplyTimer.Stop();
        App.RefreshBackground();
        _backgroundDirty = false;
    }

    private void ScheduleBackgroundApply()
    {
        _backgroundDirty = true;
        _backgroundApplyTimer.Stop();
        _backgroundApplyTimer.Start();
    }

    private void OnBackgroundApplyTimerTick(object? sender, EventArgs e)
    {
        _backgroundApplyTimer.Stop();
        if (_backgroundDirty)
        {
            App.RefreshBackground();
            _backgroundDirty = false;
        }
    }

    private void SetBackgroundMode(BackgroundMode mode)
    {
        var settings = _stack.Config.Settings;
        if (settings.BackgroundMode == mode)
        {
            return;
        }

        settings.BackgroundMode = mode;
        settings.BackgroundModeConfigured = true;

        if (mode == BackgroundMode.Folder)
        {
            BackgroundPicker.EnsureFolder(AppContext.BaseDirectory, _stack.Log);
        }

        ApplyBackgroundNow();

        OnPropertyChanged(nameof(IsBackgroundDefault));
        OnPropertyChanged(nameof(IsBackgroundFolder));
        OnPropertyChanged(nameof(IsBackgroundCustom));
        OnPropertyChanged(nameof(IsBackgroundNetwork));
    }

    public bool DefaultIsolation
    {
        get => _stack.Config.Settings.DefaultIsolation;
        set
        {
            if (_stack.Config.Settings.DefaultIsolation == value)
            {
                return;
            }

            _stack.Config.Settings.DefaultIsolation = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<string> WindowSizePresets { get; } = new[]
    {
        "854x480",
        "1280x720",
        "1600x900",
        "1920x1080",
        "2560x1440",
        "3840x2160",
    };

    public bool IsWindowed
    {
        get => _stack.Config.Settings.WindowMode == GameWindowMode.Windowed;
        set
        {
            if (value)
            {
                SetWindowMode(GameWindowMode.Windowed);
            }
        }
    }

    public bool IsFullscreen
    {
        get => _stack.Config.Settings.WindowMode == GameWindowMode.Fullscreen;
        set
        {
            if (value)
            {
                SetWindowMode(GameWindowMode.Fullscreen);
            }
        }
    }

    public bool IsMaximized
    {
        get => _stack.Config.Settings.WindowMode == GameWindowMode.Maximized;
        set
        {
            if (value)
            {
                SetWindowMode(GameWindowMode.Maximized);
            }
        }
    }

    public string GameWindowSize
    {
        get
        {
            var settings = _stack.Config.Settings;
            return settings.DefaultWidth > 0 && settings.DefaultHeight > 0
                ? $"{settings.DefaultWidth}x{settings.DefaultHeight}"
                : "854x480";
        }
        set
        {
            var match = WindowSizePattern.Match(value ?? string.Empty);
            if (!match.Success
                || !int.TryParse(match.Groups[1].Value, out var width)
                || !int.TryParse(match.Groups[2].Value, out var height)
                || width < 100 || height < 100)
            {
                OnPropertyChanged();
                return;
            }

            var settings = _stack.Config.Settings;
            if (settings.DefaultWidth == width && settings.DefaultHeight == height)
            {
                return;
            }

            settings.DefaultWidth = width;
            settings.DefaultHeight = height;
            OnPropertyChanged();
        }
    }

    private void SetWindowMode(GameWindowMode mode)
    {
        var settings = _stack.Config.Settings;
        if (settings.WindowMode == mode)
        {
            return;
        }

        settings.WindowMode = mode;
        OnPropertyChanged(nameof(IsWindowed));
        OnPropertyChanged(nameof(IsFullscreen));
        OnPropertyChanged(nameof(IsMaximized));
    }

    public string GameFolder
    {
        get => _stack.Config.Settings.SelectedGameFolder ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value)
                ? null
                : LauncherStack.NormalizeGameFolder(value.Trim());

            if (string.Equals(_stack.Config.Settings.SelectedGameFolder, normalized, StringComparison.Ordinal))
            {
                return;
            }

            if (normalized is null)
            {
                // 清空输入时显式回退到默认目录：与 GameRoot 的默认解析保持一致，并触发全局刷新。
                var defaultFolder = LauncherStack.NormalizeGameFolder(
                    Path.Combine(AppContext.BaseDirectory, ".minecraft"));
                _stack.Config.EnsureDefaultGameFolder(AppContext.BaseDirectory);

                if (!_stack.SelectGameFolder(defaultFolder))
                {
                    StatusText = $"默认目录不可用，已保留原设置：{_stack.GameRoot}";
                }
            }
            else if (Directory.Exists(normalized))
            {
                _stack.SelectGameFolder(normalized);
            }
            else
            {
                // 手输错路径不能直接落盘：整个启动器会按错误目录工作且界面没有提示。
                StatusText = $"目录不存在，已保留原设置：{normalized}";
            }

            // 无论成功与否都刷新显示，失败时输入框回滚到旧值。
            OnPropertyChanged();
        }
    }

    public string JavaPath
    {
        get => _stack.Config.Settings.JavaPath ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.JavaPath, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.JavaPath = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(JavaHint));
            SyncSelectedJava();
        }
    }

    public DetectedJava? SelectedJava
    {
        get => _selectedJava;
        set
        {
            if (!SetProperty(ref _selectedJava, value) || value is null)
            {
                return;
            }

            JavaPath = value.Path;
            _stack.Config.Save();
        }
    }

    public string JavaHint => string.IsNullOrWhiteSpace(_stack.Config.Settings.JavaPath)
        ? "留空时按版本要求自动挑选；缺少合适版本会在启动时自动下载 Zulu JDK。"
        : "已手动指定：适配当前版本时优先使用，不匹配时自动改用合适版本。";

    private void SyncSelectedJava()
    {
        var path = _stack.Config.Settings.JavaPath;
        var match = string.IsNullOrWhiteSpace(path)
            ? null
            : Javas.FirstOrDefault(j => string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase));

        if (ReferenceEquals(_selectedJava, match))
        {
            return;
        }

        _selectedJava = match;
        OnPropertyChanged(nameof(SelectedJava));
    }

    public string ExtraJvmArgs
    {
        get => _stack.Config.Settings.ExtraJvmArgs ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.ExtraJvmArgs, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.ExtraJvmArgs = normalized;
            OnPropertyChanged();
        }
    }

    public string ExtraGameArgs
    {
        get => _stack.Config.Settings.ExtraGameArgs ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.ExtraGameArgs, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.ExtraGameArgs = normalized;
            OnPropertyChanged();
        }
    }

    public QuickPlayMode QuickPlayMode
    {
        get => _stack.Config.Settings.QuickPlayMode;
        set
        {
            if (_stack.Config.Settings.QuickPlayMode == value)
            {
                return;
            }

            _stack.Config.Settings.QuickPlayMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsQuickPlayNone));
            OnPropertyChanged(nameof(IsQuickPlayMultiplayer));
            OnPropertyChanged(nameof(IsQuickPlaySingleplayer));
            OnPropertyChanged(nameof(IsQuickPlayRealms));
        }
    }

    public bool IsQuickPlayNone
    {
        get => QuickPlayMode == QuickPlayMode.None;
        set
        {
            if (value)
            {
                QuickPlayMode = QuickPlayMode.None;
            }
        }
    }

    public bool IsQuickPlayMultiplayer
    {
        get => QuickPlayMode == QuickPlayMode.Multiplayer;
        set
        {
            if (value)
            {
                QuickPlayMode = QuickPlayMode.Multiplayer;
            }
        }
    }

    public bool IsQuickPlaySingleplayer
    {
        get => QuickPlayMode == QuickPlayMode.Singleplayer;
        set
        {
            if (value)
            {
                QuickPlayMode = QuickPlayMode.Singleplayer;
            }
        }
    }

    public bool IsQuickPlayRealms
    {
        get => QuickPlayMode == QuickPlayMode.Realms;
        set
        {
            if (value)
            {
                QuickPlayMode = QuickPlayMode.Realms;
            }
        }
    }

    public string QuickPlayServer
    {
        get => _stack.Config.Settings.QuickPlayServer ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.QuickPlayServer, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.QuickPlayServer = normalized;
            OnPropertyChanged();
        }
    }

    public string QuickPlayWorld
    {
        get => _stack.Config.Settings.QuickPlayWorld ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.QuickPlayWorld, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.QuickPlayWorld = normalized;
            OnPropertyChanged();
        }
    }

    public string QuickPlayRealmsId
    {
        get => _stack.Config.Settings.QuickPlayRealmsId ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.QuickPlayRealmsId, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.QuickPlayRealmsId = normalized;
            OnPropertyChanged();
        }
    }

    public string LaunchWorkingDirectory
    {
        get => _stack.Config.Settings.LaunchWorkingDirectory ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.LaunchWorkingDirectory, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.LaunchWorkingDirectory = normalized;
            OnPropertyChanged();
        }
    }

    // 每行 NAME=VALUE。
    public string EnvironmentVariablesText
    {
        get => _stack.Config.Settings.EnvironmentVariablesText ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value;
            if (string.Equals(_stack.Config.Settings.EnvironmentVariablesText, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.EnvironmentVariablesText = normalized;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ProcessPriorityChoice> ProcessPriorityChoices { get; } = new[]
    {
        new ProcessPriorityChoice { Value = GameProcessPriority.Low, Label = "低" },
        new ProcessPriorityChoice { Value = GameProcessPriority.BelowNormal, Label = "低于正常" },
        new ProcessPriorityChoice { Value = GameProcessPriority.Normal, Label = "正常" },
        new ProcessPriorityChoice { Value = GameProcessPriority.AboveNormal, Label = "高于正常" },
        new ProcessPriorityChoice { Value = GameProcessPriority.High, Label = "高" },
        new ProcessPriorityChoice { Value = GameProcessPriority.RealTime, Label = "实时（通常需要管理员权限）" },
    };

    public GameProcessPriority ProcessPriority
    {
        get => _stack.Config.Settings.ProcessPriority;
        set
        {
            if (_stack.Config.Settings.ProcessPriority == value)
            {
                return;
            }

            _stack.Config.Settings.ProcessPriority = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<LauncherVisibilityChoice> LauncherVisibilityChoices { get; } = new[]
    {
        new LauncherVisibilityChoice { Value = LauncherVisibilityMode.KeepVisible, Label = "保持启动器可见" },
        new LauncherVisibilityChoice { Value = LauncherVisibilityMode.Hide, Label = "隐藏启动器" },
        new LauncherVisibilityChoice { Value = LauncherVisibilityMode.Close, Label = "退出启动器" },
        new LauncherVisibilityChoice { Value = LauncherVisibilityMode.HideAndReopen, Label = "隐藏，游戏结束后重新打开" },
    };

    public LauncherVisibilityMode LauncherVisibility
    {
        get => _stack.Config.Settings.LauncherVisibility;
        set
        {
            if (_stack.Config.Settings.LauncherVisibility == value)
            {
                return;
            }

            _stack.Config.Settings.LauncherVisibility = value;
            OnPropertyChanged();
        }
    }

    public bool SkipIntegrityCheck
    {
        get => _stack.Config.Settings.SkipIntegrityCheck;
        set
        {
            if (_stack.Config.Settings.SkipIntegrityCheck == value)
            {
                return;
            }

            _stack.Config.Settings.SkipIntegrityCheck = value;
            OnPropertyChanged();
        }
    }

    public string WrapperCommand
    {
        get => _stack.Config.Settings.WrapperCommand ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.WrapperCommand, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.WrapperCommand = normalized;
            OnPropertyChanged();
        }
    }

    public string PreLaunchCommand
    {
        get => _stack.Config.Settings.PreLaunchCommand ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.PreLaunchCommand, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.PreLaunchCommand = normalized;
            OnPropertyChanged();
        }
    }

    public string PostLaunchCommand
    {
        get => _stack.Config.Settings.PostLaunchCommand ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_stack.Config.Settings.PostLaunchCommand, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _stack.Config.Settings.PostLaunchCommand = normalized;
            OnPropertyChanged();
        }
    }

    public string ConfigDirectory => _stack.Config.ConfigDirectory;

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
                _detectJavaCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public ICommand SaveCommand { get; }

    public ICommand BrowseGameFolderCommand { get; }

    public ICommand BrowseJavaCommand { get; }

    public ICommand BrowseBackgroundFileCommand { get; }

    public ICommand BrowseBackgroundFolderCommand { get; }

    public ICommand OpenBackgroundFolderCommand { get; }

    public ICommand BrowseWorkingDirectoryCommand { get; }

    public ICommand OpenLogDirectoryCommand { get; }

    public ICommand DetectJavaCommand { get; }

    private void Save()
    {
        var backgroundChanged = _backgroundDirty;
        var saved = _stack.Config.Save();
        _backgroundApplyTimer.Stop();

        // 只有背景相关字段改过才重设背景：网络模式会重新下载，无条件刷新会先闪回默认底图。
        if (backgroundChanged)
        {
            App.RefreshBackground();
            ClearBackgroundDirty();
        }

        if (!saved)
        {
            StatusText = "设置保存失败：请检查配置目录是否可写，详情见日志。";
            _stack.Log.Warn("设置保存失败");
            return;
        }

        StatusText = $"已保存到 {_stack.Config.ConfigDirectory}";
        _stack.Log.Info("设置已保存");
        _stack.RaiseChanged();
    }

    private void BrowseGameFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择游戏目录（.minecraft）",
            Multiselect = false,
        };

        if (Directory.Exists(GameFolder))
        {
            dialog.InitialDirectory = GameFolder;
        }

        if (dialog.ShowDialog() == true)
        {
            GameFolder = dialog.FolderName;
            _stack.Config.Save();
        }
    }

    private void BrowseJava()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 java 可执行文件",
            Filter = "java 可执行文件|java.exe;javaw.exe|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            JavaPath = dialog.FileName;
            _stack.Config.Save();
        }
    }

    private void BrowseBackgroundFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择背景图片",
            Filter = "图片|*.jpg;*.jpeg;*.png;*.bmp;*.gif|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            BackgroundCustomPath = dialog.FileName;
            SetBackgroundMode(BackgroundMode.Custom);
        }
    }

    private void BrowseBackgroundFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择背景图片目录",
            Multiselect = false,
        };

        if (dialog.ShowDialog() == true)
        {
            BackgroundCustomPath = dialog.FolderName;
            SetBackgroundMode(BackgroundMode.Custom);
        }
    }

    private void OpenBackgroundFolder()
    {
        BackgroundPicker.EnsureFolder(AppContext.BaseDirectory, _stack.Log);
        var folder = BackgroundPicker.FolderPath(AppContext.BaseDirectory);

        try
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开背景图目录失败：{folder}", ex);
            StatusText = "打开 bgskin 目录失败：" + ex.Message;
        }
    }

    private void BrowseWorkingDirectory()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择游戏运行路径",
            Multiselect = false,
        };

        if (Directory.Exists(LaunchWorkingDirectory))
        {
            dialog.InitialDirectory = LaunchWorkingDirectory;
        }

        if (dialog.ShowDialog() == true)
        {
            LaunchWorkingDirectory = dialog.FolderName;
        }
    }

    private void OpenLogDirectory()
    {
        var folder = Path.Combine(_stack.Config.ConfigDirectory, "logs");

        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _stack.Log.Warn($"打开日志目录失败：{folder}", ex);
            StatusText = "打开日志目录失败：" + ex.Message;
        }
    }

    private async Task DetectJavaAsync()
    {
        IsBusy = true;
        StatusText = "正在探测本机 Java（可能需要十几秒）…";

        try
        {
            var detected = await Task.Run(() => _stack.Java.Detect(forceRefresh: true));

            Javas.Clear();
            _stack.Config.Settings.DetectedJavas.Clear();

            foreach (var java in detected)
            {
                var item = new DetectedJava
                {
                    Path = java.Path,
                    RawVersion = java.RawVersion,
                    MajorVersion = java.MajorVersion,
                    Is64Bit = java.Is64Bit,
                    Vendor = java.Vendor,
                };

                Javas.Add(item);
                _stack.Config.Settings.DetectedJavas.Add(item);
            }

            _stack.Config.Save();
            SyncSelectedJava();
            StatusText = detected.Count == 0
                ? "没有探测到可用的 64 位 Java，请手动指定路径。"
                : $"探测到 {detected.Count} 个可用 Java。";
        }
        catch (Exception ex)
        {
            _stack.Log.Error("探测 Java 失败", ex);
            StatusText = "探测失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
