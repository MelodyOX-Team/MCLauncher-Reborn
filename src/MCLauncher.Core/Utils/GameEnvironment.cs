using System.Runtime.InteropServices;

namespace MCLauncher.Core.Utils;

// rules 里的 os.name / os.arch 只认 windows|osx|linux 和 x86|x86_64|arm64，
// .NET 给的是 amd64|aarch64，得在这里映射一次。
public static class GameEnvironment
{
    public static bool IsWindows { get; } = OperatingSystem.IsWindows();

    public static bool IsMacOs { get; } = OperatingSystem.IsMacOS();

    public static bool IsLinux { get; } = OperatingSystem.IsLinux();

    public static string OsName { get; } = IsWindows ? "windows" : IsMacOs ? "osx" : "linux";

    public static string Architecture { get; } = MapArchitecture(RuntimeInformation.ProcessArchitecture);

    public static string ArchitectureBits { get; } = Architecture switch
    {
        "x86" or "arm32" => "32",
        _ => "64",
    };

    public static string OsVersion { get; } =
        Environment.OSVersion.Version.ToString(3);

    public static bool Is64BitProcess { get; } = Environment.Is64BitProcess;

    // 必须写全限定名：类里已经有同名属性 Architecture。
    public static string MapArchitecture(System.Runtime.InteropServices.Architecture architecture) => architecture switch
    {
        System.Runtime.InteropServices.Architecture.X86 => "x86",
        System.Runtime.InteropServices.Architecture.X64 => "x86_64",
        System.Runtime.InteropServices.Architecture.Arm => "arm32",
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
        _ => "x86_64",
    };
}
