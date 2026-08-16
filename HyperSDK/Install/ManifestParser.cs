using System.Text.Json;
using HyperSDK.Models;

namespace HyperSDK.Install;

public static class ManifestParser
{

    public static GameManifest Parse(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            var wire = JsonSerializer.Deserialize(utf8Json, InstallJsonContext.Default.VerifyManifest);
            return FromWire(wire);
        }
        catch (JsonException ex)
        {
            throw new ManifestFormatException("Manifest is not valid JSON.", ex);
        }
    }

    public static GameManifest Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            var wire = JsonSerializer.Deserialize(json, InstallJsonContext.Default.VerifyManifest);
            return FromWire(wire);
        }
        catch (JsonException ex)
        {
            throw new ManifestFormatException("Manifest is not valid JSON.", ex);
        }
    }

    public static async ValueTask<GameManifest> ParseAsync(Stream json, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            var wire = await JsonSerializer
                .DeserializeAsync(json, InstallJsonContext.Default.VerifyManifest, ct)
                .ConfigureAwait(false);
            return FromWire(wire);
        }
        catch (JsonException ex)
        {
            throw new ManifestFormatException("Manifest is not valid JSON.", ex);
        }
    }

    public static async ValueTask<GameManifest> ParseFileAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            LongPath.Io(path), FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, useAsync: true);
        return await ParseAsync(stream, ct).ConfigureAwait(false);
    }

    public static GameManifest FromWire(VerifyManifest? wire)
    {
        var accepted = new Dictionary<string, ManifestFile>(StringComparer.OrdinalIgnoreCase);
        var rejected = new List<RejectedManifestEntry>();

        Absorb(wire?.Move, ManifestSection.Move, accepted, rejected);
        Absorb(wire?.Patch, ManifestSection.Patch, accepted, rejected);

        var files = accepted.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        return new GameManifest(files, rejected);
    }

    public static GameManifest FromFiles(IEnumerable<ManifestFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var ordered = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        return new GameManifest(ordered, []);
    }

    private static void Absorb(
        IReadOnlyList<ManifestEntry>? entries,
        ManifestSection section,
        Dictionary<string, ManifestFile> accepted,
        List<RejectedManifestEntry> rejected)
    {
        if (entries is null) return;

        foreach (var entry in entries)
        {
            if (entry is null) continue;

            if (!PathSafety.TryNormalise(entry.Path, out var path, out var reason))
            {
                rejected.Add(new RejectedManifestEntry(entry.Path, reason));
                continue;
            }

            if (InstallPaths.IsBookkeeping(path))
            {
                rejected.Add(new RejectedManifestEntry(entry.Path, PathRejection.EscapesRoot));
                continue;
            }

            var file = new ManifestFile
            {
                Path = path,
                Md5 = NormaliseHash(entry.Md5),
                Size = Math.Max(0, entry.Size),
                Section = section,
            };

            if (accepted.TryGetValue(path, out var existing) && existing.Section == ManifestSection.Move) continue;

            accepted[path] = file;
        }
    }

    private static string? NormaliseHash(string? md5)
    {
        if (md5 is not { Length: 32 }) return null;

        Span<char> lower = stackalloc char[32];
        for (var i = 0; i < 32; i++)
        {
            var c = md5[i];
            if (c is >= '0' and <= '9') lower[i] = c;
            else if (c is >= 'a' and <= 'f') lower[i] = c;
            else if (c is >= 'A' and <= 'F') lower[i] = (char)(c + 32);
            else return null;
        }

        return new string(lower);
    }
}

public sealed class ManifestFormatException : Exception
{
    public ManifestFormatException(string message, Exception? inner = null) : base(message, inner) { }
}
