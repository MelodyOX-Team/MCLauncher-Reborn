using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Network;

// 有哈希以哈希为准，只有大小时按大小，都没有就是「存在即可用」。
public sealed class FileChecker
{
    public string? Sha1 { get; init; }

    public string? Sha256 { get; init; }

    public long Size { get; init; } = -1;

    public static FileChecker Of(string? sha1, long size = -1) => new() { Sha1 = sha1, Size = size };

    public static FileChecker OfSize(long size) => new() { Size = size };

    public static FileChecker ExistenceOnly { get; } = new();

    public bool HasConstraint => !string.IsNullOrWhiteSpace(Sha1)
                                 || !string.IsNullOrWhiteSpace(Sha256)
                                 || Size >= 0;

    public bool Check(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (Size >= 0 && info.Length != Size)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(Sha1) && !HashUtil.VerifySha1(path, Sha1))
            {
                return false;
            }

            return string.IsNullOrWhiteSpace(Sha256) || HashUtil.VerifySha256(path, Sha256);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public override string ToString()
    {
        var hash = Sha256 is { Length: > 0 }
            ? $"sha256:{Sha256[..Math.Min(8, Sha256.Length)]}"
            : Sha1 is { Length: > 0 } ? Sha1[..Math.Min(8, Sha1.Length)] : "无哈希";
        var size = Size >= 0 ? Size.ToString() : "未知大小";
        return $"{hash}/{size}";
    }
}
