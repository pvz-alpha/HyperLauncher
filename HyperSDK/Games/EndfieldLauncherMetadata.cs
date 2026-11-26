using System.Text.Json;
using System.Text.Json.Serialization;
using HyperSDK.Content.Official;
using HyperSDK.Install;

namespace HyperSDK.Games;

internal static class EndfieldLauncherMetadata
{
    internal static async Task WriteAsync(string root, string launcherAppCode, CancellationToken ct)
    {
        const string relative = "U8Data/config/Launcher.meta";
        if (string.IsNullOrWhiteSpace(launcherAppCode) || !PathSafety.TryResolve(root, relative, out var path, out _, out _) ||
            (File.GetAttributes(LongPath.Io(root)) & FileAttributes.ReparsePoint) != 0)
            return;

        if (DurableFile.Exists(path) && (File.GetAttributes(LongPath.Io(path)) & FileAttributes.ReparsePoint) != 0)
            return;
        var metadata = new EndfieldMetadata(launcherAppCode, "endfield");
        var json = JsonSerializer.Serialize(metadata, EndfieldMetadataJsonContext.Default.EndfieldMetadata);
        var encoded = OfficialMetadataCodec.Encode(json);
        if (DurableFile.LengthOf(path) == encoded.Length &&
            await File.ReadAllTextAsync(LongPath.Io(path), ct).ConfigureAwait(false) == encoded)
            return;
        await DurableFile.WriteAllBytesAtomicAsync(path, DurableFile.Utf8NoBom.GetBytes(encoded), ct).ConfigureAwait(false);
    }
}

internal sealed record EndfieldMetadata(
    [property: JsonPropertyName("appCode")] string LauncherAppCode,
    [property: JsonPropertyName("gameName")] string GameName);

[JsonSerializable(typeof(EndfieldMetadata))]
internal sealed partial class EndfieldMetadataJsonContext : JsonSerializerContext;
