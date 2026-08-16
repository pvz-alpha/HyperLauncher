using System.Text;
using System.Text.Json;

namespace HyperSDK.Api;

public static class LauncherApiSelfTest
{

    public static readonly string[] DefaultAppCodes =
    [
        "abyezz16bplucfyt",
        "6LL0KJuqHBVz33WK",
        "GzD1CpaWgmSq1wew",
        "Vp2jukCCSUGztqli",
    ];

    public static async Task<string> RunAsync(
        IReadOnlyList<string>? appCodes = null,
        LauncherApiOptions? options = null,
        TextWriter? output = null,
        CancellationToken cancellationToken = default)
    {
        var codes = appCodes is { Count: > 0 } ? appCodes : DefaultAppCodes;
        var effective = options ?? LauncherApiOptions.Default;
        var writer = output ?? Console.Out;
        var transcript = new StringBuilder();

        void Line(string text = "")
        {
            transcript.AppendLine(text);
            writer.WriteLine(text);
        }

        using var http = LauncherHttpClientFactory.Create(effective);
        var cache = new MemoryResponseCache();
        var client = new LauncherApiClient(http, effective, cache);

        Line($"host          : {effective.BaseAddress}");
        Line($"language      : {effective.Language}");
        Line($"channel       : {effective.EffectiveChannel}/{effective.EffectiveSubChannel}");
        Line($"credentials   : none (signed out: {!client.IsSignedIn})");
        Line($"app codes     : {string.Join(", ", codes)}");
        Line();

        foreach (var appCode in codes)
        {
            Line($"── POST {LauncherApiClient.BatchProxyPath}  ×6 kinds  appcode={appCode} ──");
            try
            {
                var content = await client.GetMainContentAsync(appCode, CacheMode.Default, cancellationToken)
                    .ConfigureAwait(false);

                var key = ResponseCacheKeys.Content(effective.CommonRequest(appCode), ProxyKindNames.MainPageKinds);
                var raw = await cache.GetAsync(key, cancellationToken).ConfigureAwait(false);

                Line($"  raw   : {Abbreviate(raw)}");
                Line($"  cache : {key}");
                Summarise(content, Line);
            }
            catch (LauncherApiException ex)
            {
                Line($"  FAILED: code={ex.Code} reason={ex.Reason} status={ex.StatusCode?.ToString() ?? "-"}");
                Line($"          {ex.Message}");
            }

            Line();
        }

        Line($"── POST {LauncherApiClient.BatchProxyPath}  ×{codes.Count} get_game_image ──");
        try
        {
            var images = await client.GetGameImagesAsync(codes, CacheMode.Default, cancellationToken)
                .ConfigureAwait(false);

            var rawImages = await cache
                .GetAsync(ResponseCacheKeys.GameImageList(codes, effective.CommonRequest(codes[0])), cancellationToken)
                .ConfigureAwait(false);

            Line($"  raw   : {Abbreviate(rawImages)}");
            foreach (var entry in images)
            {
                Line($"  {entry.AppCode,-18} bg={Describe(entry.BackgroundUri)} cover={Describe(entry.CoverUri)}");
            }
        }
        catch (LauncherApiException ex)
        {
            Line($"  FAILED: code={ex.Code} reason={ex.Reason}");
        }

        Line();

        Line("── cache replay (no network) ──");
        var replay = await client.GetMainContentAsync(codes[0], CacheMode.Default, cancellationToken).ConfigureAwait(false);
        Line($"  from_cache={replay.FromCache}  entries={cache.Count}");
        var miss = await client.GetMainContentAsync("no-such-appcode", CacheMode.CacheOnly, cancellationToken).ConfigureAwait(false);
        Line($"  cache_only miss → empty={ReferenceEquals(miss, MainContent.Empty)} from_cache={miss.FromCache}");
        Line();

        Line("── sign-in gating (nothing is sent) ──");
        await ExpectSignInRequiredAsync("get_kanban",
            () => client.GetKanbanAsync(new GetKanbanRequest { GameAppCode = codes[0] }, cancellationToken), Line)
            .ConfigureAwait(false);
        await ExpectSignInRequiredAsync("get_game_account_list",
            () => client.GetGameAccountListAsync(codes[0], cancellationToken), Line)
            .ConfigureAwait(false);
        await ExpectSignInRequiredAsync("get_survey_pot",
            () => client.GetSurveyPotAsync(codes[0], 0, cancellationToken), Line)
            .ConfigureAwait(false);
        Line();

        Line("── error envelope (unknown kind, whole batch rejected) ──");
        try
        {
            await client.SendBatchAsync(
                new BatchProxyRequest { ProxyRequests = [new ProxyRequest { Kind = "get_nonexistent" }] },
                cancellationToken).ConfigureAwait(false);
            Line("  UNEXPECTED: the server accepted an unknown kind.");
        }
        catch (LauncherApiException ex)
        {
            Line($"  code={ex.Code} reason={ex.Reason} status={(int?)ex.StatusCode} transient={ex.IsTransient}");
            Line($"  {ex.Message}");
        }

        Line();
        CheckFixtures(Line);

        return transcript.ToString();
    }

    public static void CheckFixtures(Action<string> line)
    {
        ArgumentNullException.ThrowIfNull(line);

        line("── offline fixture decode (populated payloads) ──");

        var batch = JsonSerializer.Deserialize(
            PopulatedBatchFixture, ApiJsonContext.Default.BatchProxyResponse);
        var content = MainContent.From(batch);

        var sidebar = content.Sidebars[0];
        line($"  sidebar[0]     : media={sidebar.Media} display={sidebar.DisplayType} need_token={sidebar.NeedToken} labels={sidebar.SidebarLabelsOrEmpty.Count} pic={sidebar.Pic?.Url}");
        line($"  banner[0]      : id={content.Banners[0].Id} need_token={content.Banners[0].NeedToken} url={content.Banners[0].Url}");

        var announcement = content.AnnouncementTabs[0].AnnouncementsOrEmpty[0];
        line($"  announce[0]    : tab={content.AnnouncementTabs[0].TabName} pin={announcement.Pin} starts_at={announcement.StartsAt:u} \"{announcement.Content}\"");
        line($"  single_ent     : has_art={content.SingleEnt?.SingleEnt?.HasContent} hover={content.SingleEnt?.SingleEnt?.ButtonHoverUrl}");
        line($"  main_bg_image  : video={content.MainBackgroundImage?.MainBackgroundImage?.VideoUrl}");
        line($"  url_config     : survey={content.UrlConfig?.SurveyUrl} payment={content.UrlConfig?.PaymentUrl}");
        line($"  game_image     : bg={content.GameImage?.Background} cover={content.GameImage?.Cover}");
        line($"  image URLs     : {content.Images.PreloadOrder.Count} resolved, video={content.Images.BackgroundVideo}");

        var kanban = JsonSerializer.Deserialize(
            BeyondKanbanFixture, ApiJsonContext.Default.GetKanbanResponse);
        line($"  kanban(beyond) : biz={kanban?.BizCode} poll={kanban?.PollInterval} nick={kanban?.BeyondKanban?.Nickname} ap={kanban?.BeyondKanban?.Ap?.Current}/{kanban?.BeyondKanban?.Ap?.Max} full_at={kanban?.BeyondKanban?.Ap?.CompleteRecoveryAt:u} lvl={kanban?.BeyondKanban?.Level?.Current}/{kanban?.BeyondKanban?.Level?.MaxLevel}");

        var ark = JsonSerializer.Deserialize(
            ArkKanbanFixture, ApiJsonContext.Default.GetKanbanResponse);
        line($"  kanban(ark)    : biz={ark?.BizCode} lvl={ark?.ArkKanban?.Level} daily={ark?.ArkKanban?.TaskInfo?.Daily?.Current}/{ark?.ArkKanban?.TaskInfo?.Daily?.Max} recruit={ark?.ArkKanban?.ExtendGamePlayInfo?.Recruit?.Current} stage={ark?.ArkKanban?.ExtendGamePlayInfo?.MainStageProgress}");

        var accounts = JsonSerializer.Deserialize(
            GameAccountListFixture, ApiJsonContext.Default.GetGameAccountListResponse);
        line($"  accounts       : {accounts?.GameAccountsOrEmpty.Count} → {accounts?.GameAccountsOrEmpty[0].Nickname} @ {accounts?.GameAccountsOrEmpty[0].ServerName}");

        var survey = JsonSerializer.Deserialize(
            SurveyPotFixture, ApiJsonContext.Default.GetSurveyPotResponse);
        line($"  survey_pot     : update_time={survey?.UpdateTime} has={survey?.HasSurvey} newer_than_0={survey?.IsNewerThan(0)}");

        var missing = JsonSerializer.Deserialize(
            "{\"proxy_rsps\":[{\"kind\":\"get_sidebar\"}]}", ApiJsonContext.Default.BatchProxyResponse);
        var empty = MainContent.From(missing);
        line($"  kind-only rsp  : sidebar={empty.Sidebar is null} sidebars={empty.Sidebars.Count} banners={empty.Banners.Count}");
    }

    private const string PopulatedBatchFixture = """
    {"proxy_rsps":[
      {"kind":"get_sidebar","get_sidebar_rsp":{"sidebars":[
        {"media":"Bilibili","display_type":"DisplayType_GRID","jump_url":"https://example.invalid/bili",
         "need_token":"true","pic":{"url":"https://example.invalid/qr.png","description":"scan me"},
         "sidebar_labels":[{"content":"live","jump_url":"https://example.invalid/live","pic_url":"https://example.invalid/t.png"}]}]}},
      {"kind":"get_single_ent","get_single_ent_rsp":{"single_ent":{
         "version_url":"https://example.invalid/ver.webp","button_url":"https://example.invalid/btn.webp",
         "button_hover_url":"https://example.invalid/btn_h.webp","jump_url":"https://example.invalid/go","need_token":1}}},
      {"kind":"get_main_bg_image","get_main_bg_image_rsp":{"main_bg_image":{
         "url":"https://example.invalid/bg.webp","video_url":"https://example.invalid/bg.mp4"}}},
      {"kind":"get_banner","get_banner_rsp":{"data_version":"v7","banners":[
         {"id":"1001","url":"https://example.invalid/b1.webp","jump_url":"https://example.invalid/j1","need_token":false}]}},
      {"kind":"get_announcement","get_announcement_rsp":{"tabs":[
         {"tab_id":"notice","tabName":"公告","announcements":[
           {"content":"停机更新公告","jump_url":"https://example.invalid/n1","start_ts":"1770000000000","need_token":false,"pin":1}]}]}},
      {"kind":"get_url_config","get_url_config_rsp":{"survey_url":"https://example.invalid/survey","payment_url":"https://example.invalid/pay"}},
      {"kind":"get_game_image","get_game_image_rsp":{"bg":"https://example.invalid/all_bg.webp","cover":"https://example.invalid/cover.webp"}}
    ]}
    """;

    private const string BeyondKanbanFixture = """
    {"biz_code":"beyond_kanban","poll_interval":10,"beyond_kanban":{
      "uid":"90001","role_id":"r1","nickname":"管理员",
      "ap":{"current":120,"max":240,"complete_recovery_time":1770000000},
      "level":{"cur":42,"max_level":60},"bp_level":{"cur":7,"max_level":50},
      "daily_task_info":{"activity":80,"complete_count":3},"weekly_task_info":{"cur":2,"max":5}}}
    """;

    private const string ArkKanbanFixture = """
    {"biz_code":"arknights_kanban","ark_kanban":{
      "uid":"80001","role_id":"r2","nickname":"博士","level":120,
      "ap":{"current":90,"max":135,"complete_recovery_time":1770003600},
      "task_info":{"daily":{"current":3,"max":5},"weekly":{"current":1,"max":8}},
      "extend_game_play_info":{"recruit":{"current":2,"max":4},"campaign_info":{"current":0,"max":3},
        "tower_info":{"current":1,"max":2},"main_stage_progress":"14-21"}}}
    """;

    private const string GameAccountListFixture = """
    {"GameAccounts":[{"uid":"90001","role_id":"r1","nickname":"管理员","server_name":"官服"}]}
    """;

    private const string SurveyPotFixture = """{"updateTime":"1770000123"}""";

    private static async Task ExpectSignInRequiredAsync(string label, Func<Task> call, Action<string> line)
    {
        try
        {
            await call().ConfigureAwait(false);
            line($"  {label,-22} UNEXPECTED: the call was attempted without a token.");
        }
        catch (LauncherApiException ex) when (ex.RequiresSignIn)
        {
            line($"  {label,-22} refused locally: code={ex.Code} reason={ex.Reason}");
        }
    }

    private static void Summarise(MainContent content, Action<string> line)
    {
        line($"  sidebar        : {Section(content.Sidebar)}  items={content.Sidebars.Count}");
        line($"  single_ent     : {Section(content.SingleEnt)}  art={content.SingleEnt?.SingleEnt?.HasContent == true}");
        line($"  main_bg_image  : {Section(content.MainBackgroundImage)}");
        line($"  banner         : {Section(content.Banner)}  banners={content.Banners.Count}  data_version=\"{content.Banner?.DataVersion}\"");
        line($"  announcement   : {Section(content.Announcement)}  tabs={content.AnnouncementTabs.Count}");
        line($"  url_config     : {Section(content.UrlConfig)}  survey={content.UrlConfig?.SurveyUrl ?? "-"}  payment={content.UrlConfig?.PaymentUrl ?? "-"}");

        var images = content.Images;
        line($"  image URLs     : {images.PreloadOrder.Count}");
        foreach (var uri in images.PreloadOrder) line($"                   {uri}");
    }

    private static string Section(object? value) => value is null ? "absent" : "present";

    private static string Describe(Uri? uri) => uri?.ToString() ?? "-";

    private static string Abbreviate(string? json, int max = 400)
    {
        if (string.IsNullOrEmpty(json)) return "(nothing cached)";
        return json.Length <= max ? json : string.Concat(json.AsSpan(0, max), $"… (+{json.Length - max} chars)");
    }
}
