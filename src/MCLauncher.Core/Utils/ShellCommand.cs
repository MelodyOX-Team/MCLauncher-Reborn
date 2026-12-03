using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace MCLauncher.Core.Utils;

public static class ShellCommand
{
    public static async Task<int> RunAsync(
        string command,
        string workingDirectory,
        Action<string>? onOutput = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return 0;
        }

        var comspec = Environment.GetEnvironmentVariable("ComSpec");
        if (string.IsNullOrWhiteSpace(comspec))
        {
            comspec = "cmd.exe";
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = comspec,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ResolveConsoleEncoding(),
            StandardErrorEncoding = ResolveConsoleEncoding(),
        };

        // 整条命令交给 cmd 解析。别用 ArgumentList：.NET 的转义会弄坏命令里的引号。
        startInfo.Arguments = "/d /s /c \"" + command + "\"";

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onOutput?.Invoke(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onOutput?.Invoke(e.Data);
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("无法启动命令解释器");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            // Kill 后要等进程真正退出，不然可能留下还在写输出的子进程。
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            throw;
        }

        // WaitForExitAsync 在进程退出时就返回了，再等一次确保重定向流读完。
        process.WaitForExit();
        return process.ExitCode;
    }

    // cmd 的输出字节跟随其控制台输出代码页；无控制台（WPF 启动器重定向）时用 OEM 代码页。
    // 直接按 ANSI 代码页解码在 UTF-8 控制台或西欧系统上会把中文输出解成乱码。
    private static Encoding ResolveConsoleEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var codePage = TryGetConsoleOutputCodePage() ?? CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new UTF8Encoding(false);
        }
    }

    private static int? TryGetConsoleOutputCodePage()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var codePage = GetConsoleOutputCP();
            return codePage != 0 ? (int)codePage : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleOutputCP();
}
