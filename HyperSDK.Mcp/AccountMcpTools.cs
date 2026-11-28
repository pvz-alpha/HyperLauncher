using System.Text.Json.Serialization;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Games;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperSDK.Mcp;

public sealed class AccountMcpTools(
    BootstrapContext bootstrap,
    ISettingsService settings,
    Func<LauncherRegion, IAccountService?> accountFor,
    IGameCatalogService catalog,
    IContentService content)
{
    private static readonly ToolAnnotations ReadRemote = new() { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = true };
    private int _signingOut;

    public bool IsSigningOut => Volatile.Read(ref _signingOut) != 0;

    public IReadOnlyList<McpServerTool> Create(
        McpToolDispatch? dispatch = null,
        Func<bool>? isSignInDialogOpen = null,
        Func<bool>? isSignOutBlocked = null) =>
    [
        WithoutArguments("get_account_status",
            "Get the sign-in status, account availability, sign-in dialog state, account ID, and nickname for the active publisher.",
            new ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true, OpenWorldHint = false },
            _ => ValueTask.FromResult(JsonMcpTool.Result(ReadStatus(isSignInDialogOpen?.Invoke() == true),
                AccountMcpJsonContext.Default.McpAccountStatus)), dispatch),
        WithoutArguments("sign_out",
            "Sign out of the active publisher's account. Does not affect the other publisher's saved session.",
            new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false },
            token => SignOutAsync(isSignOutBlocked, token), dispatch),
        GameMcpTools.ForGame("get_game_roles",
            "List the signed-in account's characters for app_code from list_games under the active publisher, including UID, role ID, nickname, and server. Requires an active sign-in.",
            ReadRemote, (appCode, _, token) => QueryAsync(appCode, ReadRolesAsync, token), dispatch: dispatch),
        GameMcpTools.ForGame("get_game_dashboard",
            "Get character dashboard stats (such as level, Sanity, and daily/weekly mission progress) for a supported game (app_code from list_games) under the active publisher. Requires sign-in; GRYPHLINE also requires a bound character. To show or hide the dashboard panel in the launcher window, use set_character_panel_visibility.",
            ReadRemote, (appCode, _, token) => QueryAsync(appCode, ReadDashboardAsync, token), dispatch: dispatch),
    ];

    private IAccountService? AccountFor(LauncherRegion publisher) =>
        bootstrap.Channel == LauncherChannel.Official ? accountFor(publisher) : null;

    private McpAccountStatus ReadStatus(bool signInDialogOpen)
    {
        var publisher = settings.Launcher.Publisher;
        var account = AccountFor(publisher);
        var user = account?.CurrentUser is { IsSignedIn: true } signedIn ? signedIn : null;
        return new(McpPublisher.Name(publisher), account is not null, user is not null,
            signInDialogOpen, user?.UserId, user?.NickName);
    }

    private async ValueTask<CallToolResult> SignOutAsync(Func<bool>? isBlocked, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (AccountFor(settings.Launcher.Publisher) is not { } account) return AccountUnavailable();
        if (isBlocked?.Invoke() == true || Interlocked.CompareExchange(ref _signingOut, 1, 0) != 0)
            return JsonMcpTool.Error("busy", "The launcher has an account action or dialog open.");

        try
        {
            // 固定注销目标，在进入账号锁前响应取消，进入后由 SDK 按原子边界完成会话清理。
            await account.SignOutAsync(token).ConfigureAwait(false);
            return JsonMcpTool.Result(new McpOperationResult("ok"));
        }
        finally
        {
            Volatile.Write(ref _signingOut, 0);
        }
    }

    private async ValueTask<CallToolResult> QueryAsync(
        string appCode, Func<CharacterContext, CancellationToken, Task<CallToolResult>> query, CancellationToken token)
    {
        var launcher = settings.Launcher;
        var publisher = launcher.Publisher;
        if (AccountFor(publisher) is not { } account) return AccountUnavailable();
        if (catalog.Find(appCode) is not { } game)
            return JsonMcpTool.Error("game_not_found", "Use an app_code returned by list_games.");
        if (KnownGames.PublisherAppCode(game.AppCode, publisher) is null)
            return JsonMcpTool.Error("unavailable", "This game is unavailable for the active publisher.");
        if (account.CurrentUser is not { IsSignedIn: true, Token.Length: > 0 } user)
            return JsonMcpTool.Error("sign_in_required", "Sign in to the active publisher before querying character data.");

        var binding = GameDashboard.FindBinding(launcher, user, game.AppCode);
        var result = await query(new(game, publisher, binding), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        // 响应可能在切换发行方、账号或绑定角色后才返回。
        var current = settings.Launcher;
        if (current.Publisher != publisher || account.CurrentUser is not { IsSignedIn: true } active ||
            active.UserId != user.UserId || active.Token != user.Token ||
            GameDashboard.FindBinding(current, active, game.AppCode) != binding)
            return JsonMcpTool.Error("state_changed", "The active account or role changed. Query again.");

        return result;
    }

    private async Task<CallToolResult> ReadRolesAsync(CharacterContext context, CancellationToken token)
    {
        var roles = await content.LoadGameAccountsAsync(context.Game.AppCode, token).ConfigureAwait(false);
        return roles is null
            ? JsonMcpTool.Error("load_failed", "The game character list could not be loaded.")
            : JsonMcpTool.Result(new McpGameRoles(context.Game.AppCode, McpPublisher.Name(context.Publisher), roles),
                AccountMcpJsonContext.Default.McpGameRoles);
    }

    private async Task<CallToolResult> ReadDashboardAsync(CharacterContext context, CancellationToken token)
    {
        if (!GameDashboard.IsSupported(context.Game.AppCode, context.Game.Theme))
            return JsonMcpTool.Error("dashboard_unavailable", "This game has no character dashboard.");
        if (context.Publisher == LauncherRegion.Global && context.Binding is null)
            return JsonMcpTool.Error("role_binding_required", "Bind a character before querying the dashboard.");

        var result = await content.LoadDashboardAsync(context.Game.AppCode, GameDashboard.ForRequest(context.Binding), token)
            .ConfigureAwait(false);
        return result is null
            ? JsonMcpTool.Error("load_failed", "The game dashboard could not be loaded.")
            : JsonMcpTool.Result(new McpGameDashboard(context.Game.AppCode, McpPublisher.Name(context.Publisher),
                    result.HasDashboard, result.HasDashboard ? result : null), AccountMcpJsonContext.Default.McpGameDashboard);
    }

    private static JsonMcpTool WithoutArguments(string name, string description, ToolAnnotations annotations,
        Func<CancellationToken, ValueTask<CallToolResult>> invoke, McpToolDispatch? dispatch) =>
        new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = annotations,
        }, (arguments, token) => arguments is { Count: > 0 }
            ? ValueTask.FromResult(JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments."))
            : invoke(token), dispatch);

    private static CallToolResult AccountUnavailable() =>
        JsonMcpTool.Error("unavailable", "Account access is unavailable in this launcher channel.");

    private readonly record struct CharacterContext(Game Game, LauncherRegion Publisher, GameRoleBinding? Binding);
}

internal sealed record McpAccountStatus(
    string Publisher, bool Available, bool SignedIn, bool SignInDialogOpen, string? AccountId, string? Nickname);
internal sealed record McpGameRoles(string AppCode, string Publisher, IReadOnlyList<GameAccount> Roles);
internal sealed record McpGameDashboard(string AppCode, string Publisher, bool HasCharacter, GetKanbanResponse? Dashboard);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpAccountStatus))]
[JsonSerializable(typeof(McpGameRoles))]
[JsonSerializable(typeof(McpGameDashboard))]
internal sealed partial class AccountMcpJsonContext : JsonSerializerContext;
