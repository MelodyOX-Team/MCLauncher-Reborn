namespace MCLauncher.Core.Abstractions;

public sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public InlineProgress(Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    public void Report(T value)
    {
        try
        {
            _handler(value);
        }
        catch
        {
            // 回调抛异常不能把工作线程带崩。
        }
    }
}
