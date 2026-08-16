using HyperSDK.Install;

namespace HyperSDK.Games;

public static class DirectorySize
{

    private const int CancellationCheckInterval = 4096;

    public static Task<long> MeasureAsync(string directory, CancellationToken cancellationToken = default) =>
        Task.Run(() => Measure(directory, cancellationToken), cancellationToken);

    public static long Measure(string directory, CancellationToken cancellationToken = default)
    {
        if (!DurableFile.DirectoryExists(directory)) return 0;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchType = MatchType.Simple,
        };

        long total = 0;
        var counted = 0;

        try
        {
            foreach (var file in new DirectoryInfo(LongPath.Io(directory)).EnumerateFiles("*", options))
            {

                total += file.Length;

                if (++counted % CancellationCheckInterval == 0)
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return total;
    }
}
