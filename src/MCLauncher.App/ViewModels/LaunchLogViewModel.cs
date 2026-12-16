using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Input;
using MCLauncher.App.ViewModels.Mvvm;

namespace MCLauncher.App.ViewModels;

public sealed class LaunchLogViewModel : ViewModelBase
{
    private const int MaxLines = 3000;

    // 只读尾部，几百 MB 的日志整个读进来会卡死界面。
    private const int TailBytes = 256 * 1024;

    private readonly LauncherStack _stack;
    private readonly Queue<string> _lines = new();
    private readonly object _gate = new();
    private string _logText = string.Empty;
    private string _sourceText = "尚未读取日志文件";
    private bool _hasProcessOutput;
    private int _rebuildPending;
    private int _logTextResetVersion;

    public LaunchLogViewModel(LauncherStack stack)
    {
        _stack = stack;

        AskDoubaoCommand = new RelayCommand(() => OpenUrl("https://www.doubao.com/chat/"));
        AskDeepSeekCommand = new RelayCommand(() => OpenUrl("https://chat.deepseek.com/"));
        ClearCommand = new RelayCommand(ClearAll);

        // 页面首次导航才创建，之前已经启动过就从缓冲补内容，别再读 latest.log，否则新旧日志混在一起。
        var buffer = _stack.LaunchLog;
        if (buffer.Generation > 0)
        {
            ReplaceLines(buffer.Join());
            _hasProcessOutput = true;
            SourceText = "本次启动输出";
        }

        // 读进程输出的是后台线程，必须切回 UI。
        _stack.LaunchLog.LineAdded += line => UiThread.Post(() => Append(line));

        _stack.LaunchLog.Cleared += () => UiThread.Post(() =>
        {
            lock (_gate)
            {
                _lines.Clear();
            }

            if (_logText.Length > 0)
            {
                Interlocked.Increment(ref _logTextResetVersion);
            }

            LogText = string.Empty;
            _hasProcessOutput = true;
            SourceText = "本次启动输出";
        });
    }

    public string LogText
    {
        get => _logText;
        private set => SetProperty(ref _logText, value);
    }

    // 每次 LogText 被整段替换（清空或切换日志源）时递增；追加与超过上限后的裁剪重建不递增。
    public int LogTextResetVersion => Volatile.Read(ref _logTextResetVersion);

    public string SourceText
    {
        get => _sourceText;
        private set => SetProperty(ref _sourceText, value);
    }

    public ICommand AskDoubaoCommand { get; }

    public ICommand AskDeepSeekCommand { get; }

    public ICommand ClearCommand { get; }

    public void RefreshFromFile()
    {
        if (_hasProcessOutput)
        {
            return;
        }

        string? failedPath = null;
        foreach (var latest in LatestLogCandidates())
        {
            try
            {
                var text = ReadTail(latest);
                ReplaceLines(text);
                SourceText = latest;
                return;
            }
            catch (Exception ex)
            {
                _stack.Log.Warn($"读取启动日志失败：{latest}", ex);
                failedPath = latest;
            }
        }

        SourceText = failedPath is null
            ? "未找到 latest.log，仅显示本次启动输出"
            : $"读取失败：{failedPath}";
    }

    private IEnumerable<string> LatestLogCandidates()
    {
        foreach (var dir in LogDirectoryCandidates())
        {
            var latest = Path.Combine(dir, "latest.log");
            if (File.Exists(latest))
            {
                yield return latest;
            }
        }
    }

    private IEnumerable<string> LogDirectoryCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 隔离实例的日志在 versions/<id>/logs，必须先于共享根目录，否则会命中根目录残留的旧日志。
        var versionId = _stack.Config.Settings.SelectedInstanceId;
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            var instance = Path.Combine(
                _stack.GetInstanceDirectory(versionId, _stack.IsIsolated(versionId)), "logs");
            if (seen.Add(instance))
            {
                yield return instance;
            }
        }

        var root = Path.Combine(_stack.GameRoot, "logs");
        if (seen.Add(root))
        {
            yield return root;
        }
    }

    private static string ReadTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > TailBytes)
        {
            stream.Seek(-TailBytes, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private void ReplaceLines(string text)
    {
        lock (_gate)
        {
            _lines.Clear();
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.TrimEnd('\r');
                if (trimmed.Length == 0)
                {
                    continue;
                }

                _lines.Enqueue(trimmed);
                while (_lines.Count > MaxLines)
                {
                    _lines.Dequeue();
                }
            }
        }

        RebuildText(isReplacement: true);
    }

    private void ClearAll()
    {
        var deleted = 0;
        var failed = 0;

        foreach (var dir in LogDirectoryCandidates())
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.GetFiles(dir))
            {
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex)
                {
                    failed++;
                    _stack.Log.Warn($"删除日志文件失败：{file}", ex);
                }
            }
        }

        // 先清缓冲，Cleared 会把界面和 _hasProcessOutput 一起复位；结果文案最后再写，否则会被覆盖。
        _stack.LaunchLog.Clear();

        lock (_gate)
        {
            _lines.Clear();
        }

        if (_logText.Length > 0)
        {
            Interlocked.Increment(ref _logTextResetVersion);
        }

        LogText = string.Empty;
        SourceText = failed == 0
            ? $"已删除 {deleted} 个日志文件"
            : $"已删除 {deleted} 个日志文件，{failed} 个删除失败（游戏运行中？）";
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"打开链接失败：{url}，{ex.Message}");
        }
    }

    private void Append(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > MaxLines)
            {
                _lines.Dequeue();
            }
        }

        ScheduleRebuild();
    }

    // 每来一行都整串重建最多 3000 行是 O(n²)，合并成每个 UI 周期最多重建一次。
    private void ScheduleRebuild()
    {
        if (Interlocked.Exchange(ref _rebuildPending, 1) != 0)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Interlocked.Exchange(ref _rebuildPending, 0);
            RebuildText();
            return;
        }

        // 必须排队到下一个 UI 周期：即使当前就在 UI 线程上，也不能同步重建，否则节流形同虚设。
        dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _rebuildPending, 0);
            RebuildText();
        });
    }

    private void RebuildText(bool isReplacement = false)
    {
        var builder = new StringBuilder();
        lock (_gate)
        {
            foreach (var item in _lines)
            {
                builder.AppendLine(item);
            }
        }

        var text = builder.ToString();
        // 只有内容确实被替换时才递增，避免同内容刷新后页面把下一次正常追加误判成换源。
        if (isReplacement && !string.Equals(text, _logText, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _logTextResetVersion);
        }

        LogText = text;
    }
}
