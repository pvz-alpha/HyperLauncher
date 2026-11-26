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

    internal bool WriteToPatchDirectory { get; init; }
}

public readonly record struct PatchApplied;

public sealed record PatchRejected(string Reason);

public readonly union PatchResult(PatchApplied, PatchRejected)
{
    public bool Applied => this is PatchApplied;
    public string? Reason => this is PatchRejected rejected ? rejected.Reason : null;

    public static PatchResult Success => new PatchApplied();
    public static PatchResult Rejected(string reason) => new PatchRejected(reason);
}

/// <summary>判断并应用单个增量补丁。</summary>
public interface IPatchApplier
{

    /// <summary>获取补丁器实现名称。</summary>
    string Name { get; }

    /// <summary>判断当前实现是否支持指定补丁描述。</summary>
    bool CanApply(PatchDescriptor descriptor);

    /// <summary>应用补丁到隔离输出路径并报告产出字节。</summary>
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

    HDiffWindow,
}

public static class PatchFormats
{
    private static readonly (string Magic, PatchFormat Format)[] Signatures =
    [
        ("HDIFFSF20", PatchFormat.HDiffSingleCompressed),
        ("HDIFFW26", PatchFormat.HDiffWindow),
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
        signature: foreach (var (magic, format) in Signatures)
        {
            if (head.Length < magic.Length) continue;

            for (var i = 0; i < magic.Length; i++)
            {
                if (head[i] != (byte)magic[i])
                    continue signature;
            }

            return format;
        }

        return PatchFormat.Unknown;
    }
}
