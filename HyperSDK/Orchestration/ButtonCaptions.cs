using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperSDK.Orchestration;

public static class ButtonCaptions
{
    public const string NormalPrefix = "mainBtn.normal.";
    public const string HoverPrefix = "mainBtn.hover.";
    public const string TooltipPrefix = "mainBtn.tooltip.";
    public const string SubTipPrefix = "mainBtn.subTip.";

    public const string PreDownloadNormalPrefix = "preDownloadBtn.normal.";
    public const string PreDownloadTooltipPrefix = "preDownloadBtn.tooltip.";

    public static string WireName(MainButtonState state) => state switch
    {
        MainButtonState.DownloadGame => "download_game",
        MainButtonState.ContinueDownload => "continue_download",
        MainButtonState.Downloading => "downloading",
        MainButtonState.CheckingDownloadZip => "checking_download_zip",
        MainButtonState.CheckingGameComplete => "checking_game_complete",
        MainButtonState.Installing => "installing",
        MainButtonState.DownloadExcept => "download_except",
        MainButtonState.DownloadPaused => "download_paused",
        MainButtonState.QueuingDownload => "queuing_download",
        MainButtonState.StartGame => "start_game",
        MainButtonState.UpdateGame => "update_game",
        MainButtonState.GameServiceStopped => "game_service_stopped",
        MainButtonState.InGame => "in_game",
        MainButtonState.NeedLogin => "need_login",
        MainButtonState.NeedPurchase => "need_purchase",
        MainButtonState.PrepareStartGame => "prepare_start_game",
        MainButtonState.Unbook => "unbook",
        MainButtonState.Booked => "booked",
        MainButtonState.DisableDownload => "disable_download",
        _ => "download_game",
    };

    public static string WireName(PreDownloadState state) => state switch
    {
        PreDownloadState.None => "none",
        PreDownloadState.DownloadGame => "download_game",
        PreDownloadState.ContinueDownload => "continue_download",
        PreDownloadState.Downloading => "downloading",
        PreDownloadState.DownloadExcept => "download_except",
        PreDownloadState.CheckingDownloadZip => "checking_download_zip",
        PreDownloadState.DownloadPaused => "download_paused",
        PreDownloadState.QueuingDownload => "queuing_download",
        PreDownloadState.PreDownloadFinish => "pre_download_finish",
        _ => "none",
    };

    public static MainButtonPresentation Present(
        string appCode,
        MainButtonState state,
        ILocalizationService? localization,
        string? subTipKey = null,
        DownloadPhase phase = DownloadPhase.Download)
    {
        var wire = WireName(state);
        var normal = Lookup(localization, state switch
        {
            MainButtonState.InGame => "download.game",
            MainButtonState.DownloadPaused => "download.download_paused",
            MainButtonState.Installing when phase == DownloadPhase.Decompress => "download.decompressing",
            _ => NormalPrefix + wire,
        });
        var hover = state is MainButtonState.Installing or MainButtonState.InGame
            ? normal : Lookup(localization, HoverPrefix + wire);

        return new MainButtonPresentation
        {
            AppCode = appCode,
            State = state,
            TextNormal = normal,
            TextHover = string.Equals(hover, normal, StringComparison.Ordinal) ? null : hover,
            Tooltip = state == MainButtonState.InGame ? null : Lookup(localization, TooltipPrefix + wire),
            SubTip = subTipKey is { Length: > 0 } ? Lookup(localization, SubTipPrefix + subTipKey) : null,
        };
    }

    public static PreDownloadPresentation Present(
        string appCode,
        PreDownloadState state,
        ILocalizationService? localization)
    {
        var wire = WireName(state);
        var normal = Lookup(localization, PreDownloadNormalPrefix + wire);

        return new PreDownloadPresentation
        {
            AppCode = appCode,
            State = state,
            TextNormal = normal,
            Tooltip = state == PreDownloadState.PreDownloadFinish
                ? normal
                : Lookup(localization, PreDownloadTooltipPrefix + wire),
        };
    }

    private static string Lookup(ILocalizationService? localization, string key)
    {
        if (localization is null)
        {
            var cut = key.LastIndexOf('.');
            return cut >= 0 && cut < key.Length - 1 ? key[(cut + 1)..] : key;
        }

        return localization.Get(key);
    }

    public static class SubTips
    {

        public const string PreDownloadReady = "preDownloadReady";

        public const string BookingReleased = "bookingReleased";

        public const string RepairNeeded = "repairNeeded";

        public const string NoContentSource = "noContentSource";
    }
}
