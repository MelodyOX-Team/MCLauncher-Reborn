namespace MCLauncher.Core.Abstractions;

public sealed class ServiceContainer
{
    private readonly Dictionary<Type, object> _singletons = new();
    private readonly object _gate = new();

    public void RegisterSingleton<T>(T instance) where T : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_gate)
        {
            _singletons[typeof(T)] = instance;
        }
    }

    public void RegisterSingleton<T>(Func<ServiceContainer, T> factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            _singletons[typeof(T)] = new Lazy<T>(() => factory(this));
        }
    }

    public T Resolve<T>() where T : class
    {
        if (TryResolve<T>(out var service))
        {
            return service!;
        }

        throw new InvalidOperationException($"服务未注册：{typeof(T).FullName}");
    }

    public bool TryResolve<T>(out T? service) where T : class
    {
        object? entry;
        lock (_gate)
        {
            if (!_singletons.TryGetValue(typeof(T), out entry))
            {
                service = null;
                return false;
            }
        }

        service = entry is Lazy<T> lazy ? lazy.Value : (T)entry;
        return true;
    }
}
