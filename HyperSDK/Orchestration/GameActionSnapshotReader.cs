using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

internal sealed class GameActionSnapshotReader(IGameRegistry registry, IGameContentResolver content)
{
    public async Task<GameSnapshot> ReadAsync(string appCode, string? root, CancellationToken ct)
    {
        var installed = registry.Find(appCode);

        var isInstalled = installed is not null;
        var version = installed?.Version;

        var updateStatus = GameUpdateStatus.Unknown;
        var hasStaged = !isInstalled && InstallLocations.HasStagedWork(root);
        DownloadState? sharedProgress = null;
        try
        {
            var interrupted = root is not null && isInstalled &&
                await GameConfigReader.TryReadAsync(root, ct).ConfigureAwait(false) is { Uuid: { } uuid } config &&
                await new OfficialUpdateState(root, uuid).ReadAsync(ct).ConfigureAwait(false) is { } pending &&
                pending.TargetVersion != config.Version;
            if (interrupted)
            {
                updateStatus = GameUpdateStatus.UpdateAvailable;
                hasStaged = true;
            }
            if (isInstalled && !string.IsNullOrWhiteSpace(version))
            {
                var remote = await content.CheckUpdateAsync(appCode, version, ct).ConfigureAwait(false);
                if (!interrupted || remote != GameUpdateStatus.Unknown) updateStatus = remote;
            }
            if (root is not null && DurableFile.DirectoryExists(Path.Combine(root, "launcher_tmp")))
            {
                if (!isInstalled)
                {
                    var latest = await content.GetLatestAsync(appCode, ct).ConfigureAwait(false);
                    if (latest is not null)
                    {
                        sharedProgress = await OfficialStaging.ReadFullInstallProgressAsync(
                            root, latest.OfficialCacheId, latest.Version, latest.Packages, ct).ConfigureAwait(false);
                        hasStaged |= sharedProgress is not null ||
                                     OfficialStaging.HasFullInstallVolumes(root, latest.OfficialCacheId, latest.Packages);
                    }
                }
                else if (updateStatus == GameUpdateStatus.UpdateAvailable)
                {
                    var latest = await content.GetLatestAsync(appCode, ct).ConfigureAwait(false);
                    if (latest?.OfficialPatch is { } patch &&
                        await OfficialStaging.FindCacheIdAsync(root, appCode, patch.SourceVersion, ct)
                            .ConfigureAwait(false) is { } cacheId)
                    {
                        var directory = OfficialStaging.FindDirectory(root, cacheId, "download");
                        var output = OfficialStaging.FindDirectory(root, cacheId, "decompress");
                        var parts = patch.ArchiveParts();
                        sharedProgress = await OfficialSdkTransfer.ReadProgressAsync(directory,
                            OfficialSdkTransfer.VersionId(patch.SourceVersion, patch.TargetVersion), parts, ct)
                            .ConfigureAwait(false);
                        hasStaged |= sharedProgress is not null || parts.Any(part =>
                            OfficialStaging.FindFile(directory, part.FileName, part.Size, complete: true) is not null ||
                            OfficialStaging.FindFile(output, part.FileName, part.Size, complete: true) is not null);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InstallException or UnauthorizedAccessException) { }

        return new GameSnapshot
        {
            InstallRoot = root,
            IsInstalled = isInstalled,
            InstalledVersion = version,
            Registration = installed,
            NeedsRepair = installed?.NeedsRepair ?? false,
            HasStaged = hasStaged,
            SharedProgress = sharedProgress,
            UpdateStatus = updateStatus,
        };
    }
}

internal sealed record GameSnapshot
{
    public string? InstallRoot { get; init; }
    public bool IsInstalled { get; init; }
    public string? InstalledVersion { get; init; }
    public InstalledGame? Registration { get; init; }
    public bool NeedsRepair { get; init; }
    public bool HasStaged { get; init; }
    public DownloadState? SharedProgress { get; init; }
    public GameUpdateStatus UpdateStatus { get; init; }
}
