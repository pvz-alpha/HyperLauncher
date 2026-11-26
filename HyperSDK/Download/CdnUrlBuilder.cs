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
        if (Install.PathSafety.TryResolve(rootFullPath, relativePath, out var fullPath, out _, out var reason))
            return fullPath;
        throw new UnsafeManifestPathException(relativePath ?? "", reason.ToString());
    }

    internal static string PartPathFor(string destinationFullPath) => destinationFullPath + PartExtension;

    internal static string StatePathFor(string destinationFullPath) => destinationFullPath + StateExtension;

    internal static void EnsureParentDirectory(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (dir is { Length: > 0 }) Directory.CreateDirectory(dir);
    }
}
