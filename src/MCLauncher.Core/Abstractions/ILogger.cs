namespace MCLauncher.Core.Abstractions;

public enum LogLevel
{
    Trace,
    Info,
    Warn,
    Error,
}

public interface ILogSink
{
    void Write(LogLevel level, string message);
}

public interface ILogger
{
    void Trace(string message);

    void Info(string message);

    void Warn(string message, Exception? exception = null);

    void Error(string message, Exception? exception = null);

    void AttachSink(ILogSink sink);
}
