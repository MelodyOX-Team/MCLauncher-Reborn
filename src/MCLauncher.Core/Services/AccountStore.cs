using System.Text.Json.Serialization;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Security;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// accounts.json 用「启动器密钥 + 本机密钥」双层加密，拷到别的电脑解不开，不能用来分享账号
public sealed class AccountStore
{
    public const string FileName = "accounts.json";

    public const string ReadmeText =
        "本文件保存启动器账号的登录凭据，已使用本机密钥与启动器密钥双层加密，只对当前电脑有效。\n" +
        "请绝对不要复制、上传、分享或泄露此文件：一旦泄露，他人可能冒充你的游戏账号。\n" +
        "删除此文件只会清空启动器里的账号列表，不会影响游戏本体，可在启动器中重新添加账号。";

    private readonly ConfigService _config;
    private readonly ILogger _log;
    private readonly List<Account> _accounts = new();
    private bool _loadFailed;
    private bool _blockOverwrite;
    private string? _lastSaveError;

    public AccountStore(ConfigService config, ILogger log)
    {
        _config = config;
        _log = log;
    }

    public IReadOnlyList<Account> Accounts => _accounts;

    internal List<Account> Items => _accounts;

    public string FilePath => Path.Combine(_config.ConfigDirectory, FileName);

    public string? LastSaveError => _lastSaveError;

    // 无法解密时把文件改名保留，别让下一次保存覆盖掉
    public void Load()
    {
        _accounts.Clear();
        _loadFailed = false;

        var path = FilePath;
        if (File.Exists(path))
        {
            try
            {
                var vault = JsonUtil.DeserializeFromFile<AccountsVault>(path);
                if (vault is null)
                {
                    throw new InvalidDataException("accounts.json 内容为空");
                }

                _accounts.AddRange(AccountsVaultCrypto.Open(vault, out var migratedFromLegacy));
                _log.Info($"已加载加密账号文件（{vault.Protector}），共 {_accounts.Count} 个账号");

                if (migratedFromLegacy)
                {
                    _log.Warn("检测到旧版账号文件带有 DPAPI 备份旁路，正在按单通道格式重写");
                    Save();
                }
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                _log.Warn($"accounts.json 无法解密，按没有账号处理：{path}", ex);
                PreserveUnreadableFile(path);
                _accounts.Clear();
            }
        }

        MigrateLegacyAccounts();
        ValidateSelection();
    }

    private bool PreserveUnreadableFile(string path)
    {
        try
        {
            var backup = Path.Combine(
                _config.ConfigDirectory,
                $"accounts-unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(path, backup, overwrite: true);
            _log.Warn($"已将无法解密的账号文件保留为：{backup}");
            return true;
        }
        catch (Exception ex)
        {
            _blockOverwrite = true;
            _log.Error("保留无法解密的账号文件失败，本次不写入账号文件以免覆盖", ex);
            return false;
        }
    }

    public bool Save()
    {
        if (_blockOverwrite)
        {
            _lastSaveError = "上次无法解密的账号文件没能备份，已拒绝覆盖";
            _log.Error($"上次无法解密的账号文件没能备份，拒绝覆盖：{FilePath}");
            return false;
        }

        try
        {
            var vault = AccountsVaultCrypto.Seal(
                _accounts,
                reason => _log.Warn($"TPM 不可用，本次用 DPAPI 保护账号：{reason}"));
            JsonUtil.SerializeToFile(FilePath, vault);
            _lastSaveError = null;
            return true;
        }
        catch (MachineKeyUnavailableException ex)
        {
            _lastSaveError = ex.Message;
            _log.Error($"本机安全存储不可用，已拒绝保存账号：{FilePath}", ex);
            return false;
        }
        catch (Exception ex)
        {
            _lastSaveError = ex.Message;
            _log.Error($"保存 accounts.json 失败：{FilePath}", ex);
            return false;
        }
    }

    public bool Purge(bool releaseMachineKey = true)
    {
        var fileGone = true;
        try
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }
        }
        catch (Exception ex)
        {
            fileGone = false;
            _log.Error($"删除账号文件失败：{FilePath}", ex);
        }

        // 「无法解密」的备份也一起删掉，否则令牌仍以密文留在磁盘上
        try
        {
            foreach (var backup in Directory.GetFiles(_config.ConfigDirectory, "accounts-unreadable-*.json"))
            {
                try
                {
                    File.Delete(backup);
                }
                catch (Exception ex)
                {
                    _log.Warn($"删除账号备份失败：{backup}", ex);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"枚举账号备份目录失败：{_config.ConfigDirectory}", ex);
        }

        _accounts.Clear();
        _config.Settings.SelectedAccountUuid = null;
        _config.Save();

        // 文件删失败也要释放 TPM 密钥，残留的 accounts.json 反正也解不开了
        var tpmReleased = releaseMachineKey && MachineKey.DeleteTpmKey();
        _log.Info($"已销毁本地账号凭据（删除文件：{fileGone}，释放 TPM 密钥：{tpmReleased}）");
        return fileGone;
    }

    private void MigrateLegacyAccounts()
    {
        var legacy = _config.Settings.LegacyAccounts;
        if (legacy is null || legacy.Count == 0)
        {
            _config.Settings.LegacyAccounts = null;
            return;
        }

        // 已有账号时别让旧迁移数据覆盖，否则新账号会丢
        if (_accounts.Count > 0)
        {
            _config.Settings.LegacyAccounts = null;
            _config.Save();
            _log.Info("accounts.json 已有账号，已忽略 settings.json 里的旧账号迁移数据");
            return;
        }

        _accounts.Clear();
        _accounts.AddRange(legacy);

        if (!Save())
        {
            _log.Warn("旧账号迁移写入 accounts.json 失败，本次会话仍可使用内存中的账号，下次启动将重试迁移");
            return;
        }

        _config.Settings.LegacyAccounts = null;
        _config.Save();
        _log.Info($"已将 settings.json 里的 {_accounts.Count} 个旧账号迁移到 accounts.json");
    }

    private void ValidateSelection()
    {
        if (_loadFailed)
        {
            return;
        }

        var uuid = _config.Settings.SelectedAccountUuid;
        if (string.IsNullOrWhiteSpace(uuid))
        {
            return;
        }

        if (_accounts.Any(account => string.Equals(account.Uuid, uuid, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _config.Settings.SelectedAccountUuid = null;
        _config.Save();
        _log.Warn($"当前账号 {uuid} 在 accounts.json 中不存在，已清空选择");
    }
}

internal sealed class AccountsVault
{
    [JsonPropertyName("readme")]
    public string Readme { get; set; } = AccountStore.ReadmeText;

    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("protector")]
    public string Protector { get; set; } = string.Empty;

    [JsonPropertyName("machineKey")]
    public string MachineKey { get; set; } = string.Empty;

    [JsonPropertyName("outer")]
    public string Outer { get; set; } = string.Empty;

    // Base64：nonce + tag + ciphertext
    [JsonPropertyName("payload")]
    public string Payload { get; set; } = string.Empty;

    [JsonPropertyName("machineKeyFallback")]
    public string? LegacyMachineKeyFallback { get; set; }

    [JsonPropertyName("outerFallback")]
    public string? LegacyOuterFallback { get; set; }
}
