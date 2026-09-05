using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using HyperSDK.Install;

namespace HyperSDK.Games;

public sealed record GameConfigIni
{

    public string? Version { get; init; }

    public string? Entry { get; init; }

    public string? EntryMd5 { get; init; }

    public string? AppCode { get; init; }

    public string? Channel { get; init; }

    public string? SubChannel { get; init; }

    public string? Region { get; init; }

    /// <summary>官方按 appcode、channel 和 region 派生的渠道实例 UUID。</summary>
    public string? Uuid { get; init; }
}

public static class GameConfigReader
{
    public const string FileName = "config.ini";

    private const int MaxLength = 256 * 1024;

    private const string Section = "Game";

    private static readonly byte[] Key = Convert.FromHexString(
        "c0f30e1ce763bbc21cc355a34303ac50399444bff68c4a22af398c0a166ee143");

    private static readonly byte[] Iv = Convert.FromHexString("33467861192750649501937264608400");

    public static async Task<GameConfigIni?> TryReadAsync(
        string installRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installRoot)) return null;

        var path = Path.Combine(installRoot, FileName);
        if (!DurableFile.Exists(path)) return null;

        byte[] cipher;
        try
        {
            await using var stream = DurableFile.OpenRead(path);
            if (stream.Length is 0 or > MaxLength) return null;

            cipher = new byte[stream.Length];
            await stream.ReadExactlyAsync(cipher, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }

        return Parse(cipher);
    }

    public static GameConfigIni? Parse(ReadOnlySpan<byte> cipher)
    {

        if (cipher.Length == 0 || cipher.Length % 16 != 0) return null;

        byte[] plain;
        try
        {
            using var aes = Aes.Create();
            aes.Key = Key;
            plain = aes.DecryptCbc(cipher, Iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException) { return null; }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(plain);
        }
        catch (ArgumentException) { return null; }

        return ParseIni(text);
    }

    private static GameConfigIni? ParseIni(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inSection = false;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line[0] is ';' or '#') continue;

            if (line[0] == '[')
            {
                var close = line.IndexOf(']');
                if (close < 0) continue;
                inSection = line.AsSpan(1, close - 1).Trim().Equals(Section, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inSection) continue;

            var equals = line.IndexOf('=');
            if (equals <= 0) continue;

            values[line[..equals].Trim()] = Unquote(line[(equals + 1)..].Trim());
        }

        if (values.Count == 0) return null;

        var appCode = Get(values, "appcode");
        var channel = Get(values, "channel");
        var region = Get(values, "region");

        return new GameConfigIni
        {
            Version = Get(values, "version"),
            Entry = Get(values, "entry"),
            EntryMd5 = Get(values, "entry_md5"),
            AppCode = appCode,
            Channel = channel,
            SubChannel = Get(values, "sub_channel"),
            Region = region,
            Uuid = DeriveUuid(appCode, channel, region),
        };
    }

    /// <summary>计算官方渠道实例 UUID；它不是启动器内部的游戏业务键。</summary>
    public static string? DeriveUuid(string? appCode, string? channel, string? region)
    {
        if (string.IsNullOrEmpty(appCode)) return null;

        var input = (appCode + channel + region).ToLowerInvariant();
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(Encoding.UTF8.GetBytes(input), digest);

        return Convert.ToHexStringLower(digest);
    }

    private static string? Get(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    private static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"') return value;

        var inner = value[1..^1];
        return inner.Contains('\\', StringComparison.Ordinal)
            ? inner.Replace("\\\"", "\"", StringComparison.Ordinal)
                   .Replace("\\\\", "\\", StringComparison.Ordinal)
            : inner;
    }
}
