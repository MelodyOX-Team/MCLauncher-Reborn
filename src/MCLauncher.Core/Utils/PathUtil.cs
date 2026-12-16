namespace MCLauncher.Core.Utils;

public static class PathUtil
{
    public static string Combine(params string[] parts) => Path.Combine(parts);

    public static void EnsureDirectory(string directory) => Directory.CreateDirectory(directory);

    public static void EnsureParentDirectory(string filePath)
    {
        var parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }

    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    public static bool IsSamePath(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    public static bool IsParentOf(string parent, string child)
    {
        var p = Normalize(parent);
        var c = Normalize(child);
        // 盘符根目录规范化后自带分隔符（如 C:\），不能再追加一个，否则子路径永远匹配不上。
        var prefix = p.EndsWith(Path.DirectorySeparatorChar) || p.EndsWith(Path.AltDirectorySeparatorChar)
            ? p
            : p + Path.DirectorySeparatorChar;
        return c.Equals(p, StringComparison.OrdinalIgnoreCase)
               || c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string GetRelative(string basePath, string fullPath) =>
        Path.GetRelativePath(Normalize(basePath), Normalize(fullPath));

    public static string MakeSafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var buffer = name.ToCharArray();
        for (var i = 0; i < buffer.Length; i++)
        {
            if (Array.IndexOf(invalid, buffer[i]) >= 0)
            {
                buffer[i] = '_';
            }
        }

        // Windows 会忽略结尾的点和空格，先去干净再判断保留设备名。
        var result = new string(buffer).Trim().TrimEnd(' ', '.');
        if (result.Length == 0)
        {
            return "_";
        }

        var dot = result.IndexOf('.');
        var stem = (dot >= 0 ? result[..dot] : result).TrimEnd(' ', '.');
        return ReservedDeviceNames.Contains(stem) ? "_" + result : result;
    }

    // Windows 保留设备名，带扩展名也照样被当设备。
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static bool IsValidFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Contains("..", StringComparison.Ordinal)
            || name.EndsWith(' ')
            || name.EndsWith('.'))
        {
            return false;
        }

        // 去扩展名再判断，Windows 也忽略结尾的点和空格。
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ', '.');
        return !ReservedDeviceNames.Contains(stem);
    }
}
