using System.Text.Json.Serialization;

namespace HyperSDK.Models;

[JsonConverter(typeof(JsonStringEnumConverter<MainButtonState>))]
public enum MainButtonState
{
    [JsonStringEnumMemberName("download_game")] DownloadGame,
    [JsonStringEnumMemberName("continue_download")] ContinueDownload,
    [JsonStringEnumMemberName("downloading")] Downloading,
    [JsonStringEnumMemberName("checking_download_zip")] CheckingDownloadZip,
    [JsonStringEnumMemberName("checking_game_complete")] CheckingGameComplete,
    [JsonStringEnumMemberName("installing")] Installing,
    [JsonStringEnumMemberName("download_except")] DownloadExcept,
    [JsonStringEnumMemberName("download_paused")] DownloadPaused,
    [JsonStringEnumMemberName("queuing_download")] QueuingDownload,
    [JsonStringEnumMemberName("start_game")] StartGame,
    [JsonStringEnumMemberName("update_game")] UpdateGame,
    [JsonStringEnumMemberName("game_service_stopped")] GameServiceStopped,
    [JsonStringEnumMemberName("in_game")] InGame,
    [JsonStringEnumMemberName("need_login")] NeedLogin,
    [JsonStringEnumMemberName("need_purchase")] NeedPurchase,
    [JsonStringEnumMemberName("prepare_start_game")] PrepareStartGame,
    [JsonStringEnumMemberName("unbook")] Unbook,
    [JsonStringEnumMemberName("booked")] Booked,
    [JsonStringEnumMemberName("disable_download")] DisableDownload,
}

[JsonConverter(typeof(JsonStringEnumConverter<PreDownloadState>))]
public enum PreDownloadState
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("download_game")] DownloadGame,
    [JsonStringEnumMemberName("continue_download")] ContinueDownload,
    [JsonStringEnumMemberName("downloading")] Downloading,
    [JsonStringEnumMemberName("download_except")] DownloadExcept,
    [JsonStringEnumMemberName("checking_download_zip")] CheckingDownloadZip,
    [JsonStringEnumMemberName("download_paused")] DownloadPaused,
    [JsonStringEnumMemberName("queuing_download")] QueuingDownload,
    [JsonStringEnumMemberName("pre_download_finish")] PreDownloadFinish,
}

[JsonConverter(typeof(JsonStringEnumConverter<GameState>))]
public enum GameState
{
    [JsonStringEnumMemberName("uninstalled")] Uninstalled,
    [JsonStringEnumMemberName("installed")] Installed,
    [JsonStringEnumMemberName("download")] Download,
    [JsonStringEnumMemberName("queue")] Queue,
    [JsonStringEnumMemberName("pause")] Pause,
    [JsonStringEnumMemberName("except")] Except,
    [JsonStringEnumMemberName("booked")] Booked,
    [JsonStringEnumMemberName("booked_downloadable")] BookedDownloadable,
    [JsonStringEnumMemberName("booked_downloadable_mark")] BookedDownloadableMark,
}

[JsonConverter(typeof(JsonStringEnumConverter<DownloadPhase>))]
public enum DownloadPhase
{
    [JsonStringEnumMemberName("download")] Download,
    [JsonStringEnumMemberName("check")] Check,
    [JsonStringEnumMemberName("decompress")] Decompress,
    [JsonStringEnumMemberName("copy")] Copy,
    [JsonStringEnumMemberName("game_complete_check")] GameCompleteCheck,
}

[JsonConverter(typeof(JsonStringEnumConverter<GameTheme>))]
public enum GameTheme
{
    [JsonStringEnumMemberName("endfield")] Endfield,
    [JsonStringEnumMemberName("arknights")] Arknights,
    [JsonStringEnumMemberName("popucom")] Popucom,

    [JsonStringEnumMemberName("theme_3")] Theme3,
}

[JsonConverter(typeof(JsonStringEnumConverter<LauncherChannel>))]
public enum LauncherChannel
{
    [JsonStringEnumMemberName("official")] Official,
    [JsonStringEnumMemberName("bilibili")] Bilibili,
    [JsonStringEnumMemberName("taptap")] TapTap,
    [JsonStringEnumMemberName("epic")] Epic,
    [JsonStringEnumMemberName("google")] Google,
}

[JsonConverter(typeof(JsonStringEnumConverter<LauncherRegion>))]
public enum LauncherRegion
{
    [JsonStringEnumMemberName("cn")] China,
    [JsonStringEnumMemberName("sg")] Global,
}

[JsonConverter(typeof(JsonStringEnumConverter<RenderMode>))]
public enum RenderMode
{
    [JsonStringEnumMemberName("vk")] Vulkan,
    [JsonStringEnumMemberName("dx")] DirectX11,
}
