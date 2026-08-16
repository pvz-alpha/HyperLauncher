using System.Reflection;
using System.Text.Json;

namespace HyperSDK.Localization;

internal static class EmbeddedCatalogue
{
    private const string Prefix = "HyperSDK.i18n.";

    private static readonly Assembly Owner = typeof(EmbeddedCatalogue).Assembly;

    internal static Dictionary<string, string>? TryLoad(string tag)
    {
        using var stream = Owner.GetManifestResourceStream(Prefix + tag + ".json");
        if (stream is null)
        {
            return null;
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Parse(bytes);
    }

    private static Dictionary<string, string> Parse(ReadOnlySpan<byte> utf8)
    {
        var map = new Dictionary<string, string>(640, StringComparer.Ordinal);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return map;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var key = reader.GetString()!;
            if (!reader.Read())
            {
                break;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                map[key] = reader.GetString()!;
            }
            else
            {
                reader.Skip();
            }
        }

        return map;
    }
}
