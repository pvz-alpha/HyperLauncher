using HyperSDK.Models;

namespace HyperSDK.Games;

public sealed record GameLaunchProfile
{
    public static GameLaunchProfile Default { get; } = new();

    public string LanguageSwitch { get; init; } = "-launcher_lang={0}";

    public string SubChannelSwitch { get; init; } = "-launcher_sub_channel={0}";

    public string TrackingCodeSwitch { get; init; } = "-tracking_code={0}";

    public bool QuoteTrackingCode { get; init; } = true;

    public string DirectX11Switch { get; init; } = "-force-d3d11";

    public string? VulkanSwitch { get; init; }

    public string DeepProfilerSwitch { get; init; } = "-BeyondGameDeepProfiler";

    public IReadOnlySet<string>? RenderModeAppCodes { get; init; }

    public int MaxUserArgumentLength { get; init; } = 500;

    public string? RenderModeSwitch(RenderMode mode) => mode switch
    {
        RenderMode.DirectX11 => NullIfBlank(DirectX11Switch),
        RenderMode.Vulkan => NullIfBlank(VulkanSwitch),
        _ => null,
    };

    public bool AllowsRenderMode(string? appCode)
    {
        if (RenderModeAppCodes is null) return KnownGames.SupportsRenderMode(appCode);

        return appCode is not null && RenderModeAppCodes.Any(
            allowed => string.Equals(allowed, appCode, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
