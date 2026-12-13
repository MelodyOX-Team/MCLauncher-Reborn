using System.Text.RegularExpressions;

namespace MCLauncher.Core.Utils;

public static partial class McVersionUtil
{
    [GeneratedRegex(@"^(\d+)\.(\d+)(?:\.(\d+))?$")]
    private static partial Regex ReleasePattern();

    [GeneratedRegex(@"^(\d+)\.(\d+)(?:\.(\d+))?")]
    private static partial Regex ReleasePrefixPattern();

    [GeneratedRegex(@"^\d{2}w\d{2}[a-z]$")]
    private static partial Regex SnapshotPattern();

    [GeneratedRegex(@"^[ab]\d")]
    private static partial Regex OldAlphaBetaPattern();

    public static bool IsPlainRelease(string? id) =>
        !string.IsNullOrWhiteSpace(id) && ReleasePattern().IsMatch(id!);

    public static bool IsSnapshot(string? id) =>
        !string.IsNullOrWhiteSpace(id) && SnapshotPattern().IsMatch(id!);

    // 快照 id（如 23w14a）解析不出 release 号，但年份/周数能用于判断大版本区间。
    // 格式固定为 yywWWx：前两位年份，第 4、5 位周数。无法识别时返回 false，调用方据此降级。
    public static bool TryParseSnapshot(string? id, out int year, out int week)
    {
        year = 0;
        week = 0;
        if (!IsSnapshot(id))
        {
            return false;
        }

        return int.TryParse(id!.AsSpan(0, 2), out year)
               && int.TryParse(id.AsSpan(3, 2), out week);
    }

    public static bool IsOldAlphaBeta(string? id) =>
        !string.IsNullOrWhiteSpace(id) && OldAlphaBetaPattern().IsMatch(id!);

    public static bool IsAncient(string? id) => IsOldAlphaBeta(id);

    public static string GetBaseVersion(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return string.Empty;
        }

        var match = ReleasePrefixPattern().Match(id);
        return match.Success ? match.Value : id;
    }

    public static bool TryParseRelease(string? id, out int major, out int minor, out int patch)
    {
        major = minor = patch = 0;
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var match = ReleasePrefixPattern().Match(id);
        if (!match.Success)
        {
            return false;
        }

        // 版本号来自远端清单，超出 int 范围就当解析失败，不能让它抛异常。
        if (!int.TryParse(match.Groups[1].Value, out major)
            || !int.TryParse(match.Groups[2].Value, out minor))
        {
            return false;
        }

        if (match.Groups[3].Success && !int.TryParse(match.Groups[3].Value, out patch))
        {
            return false;
        }

        return true;
    }

    public static bool IsAtMost(string? id, int major, int minor, int patch)
    {
        if (!TryParseRelease(id, out var m, out var n, out var p))
        {
            return false;
        }

        return (m, n, p).CompareTo((major, minor, patch)) <= 0;
    }

    public static bool IsAtLeast(string? id, int major, int minor, int patch)
    {
        if (!TryParseRelease(id, out var m, out var n, out var p))
        {
            return false;
        }

        return (m, n, p).CompareTo((major, minor, patch)) >= 0;
    }

    public static int Compare(string? left, string? right)
    {
        var hasLeft = TryParseRelease(left, out var lm, out var ln, out var lp);
        var hasRight = TryParseRelease(right, out var rm, out var rn, out var rp);

        if (!hasLeft && !hasRight)
        {
            return string.CompareOrdinal(left, right);
        }

        if (!hasLeft)
        {
            return -1;
        }

        if (!hasRight)
        {
            return 1;
        }

        return (lm, ln, lp).CompareTo((rm, rn, rp));
    }
}
