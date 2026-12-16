using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Security;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class AccountService
{
    private readonly ConfigService _config;
    private readonly AccountStore _store;
    private readonly ILogger _log;

    // 账号健康检查在后台线程跑，_store.Items 的访问都得进这把锁
    private readonly object _gate = new();

    public AccountService(ConfigService config, ILogger log)
    {
        _config = config;
        _log = log;
        _store = new AccountStore(config, log);
        _store.Load();
    }

    public IReadOnlyList<Account> Accounts
    {
        get
        {
            lock (_gate)
            {
                return _store.Accounts.ToArray();
            }
        }
    }

    public Account? Selected
    {
        get
        {
            lock (_gate)
            {
                var uuid = _config.Settings.SelectedAccountUuid;

                if (!string.IsNullOrWhiteSpace(uuid))
                {
                    var match = _store.Accounts.FirstOrDefault(
                        a => string.Equals(a.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
                    if (match is not null && !match.IsDisabled)
                    {
                        return match;
                    }
                }

                return _store.Accounts.FirstOrDefault(a => !a.IsDisabled);
            }
        }
    }

    public Account AddOffline(string name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("玩家名不能为空", nameof(name));
        }

        if (trimmed.Length > 16)
        {
            throw new ArgumentException("玩家名不能超过 16 个字符", nameof(name));
        }

        lock (_gate)
        {
            var uuid = HashUtil.OfflinePlayerUuid(trimmed);
            var existing = _store.Accounts.FirstOrDefault(a => a.Uuid == uuid);
            if (existing is not null)
            {
                Select(existing);
                return existing;
            }

            var account = Account.CreateOffline(trimmed, uuid);
            _store.Items.Add(account);
            var previousSelected = _config.Settings.SelectedAccountUuid;
            _config.Settings.SelectedAccountUuid = account.Uuid;

            try
            {
                PersistOrThrow();
            }
            catch
            {
                // 存不下来就回滚，不然内存里会留下一个没落盘的账号
                _store.Items.Remove(account);
                _config.Settings.SelectedAccountUuid = previousSelected;
                throw;
            }

            _log.Info($"已添加离线账号：{account.Name}");
            return account;
        }
    }

    public void Upsert(Account account)
    {
        lock (_gate)
        {
            var index = _store.Items.FindIndex(a => a.Uuid == account.Uuid);
            var previous = index >= 0 ? _store.Items[index] : null;
            if (index >= 0)
            {
                _store.Items[index] = account;
            }
            else
            {
                _store.Items.Add(account);
            }

            var previousSelected = _config.Settings.SelectedAccountUuid;
            _config.Settings.SelectedAccountUuid = account.Uuid;

            try
            {
                PersistOrThrow();
            }
            catch
            {
                if (index >= 0)
                {
                    _store.Items[index] = previous!;
                }
                else
                {
                    _store.Items.Remove(account);
                }

                _config.Settings.SelectedAccountUuid = previousSelected;
                throw;
            }
        }
    }

    public void Select(Account account)
    {
        lock (_gate)
        {
            _config.Settings.SelectedAccountUuid = account.Uuid;
            _config.Save();
        }

        _log.Info($"已切换账号：{account}");
    }

    public void Update(Account account)
    {
        lock (_gate)
        {
            var index = _store.Items.FindIndex(a => a.Uuid == account.Uuid);
            if (index >= 0)
            {
                _store.Items[index] = account;
            }
            else
            {
                _store.Items.Add(account);
            }

            Persist();
        }
    }

    // 刷新流程写回专用：在同一把锁内确认账号仍存在且还是刷新前读取到的那个实例，
    // 再替换并持久化。返回 false 表示账号已被删除或被其它路径更新，调用方不能盲目写回，
    // 否则会把已删除的账号“复活”或用旧快照覆盖并发更新。
    public bool TryReplace(Account expected, Account account)
    {
        lock (_gate)
        {
            var index = _store.Items.FindIndex(a =>
                string.Equals(a.Uuid, expected.Uuid, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || !ReferenceEquals(_store.Items[index], expected))
            {
                return false;
            }

            _store.Items[index] = account;
            Persist();
            return true;
        }
    }

    public void SetDisabled(Account account, bool disabled, string? reason = null)
    {
        lock (_gate)
        {
            var target = _store.Items.Find(a => a.Uuid == account.Uuid) ?? account;
            target.IsDisabled = disabled;
            target.DisabledReason = disabled ? reason : null;
            Persist();
        }

        _log.Info(disabled
            ? $"账号已标记为失效：{account.Name}（{reason}）"
            : $"账号已恢复可用：{account.Name}");
    }

    public bool Remove(Account account)
    {
        lock (_gate)
        {
            var removed = _store.Items.RemoveAll(a => a.Uuid == account.Uuid) > 0;
            if (!removed)
            {
                return false;
            }

            if (string.Equals(
                    _config.Settings.SelectedAccountUuid, account.Uuid, StringComparison.OrdinalIgnoreCase))
            {
                _config.Settings.SelectedAccountUuid = _store.Accounts.FirstOrDefault()?.Uuid;
            }

            Persist();
        }

        _log.Info($"已删除账号：{account.Name}");
        return true;
    }

    public bool PurgeAllAccounts(bool releaseMachineKey = true)
    {
        lock (_gate)
        {
            return _store.Purge(releaseMachineKey);
        }
    }

    private void Persist()
    {
        // 令牌是轮换的：内存里换成了新令牌而磁盘上还是旧令牌，下次启动就会被判定失效、要求重新登录。
        // 这里不能静默吞掉失败，至少要在日志里留下可定位的记录。
        if (!_store.Save())
        {
            _log.Error($"账号文件保存失败：{_store.LastSaveError ?? "未知原因"}");
        }

        _config.Save();
    }

    private void PersistOrThrow()
    {
        if (!_store.Save())
        {
            throw new MachineKeyUnavailableException(
                _store.LastSaveError ?? "账号凭据无法安全保存，已拒绝登录。");
        }

        _config.Save();
    }
}
