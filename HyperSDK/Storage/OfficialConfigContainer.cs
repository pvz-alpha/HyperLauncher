namespace HyperSDK.Storage;

public sealed record OfficialConfigContainerInfo
{
    public required string ConfigPath { get; init; }
    public required string SidecarPath { get; init; }

    public required uint MetaVersion { get; init; }

    public required uint Sequence { get; init; }

    public required ReadOnlyMemory<byte> InitialisationVector { get; init; }

    public required int PayloadLength { get; init; }

    public required uint ExpectedCrc32 { get; init; }

    public required uint ActualCrc32 { get; init; }

    public bool IsIntact => ExpectedCrc32 == ActualCrc32;
}

public static class OfficialConfigContainer
{

    public const int PageSize = 4096;

    public const int PayloadOffset = 4;

    private const int MetaInfoSize = 0x28;

    private const int IvOffset = 0x0C;
    private const int IvLength = 16;
    private const int ActualSizeOffset = 0x1C;

    public const string RelativeConfigPath = @"Cache\Config\Config";
    public const string RelativeSidecarPath = @"Cache\Config\Config.crc";

    public static OfficialConfigContainerInfo? TryRead(string launcherRoot)
    {
        if (string.IsNullOrWhiteSpace(launcherRoot)) return null;

        var configPath = Path.Combine(launcherRoot, RelativeConfigPath);
        var sidecarPath = Path.Combine(launcherRoot, RelativeSidecarPath);

        var config = TryReadPage(configPath);
        var sidecar = TryReadPage(sidecarPath);
        if (config is null || sidecar is null) return null;
        if (config.Length < PayloadOffset || sidecar.Length < MetaInfoSize) return null;

        var declaredLength = ReadUInt32(sidecar, ActualSizeOffset);
        var framedLength = ReadUInt32(config, 0);

        if (declaredLength != framedLength) return null;
        if (declaredLength > config.Length - PayloadOffset) return null;

        var payload = config.AsSpan(PayloadOffset, (int)declaredLength);

        return new OfficialConfigContainerInfo
        {
            ConfigPath = configPath,
            SidecarPath = sidecarPath,
            MetaVersion = ReadUInt32(sidecar, 0x04),
            Sequence = ReadUInt32(sidecar, 0x08),
            InitialisationVector = sidecar.AsMemory(IvOffset, IvLength),
            PayloadLength = (int)declaredLength,
            ExpectedCrc32 = ReadUInt32(sidecar, 0x00),
            ActualCrc32 = Crc32(payload),
        };
    }

    private static byte[]? TryReadPage(string path)
    {
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: PageSize, FileOptions.SequentialScan);

            if (stream.Length is 0 or > PageSize) return null;

            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException
                     or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data) crc = (crc >> 8) ^ Crc32Table[(byte)(crc ^ b)];
        return crc ^ 0xFFFF_FFFFu;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (var i = 0u; i < 256u; i++)
        {
            var entry = i;
            for (var bit = 0; bit < 8; bit++)
                entry = (entry & 1) != 0 ? 0xEDB8_8320u ^ (entry >> 1) : entry >> 1;
            table[i] = entry;
        }
        return table;
    }
}
