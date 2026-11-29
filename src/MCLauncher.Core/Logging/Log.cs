using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Logging;

public sealed class Log : ILogger
{
    private readonly List<ILogSink> _sinks = new();
    private readonly object _gate = new();

    public static Log Default { get; } = new();

    public void AttachSink(ILogSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            _sinks.Add(sink);
        }
    }

    public void Trace(string message) => Write(LogLevel.Trace, message);

    public void Info(string message) => Write(LogLevel.Info, message);

    public void Warn(string message, Exception? exception = null) =>
        Write(LogLevel.Warn, Compose(message, exception));

    public void Error(string message, Exception? exception = null) =>
        Write(LogLevel.Error, Compose(message, exception));

    private static string Compose(string message, Exception? exception) =>
        exception is null ? message : $"{message}{Environment.NewLine}{exception}";

    private void Write(LogLevel level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{Abbrev(level)}] {message}";

        ILogSink[] targets;
        lock (_gate)
        {
            targets = _sinks.ToArray();
        }

        foreach (var sink in targets)
        {
            try
            {
                sink.Write(level, line);
            }
            catch
            {
            }
        }
    }

    private static string Abbrev(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Info => "INF",
        LogLevel.Warn => "WRN",
        LogLevel.Error => "ERR",
        _ => "???",
    };
}
