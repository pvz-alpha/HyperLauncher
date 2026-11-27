using System.Buffers;
using System.IO.Compression;

namespace HyperSDK.Install;

public enum ZipSlipPolicy
{

    Fail,

    Skip,
}

public sealed record RejectedEntry(string EntryName, PathRejection Reason);

public sealed record ExtractionReport
{
    public required string ArchivePath { get; init; }
    public int FilesWritten { get; init; }
    public int DirectoriesCreated { get; init; }
    public long BytesWritten { get; init; }
    public IReadOnlyList<RejectedEntry> Rejected { get; init; } = [];
}

public sealed class ZipSlipException(string archivePath, string entryName, PathRejection reason)
    : Exception($"Archive '{archivePath}' contains entry '{entryName}' that would write outside the destination ({reason}).")
{
    public string ArchivePath { get; } = archivePath;
    public string EntryName { get; } = entryName;
    public PathRejection Reason { get; } = reason;
}

public static class ArchiveExtractor
{

    public static async Task<ExtractionReport> ExtractAsync(
        IReadOnlyList<string> volumePaths,
        string destinationRoot,
        ZipSlipPolicy policy = ZipSlipPolicy.Fail,
        IProgress<ArchiveEntryProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await ExtractCoreAsync(volumePaths, destinationRoot, policy, progress, null, ct)
            .ConfigureAwait(false);
    }

    internal static async Task<ExtractionReport> ExtractWithPasswordAsync(
        IReadOnlyList<string> volumePaths,
        string password,
        string destinationRoot,
        ZipSlipPolicy policy = ZipSlipPolicy.Fail,
        IProgress<ArchiveEntryProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        return await ExtractCoreAsync(volumePaths, destinationRoot, policy, progress, password, ct)
            .ConfigureAwait(false);
    }

    internal static Task<ExtractionReport> ExtractOfficialAsync(
        IReadOnlyList<string> volumes, string? password, string destination,
        IProgress<ArchiveEntryProgress>? progress, CancellationToken ct) =>
        ExtractCoreAsync(volumes, destination, ZipSlipPolicy.Fail, progress, password, ct, official: true);

    private static async Task<ExtractionReport> ExtractCoreAsync(
        IReadOnlyList<string> volumePaths,
        string destinationRoot,
        ZipSlipPolicy policy,
        IProgress<ArchiveEntryProgress>? progress,
        string? password,
        CancellationToken ct,
        bool official = false)
    {
        ArgumentNullException.ThrowIfNull(volumePaths);
        if (volumePaths.Count == 0)
            throw new ArgumentException("At least one archive volume is required.", nameof(volumePaths));

        var root = LongPath.Full(destinationRoot);
        DurableFile.EnsureDirectory(root);

        await using var stream = new MultiVolumeReadStream(volumePaths);
        using var archive = await ZipArchive.CreateAsync(
            stream, ZipArchiveMode.Read, leaveOpen: true, DurableFile.Utf8NoBom, ct).ConfigureAwait(false);
        var rejected = new List<RejectedEntry>();
        var ancestorCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = archive.Entries.Sum(static entry => entry.Length);
        var files = 0;
        var directories = 0;
        long bytes = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(DurableFile.CopyBufferSize);

        try
        {
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var entryName = entry.FullName;
                var isDirectory = entry.Name.Length == 0;

                if (!PathSafety.TryResolve(root, entryName, out var target, out _, out var reason, ancestorCache))
                {
                    if (policy == ZipSlipPolicy.Fail)
                        throw new ZipSlipException(volumePaths[0], entryName, reason);
                    rejected.Add(new RejectedEntry(entryName, reason));
                    continue;
                }

                if (isDirectory)
                {
                    DurableFile.EnsureDirectory(target);
                    directories++;
                    continue;
                }

                DurableFile.EnsureDirectory(Path.GetDirectoryName(target));
                var temporary = official ? target : target + ".extracting-" + Guid.NewGuid().ToString("N");
                try
                {
                    var source = password is null
                        ? await entry.OpenAsync(ct).ConfigureAwait(false)
                        : await entry.OpenAsync(password.AsSpan(), ct).ConfigureAwait(false);

                    await using (source)
                    await using (var output = DurableFile.CreateWrite(temporary))
                    {
                        int read;
                        while ((read = await source.ReadAsync(
                                   buffer.AsMemory(0, DurableFile.CopyBufferSize), ct).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            bytes += read;
                            if (official)
                                progress?.Report(new ArchiveEntryProgress(entryName, entry.Length, bytes, totalBytes));
                        }

                        if (!official) output.Flush(flushToDisk: true);
                    }

                    if (!official) File.Move(LongPath.Io(temporary), LongPath.Io(target), overwrite: true);
                }
                catch
                {
                    DurableFile.TryDelete(temporary);
                    throw;
                }

                files++;
                progress?.Report(new ArchiveEntryProgress(entryName, entry.Length, bytes, totalBytes));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new ExtractionReport
        {
            ArchivePath = volumePaths[0],
            FilesWritten = files,
            DirectoriesCreated = directories,
            BytesWritten = bytes,
            Rejected = rejected,
        };
    }

    public static long UncompressedSize(IReadOnlyList<string> volumePaths)
    {
        ArgumentNullException.ThrowIfNull(volumePaths);
        if (volumePaths.Count == 0) return 0;

        using var stream = new MultiVolumeReadStream(volumePaths);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, DurableFile.Utf8NoBom);
        return archive.Entries.Sum(static entry => entry.Length);
    }

    public static Task<ExtractionReport> ExtractAsync(
        string archivePath,
        string destinationRoot,
        ZipSlipPolicy policy = ZipSlipPolicy.Fail,
        IProgress<ArchiveEntryProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        return ExtractAsync([archivePath], destinationRoot, policy, progress, ct);
    }

    public static IReadOnlyList<string> ListFiles(string archivePath)
    {
        using var stream = new FileStream(
            LongPath.Io(archivePath), FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, DurableFile.Utf8NoBom);

        return [.. archive.Entries.Where(e => e.Name.Length > 0).Select(e => e.FullName)];
    }
}

public readonly record struct ArchiveEntryProgress(
    string EntryName, long EntrySize, long BytesWritten, long TotalBytes);
