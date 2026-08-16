using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperSDK.Api;

public sealed class LenientBooleanConverter : JsonConverter<bool?>
{
    public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Null => null,
            JsonTokenType.Number => reader.TryGetInt64(out var n)
                ? n != 0
                : reader.GetDouble() != 0,
            JsonTokenType.String => ParseString(reader.GetString()),
            _ => throw new JsonException($"Cannot read {reader.TokenType} as a boolean."),
        };

    public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteBooleanValue(value.Value);
    }

    private static bool? ParseString(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (bool.TryParse(text, out var parsed)) return parsed;
        if (long.TryParse(text, out var number)) return number != 0;
        throw new JsonException($"Cannot read \"{text}\" as a boolean.");
    }
}
