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

public sealed class ZipSlipException : Exception
{
    public ZipSlipException(string archivePath, string entryName, PathRejection reason)
        : base($"Archive '{archivePath}' contains entry '{entryName}' that would write outside the destination ({reason}).")
    {
        ArchivePath = archivePath;
        EntryName = entryName;
        Reason = reason;
    }

    public string ArchivePath { get; }
    public string EntryName { get; }
    public PathRejection Reason { get; }
}

public static class ArchiveExtractor
{

    public static async Task<ExtractionReport> ExtractAsync(
        string archivePath,
        string destinationRoot,
        ZipSlipPolicy policy = ZipSlipPolicy.Fail,
        IProgress<ArchiveEntryProgress>? progress = null,
        CancellationToken ct = default)
    {
        var root = LongPath.Full(destinationRoot);
        DurableFile.EnsureDirectory(root);

        var rejected = new List<RejectedEntry>();
        var ancestorCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = 0;
        var directories = 0;
        long bytes = 0;

        await using var stream = DurableFile.OpenRead(archivePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, DurableFile.Utf8NoBom);

        var totalBytes = archive.Entries.Sum(e => e.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(DurableFile.CopyBufferSize);

        try
        {
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var isDirectory = entry.Name.Length == 0;

                if (!PathSafety.TryResolve(root, entry.FullName, out var target, out _, out var reason, ancestorCache))
                {
                    if (policy == ZipSlipPolicy.Fail) throw new ZipSlipException(archivePath, entry.FullName, reason);
                    rejected.Add(new RejectedEntry(entry.FullName, reason));
                    continue;
                }

                if (isDirectory)
                {
                    DurableFile.EnsureDirectory(target);
                    directories++;
                    continue;
                }

                DurableFile.EnsureDirectory(Path.GetDirectoryName(target));

                await using (var source = entry.Open())
                await using (var output = DurableFile.CreateWrite(target))
                {
                    int read;
                    while ((read = await source
                               .ReadAsync(buffer.AsMemory(0, DurableFile.CopyBufferSize), ct)
                               .ConfigureAwait(false)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        bytes += read;
                    }

                    output.Flush(flushToDisk: true);
                }

                files++;
                progress?.Report(new ArchiveEntryProgress(entry.FullName, entry.Length, bytes, totalBytes));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new ExtractionReport
        {
            ArchivePath = archivePath,
            FilesWritten = files,
            DirectoriesCreated = directories,
            BytesWritten = bytes,
            Rejected = rejected,
        };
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
