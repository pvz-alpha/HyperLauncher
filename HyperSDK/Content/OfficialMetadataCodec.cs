using System.Buffers.Binary;
using HyperSDK.Install;

namespace HyperSDK.Content.Official;

internal static class OfficialMetadataCodec
{
    // Games.exe 1.6.0 的 0x140073EF0 使用附带原始长度的 XXTEA，外层为 Base64。
    private const uint Delta = 0x9E3779B9;
    private static ReadOnlySpan<uint> Key => [0x34382642, 0x36404344, 0, 0];

    internal static string Encode(string value)
    {
        var bytes = DurableFile.Utf8NoBom.GetBytes(value);
        var words = new uint[(bytes.Length + 3) / 4 + 1];
        for (var i = 0; i < bytes.Length; i++)
            words[i / 4] |= (uint)bytes[i] << (8 * (i % 4));
        words[^1] = (uint)bytes.Length;
        uint sum = 0;
        var tail = words[^1];
        for (var round = 6 + 52 / words.Length; round > 0; round--)
        {
            sum = unchecked(sum + Delta);
            for (var i = 0; i < words.Length; i++)
            {
                var next = words[(i + 1) % words.Length];
                tail = words[i] = unchecked(words[i] + Mix(sum, tail, next, i));
            }
        }
        var buffer = new byte[words.Length * 4];
        for (var i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(i * 4), words[i]);
        return Convert.ToBase64String(buffer);
    }

    internal static string? Decode(string encoded)
    {
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.Length < 8 || bytes.Length % 4 != 0) return null;
        var words = new uint[bytes.Length / 4];
        for (var i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));
        var head = words[0];
        for (var sum = unchecked((uint)(6 + 52 / words.Length) * Delta); sum != 0; sum = unchecked(sum - Delta))
        {
            for (var i = words.Length - 1; i >= 0; i--)
            {
                var previous = words[i == 0 ? words.Length - 1 : i - 1];
                head = words[i] = unchecked(words[i] - Mix(sum, previous, head, i));
            }
        }
        var length = words[^1];
        if (length < bytes.Length - 7 || length > bytes.Length - 4) return null;
        for (var i = 0; i < words.Length - 1; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        return DurableFile.Utf8NoBom.GetString(bytes.AsSpan(0, (int)length));
    }

    private static uint Mix(uint sum, uint previous, uint next, int index) => unchecked(
        ((previous >> 5 ^ next << 2) + (next >> 3 ^ previous << 4)) ^
        ((sum ^ next) + (Key[(index & 3) ^ (int)((sum >> 2) & 3)] ^ previous)));
}
