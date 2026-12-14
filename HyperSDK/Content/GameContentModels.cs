using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperSDK.Content;

public sealed class Int64StringConverter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var number)) return number;
                return reader.TryGetDouble(out var floating) && floating is >= long.MinValue and <= long.MaxValue
                    ? (long)floating
                    : 0;

            case JsonTokenType.String:
                var text = reader.GetString();
                if (string.IsNullOrWhiteSpace(text)) return 0;
                return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;

            case JsonTokenType.True:
                return 1;

            case JsonTokenType.Null or JsonTokenType.False or JsonTokenType.None:
                return 0;

            default:
                reader.Skip();
                return 0;
        }
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}

internal sealed record NativeProxyEnvelope
{

    [JsonPropertyName("seq")] public string Seq { get; init; } = "1";

    [JsonPropertyName("proxy_reqs")] public IReadOnlyList<NativeProxyRequest>? ProxyRequests { get; init; }
}

internal sealed record NativeProxyRequest
{
    [JsonPropertyName("kind")] public string? Kind { get; init; }

    [JsonPropertyName("get_latest_game_req")] public GetLatestGameRequest? GetLatestGame { get; init; }

    [JsonPropertyName("batch_get_latest_game_req")] public BatchGameStatusRequest? GetStoppedGames { get; init; }

    [JsonPropertyName("batch_get_launcher_action_req")] public BatchGameStatusRequest? GetLauncherActions { get; init; }

    [JsonPropertyName("batch_get_uninstall_config_req")] public UninstallSurveyRequest? UninstallSurvey { get; init; }

    [JsonPropertyName("get_protocol_req")] public ProtocolVersionRequest? Protocol { get; init; }

    [JsonPropertyName("get_game_icon_req")] public NativeGameIconRequest? GameIcon { get; init; }

    [JsonPropertyName("get_launcher_setting_req")] public GetLauncherSettingRequest? LauncherSetting { get; init; }
}

internal sealed record GetLauncherSettingRequest(
    [property: JsonPropertyName("appcode")] string AppCode,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("sub_channel")] string SubChannel,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("target_app")] string TargetApp);

internal sealed record NativeGameIconRequest(
    [property: JsonPropertyName("params")] IReadOnlyDictionary<string, NativeGameIconParams> Params);

internal sealed record NativeGameIconParams
{
    [JsonPropertyName("appcode")] public string AppCode { get; init; } = "";

    [JsonPropertyName("channel")] public string Channel { get; init; } = "1";

    [JsonPropertyName("version")] public string Version { get; init; } = "";

    [JsonPropertyName("platform")] public string Platform { get; init; } = "Windows";

    [JsonPropertyName("sub_channel")] public string SubChannel { get; init; } = "1";

    [JsonPropertyName("source")] public string Source { get; init; } = "";

    [JsonPropertyName("launcher_appcode")] public string LauncherAppCode { get; init; } = "";

    [JsonPropertyName("launcher_sub_channel")] public string LauncherSubChannel { get; init; } = "1";

    [JsonPropertyName("patch_encrypt")] public bool PatchEncrypt { get; init; }
}

internal sealed record ProtocolVersionRequest(
    [property: JsonPropertyName("appcode")] string AppCode,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("sub_channel")] string SubChannel,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("dataVersion")] string DataVersion = "");

internal sealed record UninstallSurveyRequest(
    [property: JsonPropertyName("params")] IReadOnlyDictionary<string, UninstallSurveyParams> Params);

internal sealed record UninstallSurveyParams(
    [property: JsonPropertyName("appcode")] string AppCode,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("sub_channel")] string SubChannel,
    [property: JsonPropertyName("language")] string Language);

internal sealed record BatchGameStatusRequest(
    [property: JsonPropertyName("appcodes")] IReadOnlyList<string> AppCodes,
    [property: JsonPropertyName("launcher_appcode")] string? LauncherAppCode = null);

internal sealed record GetLatestGameRequest
{

    [JsonPropertyName("appcode")] public string AppCode { get; init; } = "";

    [JsonPropertyName("channel")] public string Channel { get; init; } = "1";

    [JsonPropertyName("sub_channel")] public string SubChannel { get; init; } = "1";

    [JsonPropertyName("version")] public string Version { get; init; } = "";

    [JsonPropertyName("launcher_appcode")] public string LauncherAppCode { get; init; } = "";

    [JsonPropertyName("launcher_sub_channel")] public string LauncherSubChannel { get; init; } = "1";

    [JsonPropertyName("disk_type")] public int DiskType { get; init; } = 1;

    [JsonPropertyName("patch_encrypt")] public bool PatchEncrypt { get; init; } = true;
}

public sealed record NativeProxyResponseEnvelope
{
    [JsonPropertyName("proxy_rsps")] public IReadOnlyList<NativeProxyResponse>? ProxyResponses { get; init; }

    [JsonPropertyName("timestamp")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long TimestampUnixMilliseconds { get; init; }

    [JsonPropertyName("seq")] public string? Seq { get; init; }

    public GetLatestGameResponse? LatestGame
    {
        get
        {
            foreach (var response in ProxyResponses ?? [])
            {
                if (response.GetLatestGame is { } payload) return payload;
            }

            return null;
        }
    }
}

public sealed record NativeProxyResponse
{
    [JsonPropertyName("batch_get_uninstall_config_rsp")] public UninstallSurveyResponse? UninstallSurvey { get; init; }

    [JsonPropertyName("get_protocol")] public ProtocolVersionResponse? Protocol { get; init; }

    [JsonPropertyName("kind")] public string? Kind { get; init; }

    [JsonPropertyName("get_latest_game_rsp")] public GetLatestGameResponse? GetLatestGame { get; init; }

    [JsonPropertyName("batch_get_latest_game_rsp")] public StoppedGamesResponse? StoppedGames { get; init; }

    [JsonPropertyName("batch_get_launcher_action_rsp")] public LauncherActionsResponse? LauncherActions { get; init; }

    [JsonPropertyName("get_game_icon_rsp")] public NativeGameIconResponse? GameIcon { get; init; }

    [JsonPropertyName("get_launcher_setting_rsp")] public GetLauncherSettingResponse? LauncherSetting { get; init; }
}

public sealed record GetLauncherSettingResponse(
    [property: JsonPropertyName("video_degradation_policy")] VideoDegradationPolicyDto? VideoDegradationPolicy);

public sealed record VideoDegradationPolicyDto(
    [property: JsonPropertyName("open_auto")] bool OpenAuto,
    [property: JsonPropertyName("cpu_config")] string? CpuConfig,
    [property: JsonPropertyName("gpu_config")] string? GpuConfig);

internal sealed record VideoDegradationRuleConfig
{
    [JsonPropertyName("blacklistModels")] public IReadOnlyList<string?>? BlacklistModels { get; init; }

    [JsonPropertyName("rules")] public IReadOnlyList<VideoDegradationRuleEntry?>? Rules { get; init; }
}

internal sealed record VideoDegradationRuleEntry
{
    [JsonPropertyName("vendor")] public string? Vendor { get; init; }

    [JsonPropertyName("series")] public string? Series { get; init; }

    [JsonPropertyName("maxGeneration")] public int? MaxGeneration { get; init; }
}

public sealed record NativeGameIconResponse(
    [property: JsonPropertyName("result")] IReadOnlyDictionary<string, NativeGameIconEntry>? Result);

public sealed record NativeGameIconEntry(
    [property: JsonPropertyName("icon")] string? Icon);

public sealed record UninstallSurveyResponse(
    IReadOnlyDictionary<string, UninstallSurvey>? Result);

public sealed record UninstallSurvey(
    [property: JsonPropertyName("has_config")] bool HasConfig,
    string? Title,
    IReadOnlyList<UninstallReason>? Configs);

public sealed record UninstallReason(string Key, string Content);

public sealed record ProtocolVersionResponse(ProtocolVersionInfo? Protocol);

public sealed record ProtocolVersionInfo(string? Version);

public sealed record StoppedGamesResponse(
    [property: JsonPropertyName("latest_games")] Dictionary<string, JsonElement>? Games);

public sealed record LauncherActionsResponse(
    [property: JsonPropertyName("games")] Dictionary<string, LauncherActionResponse?>? Games);

public sealed record LauncherActionResponse(
    [property: JsonPropertyName("launcher_action")] int? Action);

public sealed record GetLatestGameResponse
{

    [JsonPropertyName("action")] public int? Action { get; init; }

    [JsonPropertyName("version")] public string? Version { get; init; }

    [JsonPropertyName("client_version")] public string? ClientVersion { get; init; }

    [JsonPropertyName("request_version")] public string? RequestVersion { get; init; }

    [JsonPropertyName("launcher_action")] public int LauncherAction { get; init; }

    [JsonPropertyName("state")] public int State { get; init; }

    [JsonPropertyName("pkg")] public GamePackageInfo? Package { get; init; }

    [JsonPropertyName("patch")] public GamePatchInfo? Patch { get; init; }

    [JsonPropertyName("pre_patch")] public GamePrePatchInfo? PrePatch { get; init; }
}

public sealed record GamePackageInfo
{

    [JsonPropertyName("packs")] public IReadOnlyList<PackInfo>? Packs { get; init; }

    [JsonPropertyName("total_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long TotalSize { get; init; }

    [JsonPropertyName("file_path")] public string? FilePath { get; init; }

    [JsonPropertyName("game_files_md5")] public string? GameFilesMd5 { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("md5")] public string? Md5 { get; init; }

    [JsonPropertyName("package_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long PackageSize { get; init; }

    [JsonPropertyName("file_id")] public string? FileId { get; init; }

    [JsonPropertyName("sub_channel")] public string? SubChannel { get; init; }
}

public sealed record GamePatchInfo
{

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("md5")] public string? Md5 { get; init; }

    [JsonPropertyName("package_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long PackageSize { get; init; }

    [JsonPropertyName("total_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long TotalSize { get; init; }

    [JsonPropertyName("patches")] public IReadOnlyList<PackInfo>? Patches { get; init; }

    [JsonPropertyName("file_id")] public string? FileId { get; init; }

    [JsonPropertyName("v2_verify_files_url")] public string? VerifyFilesUrl { get; init; }

    [JsonPropertyName("v2_verify_files_md5")] public string? VerifyFilesMd5 { get; init; }

    [JsonPropertyName("v2_verify_files_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long VerifyFilesSize { get; init; }

    [JsonPropertyName("v2_patch_info_url")] public string? PatchInfoUrl { get; init; }

    [JsonPropertyName("v2_patch_info_md5")] public string? PatchInfoMd5 { get; init; }

    [JsonPropertyName("v2_patch_info_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long PatchInfoSize { get; init; }

    [JsonPropertyName("v2_verify_category_list")] public IReadOnlyList<string>? VerifyCategories { get; init; }

    [JsonPropertyName("cd_key")] public string? CdKey { get; init; }
}

public sealed record GamePrePatchInfo
{

    [JsonPropertyName("version")] public string? Version { get; init; }

    [JsonPropertyName("package_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long PackageSize { get; init; }

    [JsonPropertyName("total_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long TotalSize { get; init; }

    [JsonPropertyName("patches")] public IReadOnlyList<PackInfo>? Patches { get; init; }

    [JsonPropertyName("file_path")] public string? FilePath { get; init; }
}

public sealed record PackInfo
{

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("md5")] public string? Md5 { get; init; }

    [JsonPropertyName("package_size")]
    [JsonConverter(typeof(Int64StringConverter))]
    public long PackageSize { get; init; }
}
