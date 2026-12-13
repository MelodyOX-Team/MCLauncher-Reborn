using System.Security.Cryptography;
using System.Text;

namespace MCLauncher.Core.Security;

// TPM 优先，不行就软件 RSA 私钥 + DPAPI 保护；两级都不行直接抛，不降级成弱保护。
internal static class MachineKey
{
    private const string TpmKeyName = "MCLauncherReborn-Accounts-v1";

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("MCLauncher-Reborn/accounts/v1");

    private const string UnavailableMessage =
        "当前系统无法提供安全存储（TPM 与 DPAPI 均不可用），账号凭据已拒绝保存。"
        + "请检查系统用户配置或安全策略后再试。";

    public sealed record SealedBlob(string Protector, string KeyBlob, byte[] Wrapped);

    public static SealedBlob Wrap(byte[] data, Action<string>? onTpmFailure = null)
    {
        if (OperatingSystem.IsWindows())
        {
            using var tpm = TpmMachineKey.TryOpen(TpmKeyName);
            if (tpm is not null)
            {
                try
                {
                    var wrapped = tpm.Wrap(data);

                    // 立刻回解验证：TPM 密钥可能只能签名或驱动不支持 OAEP，写出去重启后必解不开。
                    var check = tpm.Unwrap(wrapped);
                    if (CryptographicOperations.FixedTimeEquals(check, data))
                    {
                        return new SealedBlob("tpm2", TpmKeyName, wrapped);
                    }

                    onTpmFailure?.Invoke("回解结果与原文不一致");
                }
                catch (Exception ex)
                {
                    onTpmFailure?.Invoke(ex.Message);
                }
            }
            else
            {
                onTpmFailure?.Invoke("无法打开或创建 TPM 密钥");
            }

            return WrapWithDpapi(data);
        }

        throw new MachineKeyUnavailableException(UnavailableMessage);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static SealedBlob WrapWithDpapi(byte[] data)
    {
        try
        {
            using var rsa = RSA.Create(2048);
            var der = rsa.ExportRSAPrivateKey();

            try
            {
                var protectedKey = ProtectedData.Protect(
                    der, DpapiEntropy, DataProtectionScope.CurrentUser);

                return new SealedBlob(
                    "dpapi",
                    Convert.ToBase64String(protectedKey),
                    rsa.Encrypt(data, RSAEncryptionPadding.OaepSHA256));
            }
            finally
            {
                // 私钥明文不能留在托管堆里，否则内存转储可绕过 DPAPI。
                CryptographicOperations.ZeroMemory(der);
            }
        }
        catch (Exception ex)
        {
            throw new MachineKeyUnavailableException(UnavailableMessage, ex);
        }
    }

    public static bool DeleteTpmKey() => TpmMachineKey.Delete(TpmKeyName);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] UnwrapWithTpm(string keyBlob, byte[] wrapped)
    {
        // 解密只能开已有密钥：TPM 密钥被清掉时新建一把会永远解不开旧文件，还掩盖数据已丢的事实。
        // 但打开失败也可能是 TBS 临时忙/权限抖动，所以统一抛「暂不可用」——上层会保留原文件而不改名隔离。
        using var tpm = TpmMachineKey.TryOpenExisting(keyBlob)
                        ?? throw new MachineKeyUnavailableException(
                            "TPM 密钥暂不可用，无法解密账号文件（文件保持原样，未做任何改动）。");

        try
        {
            return tpm.Unwrap(wrapped);
        }
        catch (Exception ex) when (ex is not MachineKeyUnavailableException)
        {
            throw new MachineKeyUnavailableException("TPM 解密账号文件失败，当前 TPM 环境可能已变化。", ex);
        }
    }

    public static byte[] Unwrap(string protector, string keyBlob, byte[] wrapped)
    {
        switch (protector)
        {
            case "tpm2":
                if (!OperatingSystem.IsWindows())
                {
                    throw new MachineKeyUnavailableException(UnavailableMessage);
                }

                return UnwrapWithTpm(keyBlob, wrapped);

            case "dpapi":
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new MachineKeyUnavailableException(UnavailableMessage);
                }

                try
                {
                    var der = ProtectedData.Unprotect(
                        Convert.FromBase64String(keyBlob), DpapiEntropy, DataProtectionScope.CurrentUser);

                    try
                    {
                        using var rsa = RSA.Create();
                        rsa.ImportRSAPrivateKey(der, out _);
                        return rsa.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(der);
                    }
                }
                catch (MachineKeyUnavailableException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new MachineKeyUnavailableException("DPAPI 无法解开账号文件，当前用户环境可能已变化。", ex);
                }
            }

            default:
                throw new InvalidDataException($"未知的账号文件保护方式：{protector}");
        }
    }
}
