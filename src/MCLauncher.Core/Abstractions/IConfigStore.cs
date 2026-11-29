namespace MCLauncher.Core.Abstractions;

public interface IConfigStore
{
    string ConfigDirectory { get; }

    T Load<T>(string fileName, Func<T> createDefault) where T : class;

    bool Save<T>(string fileName, T value) where T : class;
}
