using HyperSDK.Models;

namespace HyperSDK.Install;

public enum ManifestSection
{

    Move,

    Patch,
}

public sealed record ManifestFile
{

    public required string Path { get; init; }

    public string? Md5 { get; init; }

    public long Size { get; init; }

    public ManifestSection Section { get; init; }

    public bool HasHash => Md5 is { Length: 32 };

    public override string ToString() => $"{Path} ({Size} B{(HasHash ? ", " + Md5 : ", no md5")})";
}

public sealed record RejectedManifestEntry(string? Path, PathRejection Reason);

public sealed class GameManifest
{
    private readonly Dictionary<string, ManifestFile> _byPath;

    internal GameManifest(
        IReadOnlyList<ManifestFile> files, IReadOnlyList<RejectedManifestEntry> rejected,
        ManifestFile? sourceFile = null)
    {
        Files = files;
        Rejected = rejected;
        SourceFile = sourceFile;
        _byPath = new Dictionary<string, ManifestFile>(files.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) _byPath[file.Path] = file;
        TotalSize = files.Sum(f => f.Size);
    }

    public static GameManifest Empty { get; } = new([], []);

    public IReadOnlyList<ManifestFile> Files { get; }

    public IReadOnlyList<RejectedManifestEntry> Rejected { get; }

    internal ManifestFile? SourceFile { get; }

    internal ReadOnlyMemory<byte> OfficialBytes { get; init; }

    public long TotalSize { get; }

    public int Count => Files.Count;

    public long LargestFileSize => Files.Count == 0 ? 0 : Files.Max(f => f.Size);

    public ManifestFile? Find(string relativePath) =>
        _byPath.GetValueOrDefault(relativePath);

    public bool Contains(string relativePath) => _byPath.ContainsKey(relativePath);

    public IReadOnlySet<string> PathSet => _byPath.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public VerifyManifest ToVerifyManifest() => new()
    {
        Move = [.. Files.Where(f => f.Section == ManifestSection.Move).Select(ToEntry)],
        Patch = [.. Files.Where(f => f.Section == ManifestSection.Patch).Select(ToEntry)],
    };

    private static ManifestEntry ToEntry(ManifestFile f) => new() { Path = f.Path, Md5 = f.Md5, Size = f.Size };
}
