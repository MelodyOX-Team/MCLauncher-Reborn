using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class JsonConfigStore : IConfigStore
{
    private readonly ILogger _log;

    // 按文件名记录，避免某个文件备份失败后连累其它配置文件无法保存。
    private readonly HashSet<string> _blockedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _blockGate = new();

    public JsonConfigStore(string configDirectory, ILogger log)
    {
        ConfigDirectory = configDirectory;
        _log = log;
        Directory.CreateDirectory(configDirectory);
    }

    public string ConfigDirectory { get; }

    public T Load<T>(string fileName, Func<T> createDefault) where T : class
    {
        var path = Path.Combine(ConfigDirectory, fileName);
        if (!File.Exists(path))
        {
            return createDefault();
        }

        try
        {
            var value = JsonUtil.DeserializeFromFile<T>(path);
            return value ?? createDefault();
        }
        catch (ProtectedValueException ex)
        {
            // 敏感字段解不开时不能直接回退默认值再保存，否则原密文会被空值覆盖。
            _log.Error($"配置文件中的敏感字段无法解密，已备份原文件：{path}", ex);
            if (!PreserveUnreadableFile(path))
            {
                BlockOverwrite(fileName);
            }

            return createDefault();
        }
        catch (Exception ex)
        {
            // 解析失败也要先备份：直接回退默认值后，任意一次保存都会覆盖掉原文件。
            _log.Warn($"配置文件解析失败，已备份原文件：{path}", ex);
            if (!PreserveUnreadableFile(path))
            {
                BlockOverwrite(fileName);
            }

            return createDefault();
        }
    }

    public bool Save<T>(string fileName, T value) where T : class
    {
        if (IsBlocked(fileName))
        {
            _log.Error($"上次配置文件没能备份，已拒绝覆盖：{Path.Combine(ConfigDirectory, fileName)}");
            return false;
        }

        var path = Path.Combine(ConfigDirectory, fileName);
        try
        {
            JsonUtil.SerializeToFile(path, value);
            return true;
        }
        catch (Exception ex)
        {
            _log.Error($"配置文件写入失败：{path}", ex);
            return false;
        }
    }

    private void BlockOverwrite(string fileName)
    {
        lock (_blockGate)
        {
            _blockedFiles.Add(fileName);
        }
    }

    private bool IsBlocked(string fileName)
    {
        lock (_blockGate)
        {
            return _blockedFiles.Contains(fileName);
        }
    }

    private bool PreserveUnreadableFile(string path)
    {
        try
        {
            var backup = Path.Combine(
                ConfigDirectory,
                $"{Path.GetFileNameWithoutExtension(path)}-unreadable-{DateTime.Now:yyyyMMdd-HHmmss}"
                + Path.GetExtension(path));
            File.Move(path, backup, overwrite: true);
            _log.Warn($"已将无法解密的配置文件保留为：{backup}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error($"保留无法解密的配置文件失败，本次不写入以免覆盖：{path}", ex);
            return false;
        }
    }
}
