using System.Collections.Concurrent;
using System.Net;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Services.Auth;

namespace MCLauncher.Core.Services;

public enum AccountHealth
{
    Usable,

    Unavailable,

    Unknown,
}

public sealed class AccountCheckResult
{
    public required Account Account { get; init; }

    public required AccountHealth Health { get; init; }

    public string? Message { get; init; }
}

public sealed class AccountUnavailableException : Exception
{
    public AccountUnavailableException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

// 只有服务器明确拒绝才算失效；网络错误、限流一律算「未知」，断网一次不能把账号永久禁用
public sealed class AccountHealthService
{
    // 检查/刷新期间账号被删除时的统一文案：既用于异常，也用于结果展示。
    public const string AccountDeletedMessage = "账号已被删除，请重新选择账号后再试";

    private readonly AccountService _accounts;
    private readonly MicrosoftAuthService _msAuth;
    private readonly AuthlibAuthService _authlib;
    private readonly ConfigService _config;
    private readonly ILogger _log;

    // 「检查账号」与「启动游戏」可能同时拿同一份 refresh_token 去刷新；微软的令牌会轮换，
    // 并发刷新会一个成功一个 invalid_grant，最后写者还可能把新令牌覆盖成旧值。
    // 这里按账号 UUID 串行化刷新，并在锁内重新读取最新账号。
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public AccountHealthService(
        AccountService accounts,
        MicrosoftAuthService msAuth,
        AuthlibAuthService authlib,
        ConfigService config,
        ILogger log)
    {
        _accounts = accounts;
        _msAuth = msAuth;
        _authlib = authlib;
        _config = config;
        _log = log;
    }

    public async Task<AccountCheckResult> CheckAsync(Account account, CancellationToken ct = default)
    {
        if (account.Kind == AccountKind.Offline)
        {
            return new AccountCheckResult
            {
                Account = account,
                Health = AccountHealth.Usable,
                Message = "离线账号不需要检查",
            };
        }

        try
        {
            var refreshed = await WithRefreshLockAsync(
                account, latest => RefreshAsync(latest, ct), ct).ConfigureAwait(false);

            _accounts.SetDisabled(refreshed, false);
            _config.Save();

            return new AccountCheckResult
            {
                Account = refreshed,
                Health = AccountHealth.Usable,
                Message = "可用",
            };
        }
        catch (AccountUnavailableException ex)
        {
            // 检查期间账号被删除：别再标记"已失效，请删除后重新登录"，它已经不在列表里了。
            var stillExists = _accounts.Accounts.Any(a =>
                string.Equals(a.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase));
            if (!stillExists)
            {
                return new AccountCheckResult
                {
                    Account = account,
                    Health = AccountHealth.Unknown,
                    Message = AccountDeletedMessage,
                };
            }

            _accounts.SetDisabled(account, true, ex.Message);
            _config.Save();

            return new AccountCheckResult
            {
                Account = account,
                Health = AccountHealth.Unavailable,
                Message = ex.Message,
            };
        }
        catch (OperationCanceledException)
        {
            // 取消要原样抛出，别伪装成网络故障
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn($"检查账号失败（{account.Name}）", ex);
            return new AccountCheckResult
            {
                Account = account,
                Health = AccountHealth.Unknown,
                Message = "暂时无法检查：" + ex.Message,
            };
        }
    }

    public async Task<Account> PrepareForLaunchAsync(Account account, CancellationToken ct = default)
    {
        if (account.Kind == AccountKind.Offline)
        {
            return account;
        }

        if (account.IsDisabled)
        {
            throw new AccountUnavailableException(DescribeDisabled(account));
        }

        try
        {
            return await WithRefreshLockAsync(
                account,
                latest =>
                {
                    if (latest.IsDisabled)
                    {
                        throw new AccountUnavailableException(DescribeDisabled(latest));
                    }

                    return latest.IsMicrosoft
                        ? _msAuth.EnsureFreshAsync(latest, TimeSpan.FromMinutes(5), null, ct)
                        : _authlib.EnsureValidAsync(latest, ct);
                },
                ct).ConfigureAwait(false);
        }
        catch (MsAuthException ex) when (IsPermanent(ex.Failure))
        {
            _accounts.SetDisabled(account, true, ex.Message);
            _config.Save();
            throw new AccountUnavailableException(DescribeDisabled(account), ex);
        }
        catch (AuthlibAuthException ex) when (IsPermanent(ex))
        {
            _accounts.SetDisabled(account, true, ex.Message);
            _config.Save();
            throw new AccountUnavailableException(DescribeDisabled(account), ex);
        }
    }

    // 锁内重新取最新账号，避免用等锁前的旧令牌覆盖掉别人刚刷新出来的新令牌；
    // 刷新成功后立即落盘，下一次等待者才能读到新值。
    private async Task<Account> WithRefreshLockAsync(
        Account account,
        Func<Account, Task<Account>> refresh,
        CancellationToken ct)
    {
        var gate = _refreshLocks.GetOrAdd(account.Uuid, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var latest = _accounts.Accounts.FirstOrDefault(a =>
                string.Equals(a.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase));

            // 账号可能在等锁期间被删除：此时既不该刷新，更不能把令牌写回去"复活"它。
            if (latest is null)
            {
                throw new AccountUnavailableException(AccountDeletedMessage);
            }

            var refreshed = await refresh(latest).ConfigureAwait(false);

            // 刷新期间账号可能被删除，或被登录/编辑等其它路径更新：
            // 检查与写回必须在 AccountService 的同一把锁内完成，避免中间窗口把已删除账号写回去。
            if (_accounts.TryReplace(latest, refreshed))
            {
                return refreshed;
            }

            // 写回失败：区分账号被删除还是被并发更新。
            var stillExists = _accounts.Accounts.Any(a =>
                string.Equals(a.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase));

            // 刷新期间账号被删除：不能把刷新结果交回去，否则调用方会拿已删账号的令牌继续用。
            if (!stillExists)
            {
                _log.Warn($"账号 {account.Name} 在刷新期间被删除，已放弃刷新结果");
                throw new AccountUnavailableException(AccountDeletedMessage);
            }

            // 被登录/编辑等其它路径更新过：放弃写回旧快照，但仍可返回刚刷新好的令牌。
            _log.Warn($"账号 {account.Name} 在刷新期间被修改，已放弃写回刷新结果");
            return refreshed;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Account> RefreshAsync(Account account, CancellationToken ct)
    {
        if (account.IsMicrosoft)
        {
            if (string.IsNullOrWhiteSpace(account.RefreshToken))
            {
                throw new AccountUnavailableException("没有刷新令牌，需要重新登录");
            }

            try
            {
                return await _msAuth.RefreshAsync(account, null, ct).ConfigureAwait(false);
            }
            catch (MsAuthException ex) when (IsPermanent(ex.Failure))
            {
                throw new AccountUnavailableException(ex.Message, ex);
            }
        }

        try
        {
            return await _authlib.EnsureValidAsync(account, ct).ConfigureAwait(false);
        }
        catch (AuthlibAuthException ex) when (IsPermanent(ex))
        {
            throw new AccountUnavailableException(ex.Message, ex);
        }
    }

    private static string DescribeDisabled(Account account) =>
        $"账号「{account.Name}」已失效（{account.DisabledReason ?? "需要重新登录"}），"
        + "请到「账号」页重新登录后再启动。";

    private static bool IsPermanent(MsAuthFailure failure) => failure is
        MsAuthFailure.MustSignInAgain
        or MsAuthFailure.AccountBanned
        or MsAuthFailure.AccountSuspended
        or MsAuthFailure.NoGameOwnership
        or MsAuthFailure.NoXboxAccount
        or MsAuthFailure.RegionBlocked
        or MsAuthFailure.ChildAccount;

    // 只有 401/403 或明确的 Yggdrasil 错误码才算失效，JSON 解析失败不能置灰
    private static bool IsPermanent(AuthlibAuthException ex)
    {
        if (ex.ErrorCode is "ForbiddenOperationException" or "TokenExpiredException")
        {
            return true;
        }

        return ex.InnerException is HttpApiException api
            && api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
    }
}
