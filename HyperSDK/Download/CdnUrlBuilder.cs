namespace HyperSDK.Download;

public static class CdnUrlBuilder
{

    public const string CdnHost = "beyond.hycdn.cn";

    public const string CdnRoot = "https://beyond.hycdn.cn/";

    public static Uri RootFor(string capabilityKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityKey);
        return new Uri(CdnRoot + capabilityKey.Trim('/') + "/", UriKind.Absolute);
    }

    public static Uri Combine(Uri baseUri, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var root = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/", UriKind.Absolute);
        var trimmed = relativePath.Replace('\\', '/').TrimStart('/');

        var escaped = string.Join('/', trimmed.Split('/').Select(Uri.EscapeDataString));
        return new Uri(root, escaped);
    }
}

internal static class PathSafety
{

    internal const string PartExtension = ".hlpart";

    internal const string StateExtension = ".hlpart.state";

    internal static string ResolveUnderRoot(string rootFullPath, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new UnsafeManifestPathException(relativePath ?? "", "empty");

        var normalised = relativePath.Replace('\\', '/');

        if (Path.IsPathRooted(normalised) || normalised.Contains(':'))
            throw new UnsafeManifestPathException(relativePath, "rooted or drive-qualified");

        foreach (var segment in normalised.Split('/'))
        {
            if (segment == "..")
                throw new UnsafeManifestPathException(relativePath, "contains a '..' segment");
        }

        var combined = Path.GetFullPath(Path.Combine(rootFullPath, normalised.Replace('/', Path.DirectorySeparatorChar)));

        var boundary = rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootFullPath
            : rootFullPath + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
            throw new UnsafeManifestPathException(relativePath, "resolves outside the install root");

        return combined;
    }

    internal static string PartPathFor(string destinationFullPath) => destinationFullPath + PartExtension;

    internal static string StatePathFor(string destinationFullPath) => destinationFullPath + StateExtension;

    internal static void EnsureParentDirectory(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (dir is { Length: > 0 }) Directory.CreateDirectory(dir);
    }
}
