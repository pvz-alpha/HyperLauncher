using System.IO.Enumeration;
using HyperSDK.Install;

namespace HyperSDK.Games;

public static class DirectorySize
{

    private const int CancellationCheckInterval = 4096;

    public static Task<long> MeasureAsync(string directory, CancellationToken cancellationToken = default) =>
        Task.Run(() => Measure(directory, cancellationToken), cancellationToken);

    public static long Measure(string directory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = LongPath.Io(directory);
        if (!Directory.Exists(path)) return 0;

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
            var lengths = new FileSystemEnumerable<long>(path, static (ref entry) => entry.Length, options)
            {
                ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            };
            foreach (var length in lengths)
            {
                total += length;

                if (++counted % CancellationCheckInterval == 0)
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return total;
    }
}
