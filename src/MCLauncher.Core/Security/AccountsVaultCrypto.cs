using System.Security.Cryptography;
using System.Text;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Security;

// 数据密钥先被启动器固定密钥包一层，再被本机 TPM/DPAPI 密钥包一层，解密两把都得有。
internal static class AccountsVaultCrypto
{
    public static AccountsVault Seal(IReadOnlyList<Account> accounts, Action<string>? onTpmFailure = null)
    {
        var dataKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var payload = AesGcmBox.Wrap(dataKey, Encoding.UTF8.GetBytes(JsonUtil.Serialize(accounts.ToList())));

            var inner = LauncherKey.Wrap(dataKey);

            // TPM 不行会自动降到 DPAPI；DPAPI 也不行就抛，上层拒绝保存，不写弱保护。
            var machine = MachineKey.Wrap(inner, onTpmFailure);

            return new AccountsVault
            {
                Protector = machine.Protector,
                MachineKey = machine.KeyBlob,
                Outer = Convert.ToBase64String(machine.Wrapped),
                Payload = Convert.ToBase64String(payload),
            };
        }
        finally
        {
            // 中间任何一步抛异常也要清掉明文数据密钥。
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public static IReadOnlyList<Account> Open(AccountsVault vault) => Open(vault, out _);

    public static IReadOnlyList<Account> Open(AccountsVault vault, out bool migratedFromLegacy)
    {
        migratedFromLegacy = false;
        byte[]? inner = null;
        byte[]? dataKey = null;

        try
        {
            try
            {
                inner = MachineKey.Unwrap(
                    vault.Protector, vault.MachineKey, Convert.FromBase64String(vault.Outer));
            }
            catch (Exception) when (vault.LegacyMachineKeyFallback is not null && vault.LegacyOuterFallback is not null)
            {
                // 旧版在 TPM 模式额外写过一份 DPAPI 备份，只做一次性兼容读取，上层会马上按新格式重写。
                inner = MachineKey.Unwrap(
                    "dpapi",
                    vault.LegacyMachineKeyFallback,
                    Convert.FromBase64String(vault.LegacyOuterFallback));
                migratedFromLegacy = true;
            }

            dataKey = LauncherKey.Unwrap(inner!);
            var json = AesGcmBox.Unwrap(dataKey, Convert.FromBase64String(vault.Payload));

            return JsonUtil.Deserialize<List<Account>>(Encoding.UTF8.GetString(json)) ?? new List<Account>();
        }
        finally
        {
            if (dataKey is not null)
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }

            if (inner is not null)
            {
                CryptographicOperations.ZeroMemory(inner);
            }
        }
    }
}
