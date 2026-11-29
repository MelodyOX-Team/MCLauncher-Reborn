using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MCLauncher.App.Services;

public static class JavaEnvironmentService
{
    private const string EnvironmentKeyPath = "Environment";
    private const int HwndBroadcast = 0xFFFF;
    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;

    public sealed record Result(bool JavaHomeWritten, bool PathUpdated, string JavaHome, string BinDirectory)
    {
        public bool Changed => JavaHomeWritten || PathUpdated;
    }

    public static Result Register(string javaExePath)
    {
        if (string.IsNullOrWhiteSpace(javaExePath) || !File.Exists(javaExePath))
        {
            throw new FileNotFoundException("找不到要注册的 java.exe", javaExePath);
        }

        var binDirectory = Path.GetDirectoryName(Path.GetFullPath(javaExePath))
                           ?? throw new InvalidOperationException("无法确定 java.exe 所在目录");
        var javaHome = Directory.GetParent(binDirectory)?.FullName ?? binDirectory;

        using var key = Registry.CurrentUser.OpenSubKey(EnvironmentKeyPath, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(EnvironmentKeyPath)
                        ?? throw new InvalidOperationException("无法打开用户环境变量注册表项");

        // 已有 JAVA_HOME 不覆盖，别影响用户原来的开发环境。
        var javaHomeWritten = false;
        var existingHome = key.GetValue("JAVA_HOME", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.IsNullOrWhiteSpace(existingHome))
        {
            key.SetValue("JAVA_HOME", javaHome, RegistryValueKind.String);
            javaHomeWritten = true;
        }

        // 已有对应项（含 %JAVA_HOME%\bin 这种变量写法）就跳过。
        var currentPath = key.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string
                          ?? string.Empty;
        var pathUpdated = false;

        var present = currentPath
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(entry => string.Equals(
                Environment.ExpandEnvironmentVariables(entry).TrimEnd('\\'),
                binDirectory.TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase));

        if (!present)
        {
            var prefix = currentPath.Length == 0 || currentPath.EndsWith(';') ? string.Empty : ";";
            key.SetValue("Path", currentPath + prefix + binDirectory, RegistryValueKind.ExpandString);
            pathUpdated = true;
        }

        if (javaHomeWritten || pathUpdated)
        {
            BroadcastEnvironmentChange();
        }

        return new Result(javaHomeWritten, pathUpdated, javaHome, binDirectory);
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint msg,
        UIntPtr wParam,
        string lParam,
        uint flags,
        uint timeout,
        out UIntPtr result);

    private static void BroadcastEnvironmentChange()
    {
        try
        {
            SendMessageTimeout(
                new IntPtr(HwndBroadcast),
                WmSettingChange,
                UIntPtr.Zero,
                "Environment",
                SmtoAbortIfHung,
                2000,
                out _);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }
}
