namespace MCLauncher.Core.Models;

public enum GameWindowMode
{
    Windowed = 0,

    Fullscreen = 1,

    Maximized = 2,
}

public enum QuickPlayMode
{
    None = 0,

    Multiplayer = 1,

    Singleplayer = 2,

    Realms = 3,
}

public enum GameProcessPriority
{
    Low = 0,
    BelowNormal = 1,
    Normal = 2,
    AboveNormal = 3,
    High = 4,
    RealTime = 5,
}

public sealed class LaunchOptions
{
    public int MaxMemoryMb { get; init; } = 2048;

    public int MinMemoryMb { get; init; } = 512;

    public int Width { get; init; }

    public int Height { get; init; }

    public GameWindowMode WindowMode { get; init; } = GameWindowMode.Windowed;

    public string? ExtraJvmArgs { get; init; }

    public string? ExtraGameArgs { get; init; }

    public string? WorkingDirectory { get; init; }

    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; init; }

    public GameProcessPriority ProcessPriority { get; init; } = GameProcessPriority.Normal;

    public string? WrapperCommand { get; init; }

    public QuickPlayMode QuickPlayMode { get; init; } = QuickPlayMode.None;

    public string? QuickPlayWorld { get; init; }

    public string? QuickPlayRealmsId { get; init; }

    public string? ServerIp { get; init; }

    public int ServerPort { get; init; } = 25565;

    public string? GameVersion { get; init; }

    public string LauncherName { get; init; } = "MCLauncher-Reborn";

    public string LauncherVersion { get; init; } = "6.0";

    // 主菜单左下角的版本类型（启动器品牌），为空时由 LaunchArgumentBuilder 使用默认品牌
    public string? VersionType { get; init; }

    // 加载器实例是否允许用临时客户端副本强制显示版本类型
    public bool ForceVersionTypeDisplay { get; init; }

    public bool CompleteBeforeLaunch { get; init; } = true;

    public bool HasCustomResolution => Width > 0 && Height > 0;
}
