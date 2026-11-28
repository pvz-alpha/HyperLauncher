using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

public static class GameVersionMcpTools
{
    private static readonly JsonElement SearchInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64},"query":{"type":"string","description":"Case-insensitive filename, trailing path suffix, or path substring to match in the released version's game_files manifest (plain text, no wildcards; for example, 'GameAssembly.dll' or 'Endfield_Data/Plugins').","minLength":1,"maxLength":512},"limit":{"type":"integer","description":"Maximum number of matching files to return (1-100, default 20).","minimum":1,"maximum":100}},"required":["app_code","query"],"additionalProperties":false}
        """);

    private static readonly JsonElement FileInput = JsonMcpTool.ParseSchema("""
        {"type":"object","properties":{"app_code":{"type":"string","description":"Canonical game app_code from list_games.","minLength":1,"maxLength":64},"file_path":{"type":"string","description":"Exact relative path from the released version's game_files manifest (preferred), or a filename / trailing path suffix such as 'GameAssembly.dll' when the directory is unknown.","minLength":1,"maxLength":1024}},"required":["app_code","file_path"],"additionalProperties":false}
        """);

    private static readonly ToolAnnotations ReadRemote = new() { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = true };

    public static IReadOnlyList<McpServerTool> Create(IGameCatalogService catalog, IGameRegistry registry,
        ISettingsService settings, LiveGameContentResolver content)
    {
        var reader = new VersionReader(catalog, registry, settings, content);
        return
        [
            GameMcpTools.ForGame("get_game_versions",
                "Fetch official version and download metadata for a game under the active publisher and channel (works for both installed and uninstalled games). Call list_games first to find app_code. Returns installed, latest, update, and pre-download versions, ZIP and volume download links, file-tree base URL, encrypted game_files manifest URL, and archive extraction passwords for pre-download or update volumes. When officially released and provided, update.cd_key is the extraction password for update.target_version; if only pre_download is present and update.cd_key is absent, no password has been published yet and you must not guess it. For individual game files inside the encrypted game_files manifest, use search_game_files and get_game_file_download. Signed links may expire; query again for fresh metadata.",
                ReadRemote, (appCode, _, token) => reader.ReadVersionsAsync(appCode, token)),
            new JsonMcpTool(new Tool
            {
                Name = "search_game_files",
                Description = "Search files inside a game's current released version game_files manifest by filename, trailing path suffix, or path substring (case-insensitive). Call list_games first to find app_code. Works even when the game is not installed locally. Use this to locate exact relative paths (for example, 'GameAssembly.dll' or files in a subfolder), then pass an exact path to get_game_file_download for its official direct download URL.",
                InputSchema = SearchInput,
                Annotations = ReadRemote,
            }, (arguments, token) => ParseAndSearch(reader, arguments, token)),
            new JsonMcpTool(new Tool
            {
                Name = "get_game_file_download",
                Description = "Get the official direct URL, size, and MD5 for one file from the game's current released version. Call list_games first to find app_code. Pass the exact relative file_path or a filename such as 'GameAssembly.dll'. An exact path takes precedence, and otherwise a filename or path suffix must match exactly one file. For ambiguous results, choose an exact path from the returned matches. Use search_game_files for partial names or to list all matches across directories. Works for installed and uninstalled games.",
                InputSchema = FileInput,
                Annotations = ReadRemote,
            }, (arguments, token) => ParseAndDownload(reader, arguments, token)),
        ];
    }

    private static ValueTask<CallToolResult> ParseAndSearch(
        VersionReader reader,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        if (arguments is not { Count: 2 or 3 } ||
            !arguments.TryGetValue("app_code", out var code) ||
            GameMcpTools.ReadString(code, 64) is not { } appCode ||
            !arguments.TryGetValue("query", out var rawQuery) ||
            GameMcpTools.ReadString(rawQuery, 512) is not { } queryText)
        {
            return ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments",
                "Provide app_code from list_games, a non-empty query string, and an optional integer limit (1-100)."));
        }

        var limit = GameManifestFileLookup.DefaultSearchLimit;
        if (arguments.Count == 3)
        {
            if (!arguments.TryGetValue("limit", out var limitValue) ||
                limitValue.ValueKind != JsonValueKind.Number ||
                !limitValue.TryGetInt32(out limit) ||
                limit is < 1 or > GameManifestFileLookup.MaxSearchLimit)
            {
                return ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments",
                    $"limit must be an integer between 1 and {GameManifestFileLookup.MaxSearchLimit}, with no extra arguments."));
            }
        }

        if (!GameManifestFileLookup.TryNormalizeQuery(queryText, out var normalizedQuery, out var queryError))
            return ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments", queryError!));

        return reader.SearchFilesAsync(appCode, normalizedQuery, limit, token);
    }

    private static ValueTask<CallToolResult> ParseAndDownload(
        VersionReader reader,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        if (arguments is not { Count: 2 } ||
            !arguments.TryGetValue("app_code", out var code) ||
            GameMcpTools.ReadString(code, 64) is not { } appCode ||
            !arguments.TryGetValue("file_path", out var path) ||
            GameMcpTools.ReadString(path, 1024) is not { } relative ||
            !PathSafety.TryNormalise(relative, out var filePath, out _))
        {
            return ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments",
                "Provide an app_code from list_games and a relative manifest path or filename (such as 'GameAssembly.dll'), not an absolute local path or '..'."));
        }

        return reader.ReadFileDownloadAsync(appCode, filePath, token);
    }

    private sealed class VersionReader(IGameCatalogService catalog, IGameRegistry registry,
        ISettingsService settings, LiveGameContentResolver content)
    {
        public async ValueTask<CallToolResult> ReadVersionsAsync(string appCode, CancellationToken token) =>
            await LoadBuildAsync(appCode, forceRefresh: true, token).ConfigureAwait(false) switch
            {
                BuildContext buildContext => JsonMcpTool.Result(
                    McpGameVersions.From(buildContext.AppCode, McpPublisher.Name(buildContext.Publisher),
                        buildContext.Installed, buildContext.Build, buildContext.FileBase),
                    GameVersionMcpJsonContext.Default.McpGameVersions),
                CallToolResult error => error,
            };

        public async ValueTask<CallToolResult> SearchFilesAsync(
            string appCode, string normalizedQuery, int limit, CancellationToken token) =>
            await LoadManifestAsync(appCode, token).ConfigureAwait(false) switch
            {
                CallToolResult error => error,
                ManifestContext manifestContext => FormatSearchResult(manifestContext, normalizedQuery, limit),
            };

        private static CallToolResult FormatSearchResult(
            ManifestContext manifestContext, string normalizedQuery, int limit)
        {

            var publisherName = McpPublisher.Name(manifestContext.Publisher);
            var (totalMatches, truncated, matches) = GameManifestFileLookup.Search(
                manifestContext.Manifest, normalizedQuery, limit);

            var nextStep = totalMatches switch
            {
                0 => $"No file matched '{normalizedQuery}' in the released version '{manifestContext.Version}' manifest for publisher '{publisherName}'. Try a shorter filename fragment or extension with search_game_files, verify the spelling, or check get_game_versions and get_launcher_settings if the file belongs to another publisher or channel.",
                1 => $"Found 1 matching file. Call get_game_file_download with app_code '{manifestContext.AppCode}' and file_path '{matches[0].Path}' to get its official direct download URL.",
                _ when truncated => $"Found {totalMatches} matching files (showing top {matches.Length}). Narrow query with a directory segment or increase limit (up to {GameManifestFileLookup.MaxSearchLimit}), then call get_game_file_download with one exact file_path.",
                _ => $"Found {totalMatches} matching files. Choose the target relative path (or ask the user to disambiguate if multiple files share the same filename), then call get_game_file_download with that exact file_path.",
            };

            var payload = new McpGameFileSearchResult(
                manifestContext.AppCode,
                publisherName,
                manifestContext.Version,
                normalizedQuery,
                totalMatches,
                truncated,
                matches,
                nextStep);
            return JsonMcpTool.Result(payload, GameVersionMcpJsonContext.Default.McpGameFileSearchResult);
        }

        public async ValueTask<CallToolResult> ReadFileDownloadAsync(
            string appCode, string normalizedPath, CancellationToken token) =>
            await LoadManifestAsync(appCode, token).ConfigureAwait(false) switch
            {
                CallToolResult error => error,
                ManifestContext manifestContext => ResolveFileDownload(manifestContext, normalizedPath),
            };

        private static CallToolResult ResolveFileDownload(ManifestContext manifestContext, string normalizedPath)
        {

            var publisherName = McpPublisher.Name(manifestContext.Publisher);
            return GameManifestFileLookup.ResolveForDownload(manifestContext.Manifest, normalizedPath) switch
            {
                ManifestFileResolution.Found(var file) => JsonMcpTool.Result(
                    new McpGameFileDownload(
                        manifestContext.AppCode,
                        publisherName,
                        manifestContext.Version,
                        file.Path,
                        CdnUrlBuilder.Combine(manifestContext.FileBase, file.Path).AbsoluteUri,
                        file.Size,
                        file.Md5),
                    GameVersionMcpJsonContext.Default.McpGameFileDownload),

                ManifestFileResolution.Ambiguous(var total, var truncated, var matches) => JsonMcpTool.Result(
                    new McpGameFileLookupFailure(
                        "ambiguous_file",
                        $"Multiple files ({total}) in the released version '{manifestContext.Version}' manifest match '{normalizedPath}'.",
                        manifestContext.AppCode,
                        publisherName,
                        manifestContext.Version,
                        normalizedPath,
                        total,
                        truncated,
                        matches,
                        Suggestions: null,
                        NextStep: "Retry get_game_file_download with one of the exact relative paths from matches (or ask the user which directory they want). Use search_game_files to inspect more matches or filter by directory."),
                    GameVersionMcpJsonContext.Default.McpGameFileLookupFailure,
                    isError: true),

                ManifestFileResolution.NotFound(var suggestions) => JsonMcpTool.Result(
                    new McpGameFileLookupFailure(
                        "file_not_found",
                        $"No file matched '{normalizedPath}' in the released version '{manifestContext.Version}' manifest for publisher '{publisherName}'.",
                        manifestContext.AppCode,
                        publisherName,
                        manifestContext.Version,
                        normalizedPath,
                        TotalMatches: 0,
                        Truncated: null,
                        Matches: null,
                        Suggestions: suggestions.Length > 0 ? suggestions : null,
                        NextStep: suggestions.Length > 0
                            ? "Check the close matches in suggestions and retry get_game_file_download with an exact path, or call search_game_files with a broader keyword to inspect the manifest."
                            : "Call search_game_files with a shorter filename fragment or extension, verify the spelling, or check get_game_versions and get_launcher_settings if the file belongs to another publisher or channel."),
                    GameVersionMcpJsonContext.Default.McpGameFileLookupFailure,
                    isError: true),
            };
        }

        private async ValueTask<McpLoadResult<BuildContext>> LoadBuildAsync(
            string appCode, bool forceRefresh, CancellationToken token)
        {
            if (catalog.Find(appCode) is not { } game)
                return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.");

            appCode = game.AppCode;
            var publisher = settings.Launcher.Publisher;
            var installed = registry.Find(appCode);
            var build = forceRefresh
                ? await content.RefreshBuildAsync(appCode, token).ConfigureAwait(false)
                : await content.GetBuildAsync(appCode, token).ConfigureAwait(false);
            if (!IsCurrent(appCode, publisher, installed)) return StateChanged();
            if (build is null)
                return JsonMcpTool.Error("version_unavailable", "The official service did not return version information.");

            var version = content.ToVersionInfo(build);
            var fileBase = version?.FileUrlPrefix is { UserInfo.Length: 0 } prefix ? prefix : null;
            return new BuildContext(appCode, publisher, installed, build, version, fileBase);
        }

        private async ValueTask<McpLoadResult<ManifestContext>> LoadManifestAsync(
            string appCode, CancellationToken token) =>
            await LoadBuildAsync(appCode, forceRefresh: false, token).ConfigureAwait(false) switch
            {
                CallToolResult error => error,
                BuildContext buildContext => await LoadManifestCoreAsync(buildContext, token).ConfigureAwait(false),
            };

        private async ValueTask<McpLoadResult<ManifestContext>> LoadManifestCoreAsync(
            BuildContext buildContext, CancellationToken token)
        {

            if (buildContext.Version is not { } version || buildContext.FileBase is not { } fileBase)
                return JsonMcpTool.Error("manifest_unavailable", "The released version has no downloadable file manifest.");

            var manifest = await content.GetManifestAsync(version, token).ConfigureAwait(false);
            if (!IsCurrent(buildContext.AppCode, buildContext.Publisher, buildContext.Installed))
                return StateChanged();
            if (manifest is null)
                return JsonMcpTool.Error("manifest_unavailable", "The released version's file manifest could not be read.");

            return new ManifestContext(buildContext.AppCode, buildContext.Publisher, version.Version, fileBase, manifest);
        }

        private bool IsCurrent(string appCode, LauncherRegion publisher, InstalledGame? expected) =>
            settings.Launcher.Publisher == publisher && catalog.Find(appCode) is not null &&
            (registry.Find(appCode), expected) switch
            {
                (null, null) => true,
                ({ } current, { } installation) => current.HasSameIdentity(installation),
                _ => false,
            };

        private static CallToolResult StateChanged() =>
            JsonMcpTool.Error("state_changed", "The publisher or active installation changed. Query list_games again.");

        private readonly record struct BuildContext(
            string AppCode,
            LauncherRegion Publisher,
            InstalledGame? Installed,
            GameBuild Build,
            HyperSDK.Orchestration.GameVersionInfo? Version,
            Uri? FileBase);

        private readonly record struct ManifestContext(
            string AppCode,
            LauncherRegion Publisher,
            string Version,
            Uri FileBase,
            GameManifest Manifest);
    }
}
