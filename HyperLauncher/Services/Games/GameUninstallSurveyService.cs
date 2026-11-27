using System.Text.Json;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Services.Games;

public sealed class GameUninstallSurveyService(
    LauncherApiClient china, [FromKeyedServices(LauncherRegion.Global)] LauncherApiClient global, ITelemetry telemetry)
{
    public async Task<UninstallSurveyDetail?> LoadAsync(InstalledGame installation, string language)
    {
        var channel = GameChannel.Find(installation.Channel, installation.SubChannel) ?? GameChannel.Official;
        var api = channel.Region == LauncherRegion.Global ? global : china;
        var wireCode = KnownGames.PublisherAppCode(installation.AppCode, channel.Region);
        if (wireCode is null) return null;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var survey = await api.GetUninstallSurveyAsync(wireCode, channel.Channel, channel.SubChannel, language, timeout.Token);
            if (survey?.Configs is not { Count: > 0 } choices) return null;

            var items = choices.Where(static choice =>
                    !string.IsNullOrWhiteSpace(choice.Key) && !string.IsNullOrWhiteSpace(choice.Content))
                .DistinctBy(static choice => choice.Key)
                .Select(static choice => new UninstallSurveyOption(choice.Key, choice.Content)).ToArray();
            return items.Length > 0 ? new UninstallSurveyDetail(survey.Title ?? "", items) : null;
        }
        catch (Exception ex) when (ex is LauncherApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    internal void Record(InstalledGame install, UninstallSurveyDetail detail)
    {
        var selected = detail.Options.Where(static option => option.IsSelected).Select(static option => option.Key);
        telemetry.Event("game_uninstall_questionnaire", new Dictionary<string, string>
        {
            ["app_code"] = install.AppCode,
            ["choices"] = string.Join(",", selected),
        });
    }
}
