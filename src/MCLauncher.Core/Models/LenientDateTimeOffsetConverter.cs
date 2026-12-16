using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCLauncher.Core.Models;

// Fabric 的 profile JSON 出现过解析不出的 releaseTime，直接让整份版本 JSON 反序列化失败。
// 时间字段只是展示用，读不出来就当 null，别把整个 JSON 废掉。
public sealed class LenientDateTimeOffsetConverter : JsonConverter<DateTimeOffset?>
{
    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;

            case JsonTokenType.String:
                var text = reader.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }

                return DateTimeOffset.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsed) ? parsed : null;

            case JsonTokenType.Number:
                if (!reader.TryGetInt64(out var unixSeconds))
                {
                    return null;
                }

                // 毫秒时间戳等越界值只忽略这个时间字段，别让整份 JSON 反序列化失败。
                try
                {
                    return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }

            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value.Value);
        }
    }
}
