namespace HyperSDK.Install;

public sealed record PatchDescriptor
{

    public required string RelativePath { get; init; }

    public required string BasePath { get; init; }

    public required string PatchPath { get; init; }

    public string? BaseMd5 { get; init; }

    public long BaseSize { get; init; }

    public string? TargetMd5 { get; init; }

    public long TargetSize { get; init; }

    public long PatchSize { get; init; }

    public int DiffType { get; init; }
}

public readonly record struct PatchResult(bool Applied, string? Reason)
{
    public static PatchResult Success => new(true, null);

    public static PatchResult Rejected(string reason) => new(false, reason);
}

public interface IPatchApplier
{

    string Name { get; }

    bool CanApply(PatchDescriptor descriptor);

    Task<PatchResult> ApplyAsync(
        PatchDescriptor descriptor, string outputPath, IProgress<long>? bytesDelta, CancellationToken ct);
}

public enum PatchFormat
{
    Unknown,

    HDiff,

    HDiffSingleCompressed,

    BsDiff,

    HDiffDirectory,
}

public static class PatchFormats
{
    private static readonly (string Magic, PatchFormat Format)[] Signatures =
    [
        ("HDIFFSF20", PatchFormat.HDiffSingleCompressed),
        ("HDIFF19", PatchFormat.HDiff),
        ("HDIFF13", PatchFormat.HDiff),
        ("HDIFFSD", PatchFormat.HDiffDirectory),
        ("BSDIFF40", PatchFormat.BsDiff),
        ("BSDIFF43", PatchFormat.BsDiff),
    ];

    private const int ProbeLength = 16;

    public static PatchFormat Detect(string path)
    {
        try
        {
            using var stream = new FileStream(
                LongPath.Io(path), FileMode.Open, FileAccess.Read, FileShare.Read, ProbeLength, FileOptions.None);

            Span<byte> head = stackalloc byte[ProbeLength];
            var read = stream.ReadAtLeast(head, ProbeLength, throwOnEndOfStream: false);
            return Detect(head[..read]);
        }
        catch (IOException) { return PatchFormat.Unknown; }
        catch (UnauthorizedAccessException) { return PatchFormat.Unknown; }
    }

    public static PatchFormat Detect(ReadOnlySpan<byte> head)
    {
        foreach (var (magic, format) in Signatures)
        {
            if (head.Length < magic.Length) continue;

            var match = true;
            for (var i = 0; i < magic.Length && match; i++) match = head[i] == (byte)magic[i];
            if (match) return format;
        }

        return PatchFormat.Unknown;
    }
}
