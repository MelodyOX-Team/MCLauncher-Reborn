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
    private readonly AccountService _accounts;
    private readonly MicrosoftAuthService _msAuth;
    private readonly AuthlibAuthService _authlib;
    private readonly ConfigService _config;
    private readonly ILogger _log;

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
            var refreshed = await RefreshAsync(account, ct).ConfigureAwait(false);

            _accounts.Update(refreshed);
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
            var prepared = account.IsMicrosoft
                ? await _msAuth.EnsureFreshAsync(account, TimeSpan.FromMinutes(5), null, ct).ConfigureAwait(false)
                : await _authlib.EnsureValidAsync(account, ct).ConfigureAwait(false);

            _accounts.Update(prepared);
            _config.Save();
            return prepared;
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
