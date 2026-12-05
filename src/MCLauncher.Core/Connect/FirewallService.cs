using System.ComponentModel;
using System.Diagnostics;
using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Connect;

public sealed class FirewallRuleResult
{
    public bool Reused { get; init; }

    public bool Created { get; init; }

    public string? Error { get; init; }

    public string Message => Error is not null
        ? $"未能放通防火墙：{Error} 局域网外的玩家可能无法连接。"
        : Reused
            ? "防火墙已放通：复用上次的入站规则（按启动器程序放行，端口变化无需修改）。"
            : Created
                ? "防火墙已放通：已为启动器新建入站规则（不限端口，后续开房直接复用）。"
                : "防火墙无需额外配置。";
}

public sealed class FirewallRemovalResult
{
    public bool Removed { get; init; }

    public string? Error { get; init; }

    public string Message => Error is not null
        ? $"移除防火墙策略失败：{Error}"
        : Removed
            ? "已移除防火墙策略。"
            : "没有找到需要移除的防火墙策略。";
}

public interface IFirewallService
{
    Task<FirewallRuleResult> EnsureDirectConnectRuleAsync(CancellationToken ct = default);

    Task<FirewallRemovalResult> RemoveDirectConnectRuleAsync(CancellationToken ct = default);
}

public sealed class WindowsFirewallService : IFirewallService
{
    // 固定规则名（不含空格，避免命令行转义差异），每次开房时据此判断是复用还是新建。
    public const string RuleName = "MCLauncher-Reborn-Direct-Connect";

    private readonly ILogger _log;

    public WindowsFirewallService(ILogger log)
    {
        _log = log;
    }

    public async Task<FirewallRuleResult> EnsureDirectConnectRuleAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FirewallRuleResult();
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new FirewallRuleResult { Error = "无法确定启动器程序路径。" };
        }

        try
        {
            if (await RuleExistsAsync(ct).ConfigureAwait(false))
            {
                _log.Info("复用已有防火墙入站规则：" + RuleName);
                return new FirewallRuleResult { Reused = true };
            }

            var error = await CreateRuleAsync(exePath, ct).ConfigureAwait(false);
            if (error is not null)
            {
                _log.Warn("放通防火墙失败：" + error);
                return new FirewallRuleResult { Error = error };
            }

            _log.Info("已新建防火墙入站规则：" + RuleName);
            return new FirewallRuleResult { Created = true };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            _log.Warn("配置防火墙失败", ex);
            return new FirewallRuleResult { Error = ex.Message };
        }
    }

    public async Task<FirewallRemovalResult> RemoveDirectConnectRuleAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FirewallRemovalResult();
        }

        try
        {
            if (!await RuleExistsAsync(ct).ConfigureAwait(false))
            {
                return new FirewallRemovalResult();
            }

            var error = await RunElevatedNetshAsync(
                    $"advfirewall firewall delete rule name=\"{RuleName}\"", ct)
                .ConfigureAwait(false);
            if (error is not null)
            {
                _log.Warn("移除防火墙策略失败：" + error);
                return new FirewallRemovalResult { Error = error };
            }

            _log.Info("已移除防火墙入站规则：" + RuleName);
            return new FirewallRemovalResult { Removed = true };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            _log.Warn("移除防火墙策略失败", ex);
            return new FirewallRemovalResult { Error = ex.Message };
        }
    }

    private static async Task<bool> RuleExistsAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("advfirewall");
        psi.ArgumentList.Add("firewall");
        psi.ArgumentList.Add("show");
        psi.ArgumentList.Add("rule");
        psi.ArgumentList.Add("name=" + RuleName);

        using var process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }

        // 先读走输出，避免重定向管道写满后 netsh 卡住。
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);

        return process.ExitCode == 0;
    }

    private static Task<string?> CreateRuleAsync(string exePath, CancellationToken ct)
    {
        // 按启动器程序放行入站 TCP：程序内的直连转发端口每次随机，程序级规则可以一直复用。
        var arguments = "advfirewall firewall add rule "
                        + $"name=\"{RuleName}\" dir=in action=allow protocol=TCP "
                        + $"program=\"{exePath}\" profile=any enable=yes";
        return RunElevatedNetshAsync(arguments, ct);
    }

    private static async Task<string?> RunElevatedNetshAsync(string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return "无法启动 netsh.exe。";
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode == 0 ? null : $"netsh 退出码 {process.ExitCode}。";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "已取消管理员授权。";
        }
    }
}
