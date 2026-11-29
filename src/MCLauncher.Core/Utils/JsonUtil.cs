using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCLauncher.Core.Utils;

// 生态里的 JSON 带注释、尾随逗号、大小写不一致甚至 NaN，这里统一放宽。
public static class JsonUtil
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // Forge 和光影配置真的会写出 NaN/Infinity，不认这些字面量整个文件就废了。
        NumberHandling = JsonNumberHandling.AllowReadingFromString
            | JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // 写回时去掉命名浮点字面量：读得进来不代表要写回去，别把 NaN 传给别的解析器。
    private static readonly JsonSerializerOptions WriteOptions = new(Options)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private static readonly JsonSerializerOptions CompactWriteOptions = new(Options)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    // 同一路径写入串行化，并发 Save 抢同一个临时文件会互相失败。
    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static T? DeserializeFromFile<T>(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        return Deserialize<T>(text);
    }

    public static string Serialize<T>(T value, bool indented = true) =>
        JsonSerializer.Serialize(value, indented ? WriteOptions : CompactWriteOptions);

    public static void SerializeToFile<T>(string path, T value)
    {
        var fullPath = Path.GetFullPath(path);
        var gate = PathLocks.GetOrAdd(fullPath, static _ => new object());

        lock (gate)
        {
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(temp, Serialize(value), new UTF8Encoding(false));

                if (File.Exists(fullPath))
                {
                    try
                    {
                        File.Replace(temp, fullPath, null, ignoreMetadataErrors: true);
                    }
                    catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
                    {
                        // 有些文件系统不支持 Replace，退回覆盖式 Move。
                        File.Move(temp, fullPath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(temp, fullPath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
