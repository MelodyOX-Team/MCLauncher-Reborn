using System.Text;
using MCLauncher.Core.Abstractions;

namespace MCLauncher.Core.Logging;

public sealed class LaunchLogBuffer
{
    private readonly Queue<string> _lines;
    private readonly int _capacity;
    private readonly object _gate = new();

    public LaunchLogBuffer(int capacity = 2000)
    {
        _capacity = Math.Max(64, capacity);
        _lines = new Queue<string>(_capacity);
    }

    // 在工作线程上触发，UI 需要自己 marshal。
    public event Action<string>? LineAdded;

    public event Action? Cleared;

    public int Capacity => _capacity;

    public int Generation { get; private set; }

    public void Append(string line)
    {
        if (line is null)
        {
            return;
        }

        lock (_gate)
        {
            _lines.Enqueue(line);
            while (_lines.Count > _capacity)
            {
                _lines.Dequeue();
            }

            // 在同一把锁内派发，避免与 Clear 交错成"清空后又冒出一行"。
            try
            {
                LineAdded?.Invoke(line);
            }
            catch
            {
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
            Generation++;

            try
            {
                Cleared?.Invoke();
            }
            catch
            {
            }
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
        {
            return _lines.ToArray();
        }
    }

    public string Join() => string.Join(Environment.NewLine, Snapshot());

    public ILogSink CreateSink() => new BufferSink(this);

    private sealed class BufferSink : ILogSink
    {
        private readonly LaunchLogBuffer _buffer;

        public BufferSink(LaunchLogBuffer buffer) => _buffer = buffer;

        public void Write(LogLevel level, string message) => _buffer.Append(message);
    }
}
