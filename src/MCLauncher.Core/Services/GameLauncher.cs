using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Logging;
using MCLauncher.Core.Models;

namespace MCLauncher.Core.Services;

// 参数一律走 ArgumentList，自己拼命令行迟早被路径里的空格、引号、中文切错
public sealed class GameLauncher
{
    private readonly ILogger _log;

    public GameLauncher(ILogger log)
    {
        _log = log;
    }

    public GameProcess Start(LaunchCommand command, LaunchLogBuffer logBuffer, int javaMajorVersion)
    {
        var encoding = ResolveOutputEncoding(javaMajorVersion);

        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = command.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
        };

        var wrapper = LaunchArgumentBuilder.SplitArguments(command.WrapperCommand ?? string.Empty);
        if (wrapper.Count > 0)
        {
            startInfo.FileName = wrapper[0];
            for (var i = 1; i < wrapper.Count; i++)
            {
                startInfo.ArgumentList.Add(wrapper[i]);
            }

            startInfo.ArgumentList.Add(command.JavaPath);
        }
        else
        {
            startInfo.FileName = command.JavaPath;
        }

        foreach (var argument in command.ToArgumentList())
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in command.Environment)
        {
            startInfo.Environment[key] = value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                logBuffer.Append(e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                logBuffer.Append(e.Data);
            }
        };

        _log.Info($"启动游戏：{command.JavaPath}（工作目录 {command.WorkingDirectory}）");
        _log.Trace(command.ToSafeDisplayString());

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"无法启动 Java 进程：{command.JavaPath}");
            }
        }
        catch
        {
            // Start 失败也要释放进程句柄
            process.Dispose();
            throw;
        }

        ApplyPriority(process, command.Priority);

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return new GameProcess(process);
    }

    private void ApplyPriority(Process process, GameProcessPriority priority)
    {
        if (priority == GameProcessPriority.Normal)
        {
            return;
        }

        var priorityClass = priority switch
        {
            GameProcessPriority.Low => ProcessPriorityClass.Idle,
            GameProcessPriority.BelowNormal => ProcessPriorityClass.BelowNormal,
            GameProcessPriority.AboveNormal => ProcessPriorityClass.AboveNormal,
            GameProcessPriority.High => ProcessPriorityClass.High,
            GameProcessPriority.RealTime => ProcessPriorityClass.RealTime,
            _ => ProcessPriorityClass.Normal,
        };

        try
        {
            process.PriorityClass = priorityClass;
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                       or System.ComponentModel.Win32Exception
                                       or NotSupportedException)
        {
            _log.Warn($"设置游戏进程优先级失败（{priority}）", ex);
        }
    }

    // Java 18 起标准流固定 UTF-8；更早的用系统 ANSI（中文 Windows 是 GBK），否则中文日志乱码
    public static Encoding ResolveOutputEncoding(int javaMajorVersion)
    {
        if (javaMajorVersion >= 18)
        {
            return new UTF8Encoding(false);
        }

        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new UTF8Encoding(false);
        }
    }

    public static string DescribeExitCode(int exitCode) => exitCode switch
    {
        0 => "正常退出",
        -1 => "进程被强制结束",
        1 => "游戏异常退出（常见于 Mod 报错或缺少依赖）",
        _ => $"游戏异常退出（退出码 {exitCode}）",
    };
}

public sealed class GameProcess : IDisposable
{
    private readonly Process _process;
    private bool _disposed;

    internal GameProcess(Process process)
    {
        _process = process;
        Id = process.Id;
    }

    public int Id { get; }

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    // 窗口没建好或进程已退出时为 0；只有 Windows 有意义
    [SupportedOSPlatform("windows")]
    public IntPtr MainWindowHandle
    {
        get
        {
            try
            {
                return _process.MainWindowHandle;
            }
            catch (InvalidOperationException)
            {
                return IntPtr.Zero;
            }
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken ct = default)
    {
        await _process.WaitForExitAsync(ct).ConfigureAwait(false);

        // 再同步等一次，等异步输出回调投递完，日志不丢尾巴
        _process.WaitForExit();

        return _process.ExitCode;
    }

    public void Kill()
    {
        try
        {
            if (!HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _process.Dispose();
    }
}
