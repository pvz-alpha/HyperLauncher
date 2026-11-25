using System.Text;
using HyperSDK.Install;

namespace HyperSDK.Download;

public sealed record PartialFileState
{

    public int Version { get; init; } = ResumeStore.FormatVersion;

    public string Url { get; init; } = "";

    public long Size { get; init; }

    public bool IsSizeKnown { get; init; } = true;

    public string? Md5 { get; init; }

    public string? Validator { get; init; }

    public bool CleanStop { get; init; }

    public bool Matches(DownloadItem item)
    {
        var sameHash = string.Equals(Md5, item.Md5, StringComparison.OrdinalIgnoreCase);
        // 更新签名可能改变地址；长度和摘要同时已知且一致时仍是同一份分卷。
        var sameResource = string.Equals(Url, item.Url.AbsoluteUri, StringComparison.Ordinal) ||
            IsSizeKnown && Md5 is { Length: 32 } && sameHash;
        return Version == ResumeStore.FormatVersion &&
            IsSizeKnown == item.IsSizeKnown && (!item.IsSizeKnown || Size == item.Size) &&
            sameResource && (item.Md5 is null || Md5 is null || sameHash);
    }
}

public static class ResumeStore
{

    public const int FormatVersion = 1;

    internal static async Task WritePartialStateAsync(
        string destinationFullPath, PartialFileState state, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(state.Version);
        writer.Write(state.Url);
        writer.Write(state.Size);
        writer.Write(state.IsSizeKnown);
        writer.Write(state.Md5 ?? "");
        writer.Write(state.Validator ?? "");
        writer.Write(state.CleanStop);
        await DurableFile.WriteAllBytesAtomicAsync(PathSafety.StatePathFor(destinationFullPath),
            bytes.GetBuffer().AsMemory(0, (int)bytes.Length), ct).ConfigureAwait(false);
    }

    internal static PartialFileState? TryReadPartialState(string destinationFullPath)
    {
        var path = PathSafety.StatePathFor(destinationFullPath);
        try
        {
            if (DurableFile.LengthOf(path) is <= 0 or > 64 * 1024) return null;
            using var reader = new BinaryReader(DurableFile.OpenRead(path));
            if (reader.ReadInt32() != FormatVersion) return null;
            return new PartialFileState
            {
                Url = reader.ReadString(),
                Size = reader.ReadInt64(),
                IsSizeKnown = reader.ReadBoolean(),
                Md5 = reader.ReadString() is { Length: > 0 } md5 ? md5 : null,
                Validator = reader.ReadString() is { Length: > 0 } validator ? validator : null,
                CleanStop = reader.ReadBoolean(),
            };
        }
        catch (FormatException)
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

    internal static void DeletePartialArtefacts(string destinationFullPath, bool deletePayload)
    {
        TryDelete(PathSafety.StatePathFor(destinationFullPath));
        if (deletePayload) TryDelete(PathSafety.PartPathFor(destinationFullPath));
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static int ClearStagingArtefacts(string installRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        var root = Path.GetFullPath(installRoot);
        if (!Directory.Exists(root)) return 0;

        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!path.EndsWith(PathSafety.PartExtension, StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(PathSafety.StateExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryDelete(path);
            removed++;
        }

        return removed;
    }

    internal static string Describe(PartialFileState state) =>
        new StringBuilder()
            .Append('v').Append(state.Version)
            .Append(" size=").Append(state.Size)
            .Append(" clean=").Append(state.CleanStop)
            .Append(" validator=").Append(state.Validator ?? "(none)")
            .ToString();
}
