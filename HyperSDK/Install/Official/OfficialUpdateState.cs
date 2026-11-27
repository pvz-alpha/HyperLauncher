using HyperSDK.Content.Official;

namespace HyperSDK.Install;

internal enum OfficialUpdateStep { Patch = 1, Verification = 2 }

internal enum OfficialUpdateStatus { Started = 1, Finished = 2 }

internal sealed class OfficialUpdateState(string root, string cacheId, string? targetVersion = null)
{
    internal const string FileName = "update_state.data";
    private const string VersionPrefix = "dest_version=";
    internal readonly record struct Entry(string TargetVersion, OfficialUpdateStep Step, OfficialUpdateStatus Status);

    private string Location => OfficialStaging.ResolveDirectory(root, cacheId, FileName) ??
        throw new InstallException("The official update state location is unavailable.");

    internal async Task<Entry?> ReadAsync(CancellationToken ct)
    {
        var location = Location;
        if (!OfficialStaging.IsPlain(location, 0) || DurableFile.LengthOf(location) is <= 0 or > 4096) return null;
        try
        {
            var encoded = await File.ReadAllTextAsync(LongPath.Io(location), ct).ConfigureAwait(false);
            return OfficialMetadataCodec.Decode(encoded)?.Split(';') switch
            {
                [var uuid, var version, var step, var status] when
                    uuid == "uuid=" + cacheId && version.StartsWith(VersionPrefix, StringComparison.Ordinal) &&
                    version.Length > VersionPrefix.Length &&
                    (targetVersion is null || version.AsSpan(VersionPrefix.Length).SequenceEqual(targetVersion)) &&
                    step is "step=1" or "step=2" && status is "state=1" or "state=2" =>
                    new Entry(version[VersionPrefix.Length..],
                        (OfficialUpdateStep)(step[^1] - '0'), (OfficialUpdateStatus)(status[^1] - '0')),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    internal async Task WriteAsync(OfficialUpdateStep step, OfficialUpdateStatus status, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetVersion) || targetVersion.Contains(';'))
            throw new InstallException("The official update state requires a target version.");
        var location = Location;
        DurableFile.EnsureDirectory(Path.GetDirectoryName(location));
        var value = FormattableString.Invariant($"uuid={cacheId};{VersionPrefix}{targetVersion};step={(int)step};state={(int)status}");
        await File.WriteAllTextAsync(LongPath.Io(location), OfficialMetadataCodec.Encode(value), DurableFile.Utf8NoBom, ct).ConfigureAwait(false);
    }

    internal bool Clear()
    {
        var path = Location;
        return !DurableFile.Exists(path) || DurableFile.TryDelete(path);
    }
}
