using System.Text.Json.Serialization;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public enum BackgroundMode
{
    None,

    Folder,

    Custom,

    Network,
}

public enum LauncherVisibilityMode
{
    KeepVisible = 0,

    Hide = 1,

    Close = 2,

    HideAndReopen = 3,
}

// 外观：跟随系统时按 Windows 的浅色/深色设置自动切换
public enum AppTheme
{
    System = 0,

    Light = 1,

    Dark = 2,
}

public sealed class AppSettings
{
    public bool SetupCompleted { get; set; }

    public int WindowWidth { get; set; } = 720;

    public int WindowHeight { get; set; } = 450;

    public BackgroundMode BackgroundMode { get; set; } = BackgroundMode.None;

    // 外观模式，默认跟随系统
    public AppTheme Theme { get; set; } = AppTheme.System;

    // 没选过背景模式时才按 bgskin 目录自动切换
    public bool BackgroundModeConfigured { get; set; }

    public string? BackgroundCustomPath { get; set; }

    public string? BackgroundUrl { get; set; }

    public List<string> GameFolders { get; set; } = new();

    public string? SelectedGameFolder { get; set; }

    public string? SelectedInstanceId { get; set; }

    // 实例配置集中存这里，实例目录下不写配置文件；没有覆盖项的实例不产生条目
    public Dictionary<string, InstanceConfig> InstanceOverrides { get; set; } = new();

    public DownloadSourcePreference VersionListSource { get; set; } = DownloadSourcePreference.Auto;

    public DownloadSourcePreference FileSource { get; set; } = DownloadSourcePreference.Auto;

    public ResourceSource DefaultContentSource { get; set; } = ResourceSource.Modrinth;

    public bool AutoDownloadThreads { get; set; } = true;

    public int DownloadThreads { get; set; } = AutoThreadCount;

    public const int AutoThreadCount = 16;

    public const int MaxThreadCount = 64;

    [JsonIgnore]
    public int EffectiveDownloadThreads =>
        AutoDownloadThreads ? AutoThreadCount : Math.Clamp(DownloadThreads, 1, MaxThreadCount);

    public string? MirrorBase { get; set; }

    public int MaxMemoryMb { get; set; } = 2048;

    public int MinMemoryMb { get; set; } = 512;

    public string? ExtraJvmArgs { get; set; }

    public string? ExtraGameArgs { get; set; }

    public int DefaultWidth { get; set; } = 854;

    public int DefaultHeight { get; set; } = 480;

    public GameWindowMode WindowMode { get; set; } = GameWindowMode.Windowed;

    // 游戏主菜单左下角显示的版本类型（启动器品牌），实例设置可单独覆盖
    public string VersionType { get; set; } = LaunchArgumentBuilder.BrandVersionType;

    // 旧默认品牌已迁移的标记，避免用户之后手填旧默认值时被再次改写
    [JsonPropertyName("VersionTypeMigrated")]
    public bool VersionTypeMigrated { get; set; }

    public bool DefaultIsolation { get; set; } = true;

    public bool SkipIntegrityCheck { get; set; }

    public string? LaunchWorkingDirectory { get; set; }

    public string? EnvironmentVariablesText { get; set; }

    public GameProcessPriority ProcessPriority { get; set; } = GameProcessPriority.Normal;

    public LauncherVisibilityMode LauncherVisibility { get; set; } = LauncherVisibilityMode.KeepVisible;

    // 用户点过「不再提示」后，联机页和启动面板都不再显示「保持启动器可见」的提醒。
    public bool HideLauncherVisibilityReminder { get; set; }

    public QuickPlayMode QuickPlayMode { get; set; } = QuickPlayMode.None;

    public string? QuickPlayServer { get; set; }

    public string? QuickPlayWorld { get; set; }

    public string? QuickPlayRealmsId { get; set; }

    public string? WrapperCommand { get; set; }

    public string? PreLaunchCommand { get; set; }

    public string? PostLaunchCommand { get; set; }

    public string? JavaPath { get; set; }

    public bool AutoSelectJava { get; set; } = true;

    public List<DetectedJava> DetectedJavas { get; set; } = new();

    // 旧版 settings.json 里的账号，迁移到 accounts.json 后置空，不再写回
    [JsonPropertyName("accounts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public List<Account>? LegacyAccounts { get; set; }

    public string? SelectedAccountUuid { get; set; }

    public List<AuthServerEntry> AuthServers { get; set; } = new() { AuthServerEntry.LittleSkin() };

    // 玩家自备，落盘时由 DPAPI 加密
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? FrpAccessKey { get; set; }

    public string? FrpTunnelId { get; set; }

    public string? MsClientId { get; set; }

    [JsonIgnore]
    public bool HasMsClientId => !string.IsNullOrWhiteSpace(MsClientId);
}
