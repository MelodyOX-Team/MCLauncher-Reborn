using System.Diagnostics;
using System.Text;
using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Logging;

public sealed class FileLogSink : ILogSink, IDisposable
{
    private const long MaxBytes = 4 * 1024 * 1024;

    private const int FlushThreshold = 32;

    private const int RetentionDays = 7;

    private readonly string _directory;
    private readonly LogLevel _minimumLevel;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private string? _currentFile;
    private int _pendingLines;
    private bool _disposed;

    public FileLogSink(string directory, LogLevel minimumLevel = LogLevel.Info)
    {
        _directory = directory;
        _minimumLevel = minimumLevel;
        Directory.CreateDirectory(_directory);
        CleanupExpiredLogs();
    }

    public void Write(LogLevel level, string message)
    {
        if (level < _minimumLevel)
        {
            return;
        }

        lock (_gate)
        {
            // 退出阶段后台线程还会写，已释放就别再开文件，否则句柄关不掉。
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriter();
                _writer!.WriteLine(message);
                _pendingLines++;

                // Warn 以上直接落盘，崩溃前的最后几条别丢。
                if (level >= LogLevel.Warn || _pendingLines >= FlushThreshold)
                {
                    FlushLocked();
                }

                if (_writer!.BaseStream.Length > MaxBytes)
                {
                    FlushLocked();
                    _writer.Dispose();
                    _writer = null;
                    Rotate();
                }
            }
            catch (Exception ex)
            {
                // 不能写文件（磁盘满/文件被独占/目录被删）时至少留一条 Trace，
                // 否则表现是"日志突然没有新内容"，没有任何线索。
                Trace.TraceWarning($"日志写入失败：{ex.Message}");
            }
        }
    }

    private void FlushLocked()
    {
        _pendingLines = 0;
        _writer?.Flush();
    }

    private void EnsureWriter()
    {
        var file = Path.Combine(_directory, $"launcher-{DateTime.Now:yyyyMMdd}.log");
        if (_writer is not null && string.Equals(_currentFile, file, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 先释放旧 writer 并置空：新文件打开失败时下次写入还能重试，不会一直落在已释放的 writer 上。
        _writer?.Dispose();
        _writer = null;
        _currentFile = null;
        _pendingLines = 0;

        var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read);
        StreamWriter writer;
        try
        {
            writer = new StreamWriter(stream, Encoding.UTF8);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        _currentFile = file;
        _writer = writer;
    }

    private void Rotate()
    {
        var file = _currentFile;
        if (file is null || !File.Exists(file))
        {
            return;
        }

        try
        {
            var backup = Path.Combine(_directory, $"launcher-{DateTime.Now:yyyyMMdd}-{DateTime.Now:HHmmss}.log");
            File.Move(file, backup);
        }
        catch (Exception ex)
        {
            // 文件被占用时轮转不了，等下次写再试；原因得留一行，否则日志只涨不轮换。
            AppendWarning(file, $"日志轮转失败，将在下次写入时重试：{ex.Message}");
        }
    }

    private void CleanupExpiredLogs()
    {
        var cutoff = DateTime.Now.AddDays(-RetentionDays);
        var todayFile = Path.Combine(_directory, $"launcher-{DateTime.Now:yyyyMMdd}.log");

        string[] files;
        try
        {
            files = Directory.GetFiles(_directory, "launcher-*.log");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"日志清理失败，无法枚举目录 {_directory}：{ex.Message}");
            return;
        }

        foreach (var file in files)
        {
            try
            {
                if (string.Equals(file, todayFile, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (info.Exists && info.LastWriteTime < cutoff)
                {
                    info.Delete();
                }
            }
            catch (Exception ex)
            {
                AppendWarning(todayFile, $"日志清理失败，无法删除 {Path.GetFileName(file)}：{ex.Message}");
            }
        }
    }

    // 不能走 Write：文件已超阈值，会立刻轮转，递归下去。
    private static void AppendWarning(string? file, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [WRN] {message}";
        Trace.TraceWarning(line);

        if (file is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            try
            {
                FlushLocked();
            }
            catch
            {
            }

            _writer?.Dispose();
            _writer = null;
        }
    }
}
