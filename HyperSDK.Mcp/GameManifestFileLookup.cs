using System.Text;
using HyperSDK.Install;

namespace HyperSDK.Mcp;

/// <summary>单文件下载查找结果：唯一命中、同名/同后缀不唯一或未找到。</summary>
internal closed record ManifestFileResolution
{
    public sealed record Found(ManifestFile File) : ManifestFileResolution;

    public sealed record Ambiguous(int TotalMatches, bool Truncated, McpManifestFileMatch[] Matches) : ManifestFileResolution;

    public sealed record NotFound(McpManifestFileMatch[] Suggestions) : ManifestFileResolution;
}

/// <summary>在已解密的官方 game_files 清单中按相对路径、文件名或路径片段检索文件并排序。</summary>
internal static class GameManifestFileLookup
{
    public const int DefaultSearchLimit = 20;
    public const int MaxSearchLimit = 100;
    public const int MaxAmbiguousMatches = 20;
    public const int MaxSuggestions = 10;

    /// <summary>规范化搜索关键词，拒绝绝对路径和越级段，统一使用正斜杠。</summary>
    public static bool TryNormalizeQuery(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Provide a non-empty filename or relative path fragment (such as 'GameAssembly.dll').";
            return false;
        }

        var replaced = raw.Trim().Replace('\\', '/');
        if ((replaced.Length >= 2 && replaced[1] == ':') || replaced.StartsWith('/'))
        {
            error = "Provide a filename or relative path fragment from game_files (such as 'GameAssembly.dll'), not a local absolute path.";
            return false;
        }

        var builder = new StringBuilder(replaced.Length);
        ReadOnlySpan<char> span = replaced;
        foreach (var range in span.Split('/'))
        {
            var segment = span[range];
            if (segment.IsEmpty || segment is ".") continue;
            if (segment is "..")
            {
                error = "Search query cannot contain '..' path traversal segments.";
                return false;
            }

            if (builder.Length > 0) builder.Append('/');
            builder.Append(segment);
        }

        if (builder.Length == 0)
        {
            error = "Provide a non-empty filename or relative path fragment (such as 'GameAssembly.dll').";
            return false;
        }

        normalized = builder.ToString();
        return true;
    }

    public static (int TotalMatches, bool Truncated, McpManifestFileMatch[] Matches) Search(
        GameManifest manifest, string normalizedQuery, int limit)
    {
        var clampedLimit = Math.Clamp(limit, 1, MaxSearchLimit);
        var hasSeparator = normalizedQuery.Contains('/');
        var suffixWithSlash = hasSeparator ? "/" + normalizedQuery : null;

        List<(int Rank, ManifestFile File)> ranked = [];
        foreach (var file in manifest.Files)
        {
            var rank = RankMatch(file.Path, normalizedQuery, hasSeparator, suffixWithSlash);
            if (rank >= 0) ranked.Add((rank, file));
        }

        if (ranked.Count == 0) return (0, false, []);

        ranked.Sort(static (left, right) =>
        {
            var byRank = left.Rank.CompareTo(right.Rank);
            if (byRank != 0) return byRank;
            var byLength = left.File.Path.Length.CompareTo(right.File.Path.Length);
            return byLength != 0 ? byLength : StringComparer.OrdinalIgnoreCase.Compare(left.File.Path, right.File.Path);
        });

        var count = Math.Min(clampedLimit, ranked.Count);
        var matches = new McpManifestFileMatch[count];
        for (var i = 0; i < count; i++)
            matches[i] = ToMatch(ranked[i].File);

        return (ranked.Count, ranked.Count > count, matches);
    }

    public static ManifestFileResolution ResolveForDownload(
        GameManifest manifest,
        string normalizedPath,
        int maxAmbiguous = MaxAmbiguousMatches,
        int maxSuggestions = MaxSuggestions)
    {
        // 先按精确相对路径查找，确保位于根目录的文件始终可无歧义寻址。
        if (manifest.Find(normalizedPath) is { } exact)
            return new ManifestFileResolution.Found(exact);

        var hasSeparator = normalizedPath.Contains('/');
        var suffixWithSlash = hasSeparator ? "/" + normalizedPath : null;

        List<ManifestFile> candidates = [];
        foreach (var file in manifest.Files)
        {
            var matched = hasSeparator
                ? file.Path.EndsWith(suffixWithSlash!, StringComparison.OrdinalIgnoreCase)
                : FileNameSpan(file.Path).Equals(normalizedPath.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (matched) candidates.Add(file);
        }

        if (candidates.Count == 1)
            return new ManifestFileResolution.Found(candidates[0]);

        if (candidates.Count > 1)
        {
            candidates.Sort(static (left, right) =>
            {
                var byLength = left.Path.Length.CompareTo(right.Path.Length);
                return byLength != 0 ? byLength : StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
            });

            var shown = Math.Min(maxAmbiguous, candidates.Count);
            var matches = new McpManifestFileMatch[shown];
            for (var i = 0; i < shown; i++)
                matches[i] = ToMatch(candidates[i]);

            return new ManifestFileResolution.Ambiguous(candidates.Count, candidates.Count > shown, matches);
        }

        var (_, _, suggestions) = Search(manifest, normalizedPath, maxSuggestions);
        if (suggestions.Length == 0 && hasSeparator)
        {
            // 若调用方传入了错误目录前缀，回退按末尾文件名寻找相近候选。
            var leaf = FileNameOf(normalizedPath);
            if (leaf.Length > 0)
                (_, _, suggestions) = Search(manifest, leaf, maxSuggestions);
        }

        if (suggestions.Length == 0)
        {
            var leaf = FileNameOf(normalizedPath);
            var dot = leaf.LastIndexOf('.');
            if (dot >= 3)
                (_, _, suggestions) = Search(manifest, leaf[..dot], maxSuggestions);
        }

        return new ManifestFileResolution.NotFound(suggestions);
    }

    public static string FileNameOf(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash >= 0 ? relativePath[(slash + 1)..] : relativePath;
    }

    private static ReadOnlySpan<char> FileNameSpan(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash >= 0 ? relativePath.AsSpan(slash + 1) : relativePath.AsSpan();
    }

    private static int RankMatch(string path, string query, bool hasSeparator, string? suffixWithSlash)
    {
        if (string.Equals(path, query, StringComparison.OrdinalIgnoreCase)) return 0;

        var fileName = FileNameSpan(path);
        if (!hasSeparator && fileName.Equals(query.AsSpan(), StringComparison.OrdinalIgnoreCase)) return 1;
        if (hasSeparator && path.EndsWith(suffixWithSlash!, StringComparison.OrdinalIgnoreCase)) return 2;
        if (!hasSeparator && fileName.StartsWith(query.AsSpan(), StringComparison.OrdinalIgnoreCase)) return 3;
        if (!hasSeparator && fileName.Contains(query.AsSpan(), StringComparison.OrdinalIgnoreCase)) return 4;
        if (path.Contains(query, StringComparison.OrdinalIgnoreCase)) return 5;
        return -1;
    }

    private static McpManifestFileMatch ToMatch(ManifestFile file) =>
        new(file.Path, FileNameOf(file.Path), file.Size, file.Md5);
}
