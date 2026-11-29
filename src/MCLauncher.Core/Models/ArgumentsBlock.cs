using System.Text.Json;
using System.Text.Json.Serialization;
using MCLauncher.Core.Models;

namespace MCLauncher.Core.Models;

// 1.13 起 arguments 是结构化对象，更早的版本是一行 minecraftArguments，两种都要吃。
public sealed class ArgumentsBlock
{
    private List<ArgumentEntry> _game = new();
    private List<ArgumentEntry> _jvm = new();

    // setter 里兜 null：JSON 写 "game": null 时默认值挡不住，反序列化后下游 .Count 会炸。
    [JsonPropertyName("game")]
    public List<ArgumentEntry> Game
    {
        get => _game;
        set => _game = value ?? new();
    }

    [JsonPropertyName("jvm")]
    public List<ArgumentEntry> Jvm
    {
        get => _jvm;
        set => _jvm = value ?? new();
    }
}

[JsonConverter(typeof(ArgumentEntryJsonConverter))]
public sealed class ArgumentEntry
{
    public List<CompatibilityRule>? Rules { get; set; }

    public List<string> Values { get; set; } = new();

    [JsonIgnore]
    public bool IsRuleBased => Rules is { Count: > 0 };

    public bool Applies(IReadOnlyDictionary<string, bool>? features = null) =>
        !IsRuleBased || RuleEvaluator.AppliesToCurrentEnvironment(Rules, features);

    public override string ToString() => string.Join(" ", Values);
}

public sealed class ArgumentEntryJsonConverter : JsonConverter<ArgumentEntry>
{
    public override ArgumentEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return new ArgumentEntry { Values = { reader.GetString() ?? string.Empty } };

            case JsonTokenType.StartObject:
                return ReadObject(ref reader, options);

            default:
                throw new JsonException($"参数条目格式非法：{reader.TokenType}");
        }
    }

    public override void Write(Utf8JsonWriter writer, ArgumentEntry value, JsonSerializerOptions options)
    {
        if (!value.IsRuleBased && value.Values.Count <= 1)
        {
            writer.WriteStringValue(value.Values.Count == 0 ? string.Empty : value.Values[0]);
            return;
        }

        writer.WriteStartObject();

        if (value.IsRuleBased)
        {
            writer.WritePropertyName("rules");
            JsonSerializer.Serialize(writer, value.Rules, options);
        }

        writer.WritePropertyName("value");
        if (value.Values.Count == 1)
        {
            writer.WriteStringValue(value.Values[0]);
        }
        else
        {
            writer.WriteStartArray();
            foreach (var item in value.Values)
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static ArgumentEntry ReadObject(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        var entry = new ArgumentEntry();

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            var property = reader.GetString();
            reader.Read();

            switch (property)
            {
                case "rules":
                    entry.Rules = JsonSerializer.Deserialize<List<CompatibilityRule>>(ref reader, options);
                    break;

                case "value":
                    ReadValue(ref reader, entry);
                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        return entry;
    }

    private static void ReadValue(ref Utf8JsonReader reader, ArgumentEntry entry)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                entry.Values.Add(reader.GetString() ?? string.Empty);
                break;

            case JsonTokenType.StartArray:
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        entry.Values.Add(reader.GetString() ?? string.Empty);
                    }
                }

                break;
        }
    }
}
