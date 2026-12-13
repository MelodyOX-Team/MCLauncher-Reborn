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

        var kept = new List<string>();
        foreach (var token in name.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsVersionToken(token) || NoiseTokens.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            kept.Add(token);
        }

        return Normalize(kept.Count == 0 ? name : string.Join(string.Empty, kept));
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

    private static bool IsVersionToken(string token)
    {
        var value = token.TrimStart('v', 'V');
        return value.Length > 0 && char.IsDigit(value[0]);
    }
}
