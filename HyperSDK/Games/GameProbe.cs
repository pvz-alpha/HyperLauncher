using HyperSDK.Install;

namespace HyperSDK.Games;

public enum InstallOrigin
{

    Detected = 0,

    Official = 1,

    Recorded = 2,

    HyperLauncher = 3,
}

public sealed record DetectedInstall
{

    public required string InstallPath { get; init; }

    public required InstallOrigin Origin { get; init; }

    public string? ProductName { get; init; }

    public string? AppCode { get; init; }

    public string? ExecutablePath { get; init; }

    public InstallStateDocument? State { get; init; }

    public GameConfigIni? Config { get; init; }

    // 安装事务中途可能已经替换 config.ini，恢复前仍应使用已提交的版本。
    public string? Version => State?.Pending is not null
        ? State.Version
        : Config?.Version ?? State?.Version;

    public long? RecordedSize { get; init; }

    public string? ChannelId => GameChannelId(Config?.Channel, Config?.SubChannel);

    public static string? GameChannelId(string? channel, string? subChannel) =>
        string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(subChannel)
            ? null
            : $"{channel.Trim()}:{subChannel.Trim()}";
}

public static class GameProbe
{
    private const string DataDirectorySuffix = "_Data";

    private const string AppInfoFileName = "app.info";

    public static async Task<DetectedInstall?> ProbeAsync(
        string directory,
        InstallOrigin origin,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;

        string root;
        try
        {
            root = LongPath.Full(directory);
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }

        if (!DurableFile.DirectoryExists(root)) return null;

        var state = await new InstallStateStore(root).LoadAsync(cancellationToken).ConfigureAwait(false);
        var config = await GameConfigReader.TryReadAsync(root, cancellationToken).ConfigureAwait(false);
        var product = FindProduct(root);

        if (product is null && state is null && config is null) return null;

        // appcode 是跨渠道的游戏身份；config.ini 中的 uuid 只是当前渠道派生值。
        var appCode =
            KnownGames.ByIdentifier(config?.AppCode)?.AppCode ??
            Trimmed(config?.AppCode) ??
            KnownGames.ByProductName(product)?.AppCode ??
            ResolveAppCodeFromState(state) ??
            product?.ToLowerInvariant();

        return new DetectedInstall
        {
            InstallPath = root,
            Origin = state is not null ? InstallOrigin.HyperLauncher : origin,
            ProductName = product,
            AppCode = appCode,
            ExecutablePath = ResolveExecutable(root, product, config),
            State = state,
            Config = config,
            RecordedSize = state is { TotalSize: > 0 } ? state.TotalSize : null,
        };
    }

    public static string? ExecutablePath(string installRoot, string productName)
    {
        var candidate = Path.Combine(installRoot, productName + ".exe");
        return DurableFile.Exists(candidate) ? candidate : null;
    }

    private static string? ResolveExecutable(string root, string? product, GameConfigIni? config)
    {
        if (config?.Entry is { Length: > 0 } entry)
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(root, entry));
                var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if ((string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) ||
                     candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)) &&
                    DurableFile.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (PathTooLongException) { }
        }

        return product is null ? null : ExecutablePath(root, product);
    }

    private static string? FindProduct(string root)
    {
        foreach (var known in KnownGames.All)
        {
            if (DurableFile.DirectoryExists(Path.Combine(root, known.ProductName + DataDirectorySuffix)))
                return known.ProductName;
        }

        try
        {
            foreach (var data in Directory.EnumerateDirectories(LongPath.Io(root), "*" + DataDirectorySuffix))
            {
                var name = Path.GetFileName(data);
                if (name.Length <= DataDirectorySuffix.Length) continue;

                var stem = name[..^DataDirectorySuffix.Length];

                if (DurableFile.Exists(Path.Combine(root, stem + ".exe")) ||
                    DurableFile.Exists(Path.Combine(data, AppInfoFileName)))
                {
                    return stem;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return null;
    }

    private static string? ResolveAppCodeFromState(InstallStateDocument? state) =>
        KnownGames.ByIdentifier(state?.AppCode)?.AppCode;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
