using System.Globalization;
using System.Text.Json;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Services.Shell;

public sealed class LauncherProtocolGate(
    LauncherApiClient china, [FromKeyedServices(LauncherRegion.Global)] LauncherApiClient global,
    ISettingsService settings, ILocalizationService localization, IGameRegistry registry, IDialogService dialogs)
{
    private bool _promptInProgress;
    private readonly Dictionary<GameChannel, (string? Version, DateTimeOffset Expires)> _versions = [];

    public async Task<bool> ConfirmAsync(string appCode)
    {
        if (_promptInProgress) return false;
        _promptInProgress = true;
        try
        {
            var channel = ResolveChannel(appCode);
            var version = await GetVersionAsync(channel);
            if (ResolveChannel(appCode) != channel) return false;
            if (string.IsNullOrWhiteSpace(version) || version == "0" ||
                IsAccepted(settings.Launcher.AcceptedProtocolVersions.GetValueOrDefault(channel.Region), version))
                return true;

            var detail = new ProtocolConfirmDetail(ProtocolDocuments(channel.Region));
            if (!await dialogs.ConfirmAsync(new ConfirmRequest(
                    localization["modal.system_prompt"], localization["game.protocol_updated_summary"],
                    localization["game.mgr.read_agree"], localization["game.mgr.refuse"], Detail: detail)))
                return false;

            await settings.UpdateLauncherAsync(launcher => launcher with
            {
                AcceptedProtocolVersions = new Dictionary<LauncherRegion, string>(launcher.AcceptedProtocolVersions)
                {
                    [channel.Region] = version,
                },
            });
            return ResolveChannel(appCode) == channel;
        }
        finally
        {
            _promptInProgress = false;
        }
    }

    private GameChannel ResolveChannel(string appCode)
    {
        var installation = registry.Find(appCode);
        return GameChannel.Find(installation?.Channel, installation?.SubChannel) ??
            (settings.Launcher.Publisher == LauncherRegion.Global ? GameChannel.Gryphline : GameChannel.Official);
    }

    private async Task<string?> GetVersionAsync(GameChannel channel)
    {
        var now = DateTimeOffset.UtcNow;
        var cached = _versions.GetValueOrDefault(channel);
        if (now < cached.Expires) return cached.Version;

        var api = channel.Region == LauncherRegion.Global ? global : china;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var version = await api.GetProtocolVersionAsync(channel.LauncherAppCode, channel.Channel, channel.SubChannel,
                localization.Language, timeout.Token);
            _versions[channel] = (version, now.AddMinutes(5));
            return version;
        }
        catch (Exception ex) when (ex is LauncherApiException or HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            _versions[channel] = (cached.Version, now.AddSeconds(30));
            return cached.Version;
        }
    }

    private static bool IsAccepted(string? accepted, string required) =>
        accepted == required ||
        long.TryParse(accepted, NumberStyles.None, CultureInfo.InvariantCulture, out var local) &&
        long.TryParse(required, NumberStyles.None, CultureInfo.InvariantCulture, out var remote) &&
        local >= remote;

    private IReadOnlyList<ProtocolDocument> ProtocolDocuments(LauncherRegion publisher)
    {
        var global = publisher == LauncherRegion.Global;
        var language = Uri.EscapeDataString(localization.Language.ToLowerInvariant());
        var root = global
            ? $"https://user.gryphline.com/{language}/protocol/plain/launcher/"
            : "https://user.hypergryph.com/protocol/plain/launcher/";
        return
        [
            new(localization["game.protocol_overview"], new Uri(root + "overview_of_changes")),
            new(localization["agreement.terms_of_service"], new Uri(root + (global ? "terms_of_service" : "service"))),
            new(localization["agreement.privacy_policy"], new Uri(root + (global ? "privacy_policy" : "privacy"))),
        ];
    }
}
