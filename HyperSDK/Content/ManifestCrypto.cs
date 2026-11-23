using System.Security.Cryptography;
using System.Text.Json;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Content;

public static class ManifestCrypto
{

    public const string KeyHex = "c0f30e1ce763bbc21cc355a34303ac50399444bff68c4a22af398c0a166ee143";

    public const string IvHex = "33467861192750649501937264608400";

    public const int MaxManifestBytes = 64 * 1024 * 1024;

    private static readonly byte[] Key = Convert.FromHexString(KeyHex);
    private static readonly byte[] Iv = Convert.FromHexString(IvHex);

    public static string Md5Hex(ReadOnlySpan<byte> payload)
    {
        Span<byte> digest = stackalloc byte[MD5.HashSizeInBytes];
        MD5.HashData(payload, digest);
        return Convert.ToHexStringLower(digest);
    }

    public static bool Md5Matches(ReadOnlySpan<byte> payload, string? expected) =>
        string.IsNullOrWhiteSpace(expected) ||
        string.Equals(Md5Hex(payload), expected.Trim(), StringComparison.OrdinalIgnoreCase);

    public static byte[]? TryDecrypt(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length == 0 || ciphertext.Length % 16 != 0) return null;

        try
        {
            using var aes = Aes.Create();
            aes.Key = Key;
            return aes.DecryptCbc(ciphertext, Iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    internal static byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        return aes.EncryptCbc(plaintext, Iv, PaddingMode.PKCS7);
    }

    public static ReadOnlyMemory<byte> Decode(ReadOnlyMemory<byte> payload)
    {
        var decrypted = TryDecrypt(payload.Span);
        if (decrypted is not null && LooksLikeJson(decrypted)) return decrypted;
        return payload;
    }

    public static GameManifest ReadManifest(ReadOnlyMemory<byte> payload)
    {
        var plain = Decode(payload);
        return IsNdjson(plain.Span) ? ParseNdjson(plain.Span) : ManifestParser.Parse(plain.Span);
    }

    public static GameManifest? TryReadManifest(ReadOnlyMemory<byte> payload)
    {
        try
        {
            return ReadManifest(payload);
        }
        catch (ManifestFormatException)
        {
            return null;
        }
    }

    public static GameManifest ParseNdjson(ReadOnlySpan<byte> utf8)
    {
        var entries = new List<ManifestEntry>();
        var rest = utf8;

        while (!rest.IsEmpty)
        {
            var newline = rest.IndexOf((byte)'\n');
            var line = newline < 0 ? rest : rest[..newline];
            rest = newline < 0 ? default : rest[(newline + 1)..];

            line = Trim(line);
            if (line.IsEmpty) continue;

            try
            {
                var entry = JsonSerializer.Deserialize(line, GameContentJsonContext.Default.ManifestEntry);
                if (entry is not null) entries.Add(entry);
            }
            catch (JsonException ex)
            {
                throw new ManifestFormatException(
                    $"Manifest line {entries.Count + 1} is not a JSON object.", ex);
            }
        }

        return ManifestParser.FromWire(new VerifyManifest { Move = entries });
    }

    private static bool IsNdjson(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName) return false;

            return !reader.ValueTextEquals("move"u8) && !reader.ValueTextEquals("patch"u8);
        }
        catch (JsonException)
        {

            return true;
        }
    }

    private static bool LooksLikeJson(ReadOnlySpan<byte> payload)
    {

        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
        {
            payload = payload[3..];
        }

        payload = Trim(payload);
        return !payload.IsEmpty && (payload[0] == (byte)'{' || payload[0] == (byte)'[');
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length;
        while (start < end && IsSpace(span[start])) start++;
        while (end > start && IsSpace(span[end - 1])) end--;
        return span[start..end];
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0;
}
