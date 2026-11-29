using System.Security.Cryptography;

namespace MCLauncher.Core.Utils;

public static class HashUtil
{
    public static string ToHex(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length * 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            chars[i * 2] = "0123456789abcdef"[b >> 4];
            chars[(i * 2) + 1] = "0123456789abcdef"[b & 0xF];
        }

        return new string(chars);
    }

    public static string Sha1OfBytes(byte[] data) => ToHex(SHA1.HashData(data));

    public static string Sha1OfString(string text) => Sha1OfBytes(System.Text.Encoding.UTF8.GetBytes(text));

    public static string Sha1OfFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return ToHex(SHA1.HashData(stream));
    }

    public static bool VerifySha1(string path, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        return string.Equals(Sha1OfFile(path), expected, StringComparison.OrdinalIgnoreCase);
    }

    public static string Sha256OfFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return ToHex(SHA256.HashData(stream));
    }

    public static bool VerifySha256(string path, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        return string.Equals(Sha256OfFile(path), expected, StringComparison.OrdinalIgnoreCase);
    }

    public static byte[] Md5OfBytes(byte[] data) => MD5.HashData(data);

    public static string Md5ToHex(byte[] data) => ToHex(MD5.HashData(data));

    // 协议规定 = nameUUIDFromBytes(("OfflinePlayer:" + name).getBytes(UTF_8))：
    // MD5 后把第 7 字节版本位设成 3、第 9 字节变体位设成 RFC 4122，否则联机会被判非法会话。
    public static string OfflinePlayerUuid(string name)
    {
        var bytes = MD5.HashData(System.Text.Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30); // version 3（MD5 命名空间）
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // IETF variant
        return ToHex(bytes);
    }

    public static string FormatUuid(string uuid)
    {
        var raw = uuid.Replace("-", string.Empty);
        if (raw.Length != 32)
        {
            return uuid;
        }

        return $"{raw[..8]}-{raw[8..12]}-{raw[12..16]}-{raw[16..20]}-{raw[20..]}";
    }
}
