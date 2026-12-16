using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MCLauncher.Core.Security;

// 密钥存在 TPM 里，只有同一块 TPM 能解。创建/打开失败返回 null，调用方降级到 DPAPI。
internal sealed class TpmMachineKey : IDisposable
{
    private const string ProviderName = "Microsoft Platform Crypto Provider";
    private const string RsaAlgorithm = "RSA";
    private const string LengthProperty = "Length";
    private const string PublicBlobType = "RSAPUBLICBLOB";
    private const uint OaepFlag = 0x00000004; // NCRYPT_PAD_OAEP_FLAG
    private const uint RsaPublicMagic = 0x31415352;

    private IntPtr _provider;
    private IntPtr _key;

    private TpmMachineKey(IntPtr provider, IntPtr key)
    {
        _provider = provider;
        _key = key;
    }

    // 只开已存在的密钥。密钥被清掉时必须如实失败，不能新建一把永远解不开旧数据的。
    public static TpmMachineKey? TryOpenExisting(string keyName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (NCryptOpenStorageProvider(out var provider, ProviderName, 0) != 0)
            {
                return null;
            }

            if (NCryptOpenKey(provider, out var key, keyName, 0, 0) != 0)
            {
                NCryptFreeObject(provider);
                return null;
            }

            return new TpmMachineKey(provider, key);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static TpmMachineKey? TryOpen(string keyName)
    {
        var existing = TryOpenExisting(keyName);
        if (existing is not null)
        {
            return existing;
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (NCryptOpenStorageProvider(out var provider, ProviderName, 0) != 0)
            {
                return null;
            }

            var status = NCryptCreatePersistedKey(provider, out var key, RsaAlgorithm, keyName, 0, 0);
            if (status != 0)
            {
                NCryptFreeObject(provider);
                return null;
            }

            // 别设 KeyUsage：部分固件（如 Intel PTT）创建时设会报 0x80090029，默认 RSA 密钥本来就能解密。
            // 是否真能用由 MachineKey.Wrap 的回解验证兜底。
            SetDwordProperty(key, LengthProperty, 2048);

            if (NCryptFinalizeKey(key, 0) != 0)
            {
                DeleteKeyHandle(key);
                NCryptFreeObject(provider);
                return null;
            }

            return new TpmMachineKey(provider, key);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool Delete(string keyName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (NCryptOpenStorageProvider(out var provider, ProviderName, 0) != 0)
            {
                return false;
            }

            try
            {
                if (NCryptOpenKey(provider, out var key, keyName, 0, 0) != 0)
                {
                    return false;
                }

                return DeleteKeyHandle(key);
            }
            finally
            {
                NCryptFreeObject(provider);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    // NCryptDeleteKey 成功时句柄已由系统释放，不能再调用 NCryptFreeObject，否则是重复释放；
    // 只有删除失败（返回非 0）时句柄仍有效，才需要调用方释放。
    private static bool DeleteKeyHandle(IntPtr key)
    {
        var status = NCryptDeleteKey(key, 0);
        if (status != 0)
        {
            NCryptFreeObject(key);
        }

        return status == 0;
    }

    public byte[] Wrap(byte[] data)
    {
        var parameters = ExportPublicParameters();
        using var rsa = RSA.Create();
        rsa.ImportParameters(parameters);
        return rsa.Encrypt(data, RSAEncryptionPadding.OaepSHA256);
    }

    // 先试 OAEP-SHA256，少数固件只实现了 SHA1，失败再退回。
    public byte[] Unwrap(byte[] data)
    {
        var status = TryDecrypt(data, "SHA256", out var result);
        if (status == 0)
        {
            return result;
        }

        status = TryDecrypt(data, "SHA1", out result);
        if (status != 0)
        {
            throw new InvalidOperationException($"TPM 解密失败（0x{status:X8}）");
        }

        return result;
    }

    private int TryDecrypt(byte[] data, string hashAlgorithm, out byte[] result)
    {
        var info = new BcryptOaepPaddingInfo { pszAlgId = hashAlgorithm, pbLabel = IntPtr.Zero, cbLabel = 0 };

        var status = NCryptDecrypt(_key, data, data.Length, ref info, null, 0, out var size, OaepFlag);
        if (status != 0)
        {
            result = Array.Empty<byte>();
            return status;
        }

        var output = new byte[size];
        status = NCryptDecrypt(_key, data, data.Length, ref info, output, size, out size, OaepFlag);
        if (status != 0)
        {
            result = Array.Empty<byte>();
            return status;
        }

        result = size == output.Length ? output : output[..size];
        return 0;
    }

    private static bool SetDwordProperty(IntPtr key, string name, int value)
    {
        var bytes = BitConverter.GetBytes(value);
        return NCryptSetProperty(key, name, bytes, bytes.Length, 0) == 0;
    }

    private RSAParameters ExportPublicParameters()
    {
        var status = NCryptExportKey(_key, IntPtr.Zero, PublicBlobType, IntPtr.Zero, null, 0, out var size, 0);
        if (status != 0 || size < 24)
        {
            throw new InvalidOperationException($"无法导出 TPM 公钥（0x{status:X8}）");
        }

        var blob = new byte[size];
        status = NCryptExportKey(_key, IntPtr.Zero, PublicBlobType, IntPtr.Zero, blob, size, out size, 0);
        if (status != 0)
        {
            throw new InvalidOperationException($"无法导出 TPM 公钥（0x{status:X8}）");
        }

        if (BitConverter.ToUInt32(blob, 0) != RsaPublicMagic)
        {
            throw new InvalidDataException("TPM 公钥格式不是 RSA 公钥 blob");
        }

        var exponentLength = (int)BitConverter.ToUInt32(blob, 8);
        var modulusLength = (int)BitConverter.ToUInt32(blob, 12);
        const int headerSize = 24;

        return new RSAParameters
        {
            Exponent = blob[headerSize..(headerSize + exponentLength)],
            Modulus = blob[(headerSize + exponentLength)..(headerSize + exponentLength + modulusLength)],
        };
    }

    public void Dispose()
    {
        if (_key != IntPtr.Zero)
        {
            NCryptFreeObject(_key);
            _key = IntPtr.Zero;
        }

        if (_provider != IntPtr.Zero)
        {
            NCryptFreeObject(_provider);
            _provider = IntPtr.Zero;
        }
    }

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptOpenStorageProvider(out IntPtr phProvider, string pszProviderName, uint dwFlags);

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptOpenKey(
        IntPtr hProvider, out IntPtr phKey, string pszKeyName, uint dwLegacyKeySpec, uint dwFlags);

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptCreatePersistedKey(
        IntPtr hProvider, out IntPtr phKey, string pszAlgId, string? pszKeyName, uint dwLegacyKeySpec, uint dwFlags);

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptSetProperty(
        IntPtr hObject, string pszProperty, byte[] pbInput, int cbInput, uint dwFlags);

    [DllImport("ncrypt.dll")]
    private static extern int NCryptFinalizeKey(IntPtr hKey, uint dwFlags);

    [DllImport("ncrypt.dll")]
    private static extern int NCryptDeleteKey(IntPtr hKey, uint dwFlags);

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptExportKey(
        IntPtr hKey, IntPtr hExportKey, string pszBlobType, IntPtr pParameterList,
        byte[]? pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

    [DllImport("ncrypt.dll")]
    private static extern int NCryptDecrypt(
        IntPtr hKey, byte[] pbInput, int cbInput, ref BcryptOaepPaddingInfo pPaddingInfo,
        byte[]? pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

    [DllImport("ncrypt.dll")]
    private static extern int NCryptFreeObject(IntPtr hObject);

    // OAEP padding 结构体，pszAlgId 传 Unicode 字符串。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BcryptOaepPaddingInfo
    {
        public string pszAlgId;
        public IntPtr pbLabel;
        public int cbLabel;
    }
}
