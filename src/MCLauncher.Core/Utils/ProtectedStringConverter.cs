using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCLauncher.Core.Utils;

// 敏感字段解不开时抛这个异常，上层必须据此进入「保留原文件、拒绝覆盖」的模式，不能当成空串。
public sealed class ProtectedValueException : Exception
{
    public ProtectedValueException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

// 落盘格式 enc:v1: + Base64(DPAPI 密文)。没有前缀的是旧版明文，原样放行，下次保存时再加密。
// 解不开（换了 Windows 用户或拷到别的机器）必须抛异常：静默返回空串会让下一次保存把令牌永久清空。
public sealed class ProtectedStringConverter : JsonConverter<string?>
{
    private const string Prefix = "enc:v1:";

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return value;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new ProtectedValueException("当前平台不支持 DPAPI，无法解密敏感字段");
        }

        try
        {
            var cipher = Convert.FromBase64String(value[Prefix.Length..]);
            var plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            throw new ProtectedValueException("敏感字段无法用当前 Windows 用户的 DPAPI 解密", ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(value))
        {
            writer.WriteStringValue(value);
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            // 没有 DPAPI，写明文等于直接公开令牌；写 null 会在下次保存时把令牌清空，只能报错。
            throw new ProtectedValueException("当前平台不支持 DPAPI，已拒绝写入敏感字段");
        }

        try
        {
            var cipher = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            writer.WriteStringValue(Prefix + Convert.ToBase64String(cipher));
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            // 加密失败也不能退回明文或 null，否则令牌会被永久清空；抛出让上层拒绝保存。
            Debug.WriteLine($"ProtectedStringConverter：DPAPI 加密失败：{ex}");
            throw new ProtectedValueException("敏感字段无法用当前 Windows 用户的 DPAPI 加密", ex);
        }
    }
}
