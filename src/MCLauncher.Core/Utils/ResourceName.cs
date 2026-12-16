using System.IO;
using System.Text;
using MCLauncher.Core.Services;

namespace MCLauncher.Core.Utils;

// 模组身份的兜底比较：哈希/指纹匹配不上时，用项目名、slug 和本地 modId、显示名、文件名互相印证
public static class ResourceName
{
    private static readonly char[] Separators = { '-', '_', ' ', '.', '+' };

    private static readonly string[] NoiseTokens =
    {
        "forge", "fabric", "neoforge", "quilt", "common", "universal", "mc", "v",
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    // "Mantle-1.20.1-1.11.128.jar" → "mantle"，去掉扩展名、.disabled 和版本/加载器后缀
    public static string FromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        var name = Path.GetFileName(fileName.Trim());
        if (name.EndsWith(ResourceRepository.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^ResourceRepository.DisabledSuffix.Length];
        }

        name = Path.GetFileNameWithoutExtension(name);

        var tokens = name.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        foreach (var token in tokens)
        {
            if (IsVersionToken(token) || NoiseTokens.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            kept.Add(token);
        }

        if (kept.Count == 0)
        {
            // 名称全是版本号/加载器噪声时取第一段兜底，别把整个版本串拼进比较键。
            return Normalize(tokens.Length > 0 ? tokens[0] : name);
        }

        return Normalize(string.Join(string.Empty, kept));
    }

    // 完全相同，或一方包含另一方；较短的至少 8 个字符，避免 "mantle" 这类短名误判
    public static bool LooksSame(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return false;
        }

        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        var shorter = left.Length <= right.Length ? left : right;
        var longer = left.Length <= right.Length ? right : left;
        return shorter.Length >= 8 && longer.Contains(shorter, StringComparison.Ordinal);
    }

    // 只把纯数字（允许 v 前缀）的片段当版本号，"3dskinlayers" 这类以数字开头的名称不能丢。
    private static bool IsVersionToken(string token)
    {
        var value = token.AsSpan();
        if (value.Length > 0 && (value[0] == 'v' || value[0] == 'V'))
        {
            value = value[1..];
        }

        if (value.Length == 0)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
