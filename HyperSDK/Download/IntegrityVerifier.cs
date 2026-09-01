using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using HyperSDK.Models;

namespace HyperSDK.Download;

/// <summary>计算文件哈希并按照远程清单校验安装内容。</summary>
public interface IIntegrityVerifier
{

    /// <summary>计算文件 MD5；文件不可读时返回 <see langword="null"/>。</summary>
    Task<string?> ComputeMd5Async(string fullPath, CancellationToken ct = default);

    /// <summary>校验文件大小和可选 MD5。</summary>
    Task<bool> MatchesAsync(string fullPath, long expectedSize, string? expectedMd5, CancellationToken ct = default);

    /// <summary>并行校验安装清单并生成修复计划。</summary>
    Task<VerificationReport> VerifyInstallAsync(
        string installRoot,
        IReadOnlyList<ManifestEntry> entries,
        IProgress<DownloadState>? progress = null,
        CancellationToken ct = default);
}

public sealed class IntegrityVerifier : IIntegrityVerifier
{

    public const int ReadBlockBytes = 16 * 1024;

    private readonly int _maxParallelism;

    public IntegrityVerifier(int maxParallelism = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelism, 1);
        _maxParallelism = Math.Min(maxParallelism, Environment.ProcessorCount);
    }

    public static string ToHex(ReadOnlySpan<byte> digest) => Convert.ToHexStringLower(digest);

    public static async Task<string> ComputeMd5Async(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBlockBytes);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, ReadBlockBytes), ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }

            Span<byte> digest = stackalloc byte[16];
            hash.GetHashAndReset(digest);
            return ToHex(digest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<string?> ComputeMd5Async(string fullPath, CancellationToken ct = default)
    {
        try
        {
            await using var stream = OpenForHashing(fullPath);
            return await ComputeMd5Async(stream, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<bool> MatchesAsync(string fullPath, long expectedSize, string? expectedMd5, CancellationToken ct = default)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists) return false;
        if (expectedSize >= 0 && info.Length != expectedSize) return false;
        if (string.IsNullOrEmpty(expectedMd5)) return true;

        var actual = await ComputeMd5Async(fullPath, ct).ConfigureAwait(false);
        return actual is not null && string.Equals(actual, expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<VerificationReport> VerifyInstallAsync(
        string installRoot,
        IReadOnlyList<ManifestEntry> entries,
        IProgress<DownloadState>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        ArgumentNullException.ThrowIfNull(entries);

        var root = Path.GetFullPath(installRoot);
        var started = Stopwatch.GetTimestamp();
        var repairs = new FileRepair?[entries.Count];
        long bytesHashed = 0;

        await using var pump = new ProgressPump(
            progress,
            DownloadPhase.GameCompleteCheck,
            from: 0,
            to: entries.Count,
            initialValue: 0,
            initialBytes: 0,
            new DownloadEngineOptions());

        var indices = Enumerable.Range(0, entries.Count);
        await Parallel.ForEachAsync(
            indices,
            new ParallelOptions { MaxDegreeOfParallelism = _maxParallelism, CancellationToken = ct },
            async (index, token) =>
            {
                var (repair, hashed) = await InspectAsync(root, entries[index], token).ConfigureAwait(false);
                repairs[index] = repair;

                Interlocked.Add(ref bytesHashed, hashed);
                pump.Advance(valueDelta: 1, byteDelta: hashed);
            }).ConfigureAwait(false);

        pump.Publish();

        var needed = new List<FileRepair>();
        foreach (var repair in repairs)
        {
            if (repair is not null) needed.Add(repair);
        }

        return new VerificationReport
        {
            FilesChecked = entries.Count,
            BytesHashed = Interlocked.Read(ref bytesHashed),
            Elapsed = Stopwatch.GetElapsedTime(started),
            Repairs = needed,
        };
    }

    private static async Task<(FileRepair? Repair, long Hashed)> InspectAsync(string root, ManifestEntry entry, CancellationToken ct)
    {
        string full;
        try
        {
            full = PathSafety.ResolveUnderRoot(root, entry.Path);
        }
        catch (UnsafeManifestPathException ex)
        {
            return (Unreadable(entry, 0, ex.Message), 0);
        }

        var info = new FileInfo(full);
        if (!info.Exists)
        {
            return (new FileRepair
            {
                RelativePath = entry.Path,
                Reason = RepairReason.Missing,
                ExpectedSize = entry.Size,
                ExpectedMd5 = entry.Md5,
            }, 0);
        }

        if (info.Length != entry.Size)
        {
            return (new FileRepair
            {
                RelativePath = entry.Path,
                Reason = RepairReason.SizeMismatch,
                ExpectedSize = entry.Size,
                ActualSize = info.Length,
                ExpectedMd5 = entry.Md5,
            }, 0);
        }

        if (string.IsNullOrEmpty(entry.Md5)) return (null, 0);

        string actual;
        try
        {
            await using var stream = OpenForHashing(full);
            actual = await ComputeMd5Async(stream, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            return (Unreadable(entry, info.Length, ex.Message), 0);
        }
        catch (UnauthorizedAccessException ex)
        {
            return (Unreadable(entry, info.Length, ex.Message), 0);
        }

        if (string.Equals(actual, entry.Md5, StringComparison.OrdinalIgnoreCase)) return (null, info.Length);

        return (new FileRepair
        {
            RelativePath = entry.Path,
            Reason = RepairReason.HashMismatch,
            ExpectedSize = entry.Size,
            ActualSize = info.Length,
            ExpectedMd5 = entry.Md5,
            ActualMd5 = actual,
        }, info.Length);
    }

    private static FileRepair Unreadable(ManifestEntry entry, long actualSize, string message) => new()
    {
        RelativePath = entry.Path,
        Reason = RepairReason.Unreadable,
        ExpectedSize = entry.Size,
        ActualSize = actualSize,
        ExpectedMd5 = entry.Md5,
        Message = message,
    };

    private static FileStream OpenForHashing(string fullPath) => new(fullPath, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.Read,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        BufferSize = 0,
    });
}
