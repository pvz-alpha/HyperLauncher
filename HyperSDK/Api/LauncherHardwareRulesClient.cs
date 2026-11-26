using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HyperSDK.Api;

/// <summary>读取官方 Windows 启动器的匿名硬件兼容规则。</summary>
public sealed class LauncherHardwareRulesClient(HttpClient http)
{
    private const string ConfigurationRoot =
        "https://game-config.hypergryph.com/api/remote_config/103/prod/default/Windows/";

    public Task<NvidiaDriverWarningRules?> GetNvidiaWarningsAsync(CancellationToken cancellationToken = default) =>
        ReadAsync("launcher_nvidia_driver_high_version_warn", HardwareRulesJsonContext.Default.NvidiaDriverWarningRules,
            cancellationToken);

    public async Task<LauncherGpuRules?> GetGpuRulesAsync(CancellationToken cancellationToken = default)
    {
        var response = await ReadAsync("launcher_gpu_driver_detect", HardwareRulesJsonContext.Default.GpuConfigEnvelope,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(response?.Data)) return null;
        try { return JsonSerializer.Deserialize(response.Data, HardwareRulesJsonContext.Default.LauncherGpuRules); }
        catch (JsonException) { return null; }
    }

    public async Task<bool?> IsMicrocodeDetectionEnabledAsync(CancellationToken cancellationToken = default)
    {
        var response = await ReadAsync("launcher_intel_microcode_version_detect", HardwareRulesJsonContext.Default.MicrocodeRules,
            cancellationToken).ConfigureAwait(false);
        return response?.Enabled;
    }

    private async Task<T?> ReadAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken cancellationToken)
        where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await http.GetFromJsonAsync(ConfigurationRoot + path, type, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { return null; }
    }
}

public sealed record NvidiaDriverWarningRules(
    [property: JsonPropertyName("enable_high_version_warn")] bool Enabled,
    [property: JsonPropertyName("warn_version_list")] string? VersionList,
    [property: JsonPropertyName("alert_silence_days")] int SilenceDays);

public sealed record LauncherGpuRules(
    [property: JsonPropertyName("Nvidia")] GpuVendorRules? Nvidia,
    [property: JsonPropertyName("AMD")] GpuVendorRules? Amd,
    [property: JsonPropertyName("Intel")] GpuVendorRules? Intel,
    [property: JsonPropertyName("alert_silence_days")] int SilenceDays = 7);

public sealed record GpuVendorRules(
    [property: JsonPropertyName("GPUWhiteList")] string[]? AllowList,
    [property: JsonPropertyName("DriverVersionBlackList")] GpuDriverRange[]? AffectedVersions,
    [property: JsonPropertyName("SuggestedDriverVersion")] string? SuggestedVersion,
    [property: JsonPropertyName("MinReleaseDate")] string? MinimumReleaseDate);

public sealed record GpuDriverRange(
    [property: JsonPropertyName("MinVersion")] string? Minimum,
    [property: JsonPropertyName("MaxVersion")] string? Maximum);

internal sealed record GpuConfigEnvelope([property: JsonPropertyName("data")] string? Data);
internal sealed record MicrocodeRules([property: JsonPropertyName("enable_microcode_detect")] bool? Enabled);

[JsonSerializable(typeof(NvidiaDriverWarningRules))]
[JsonSerializable(typeof(GpuConfigEnvelope))]
[JsonSerializable(typeof(LauncherGpuRules))]
[JsonSerializable(typeof(MicrocodeRules))]
internal sealed partial class HardwareRulesJsonContext : JsonSerializerContext;
