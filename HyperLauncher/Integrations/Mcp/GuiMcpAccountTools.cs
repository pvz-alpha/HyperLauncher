using System.Text.Json.Serialization;
using Avalonia.Threading;
using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Mcp;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpAccountTools(RegionalAccountService accounts, IDialogService dialogs, BootstrapContext bootstrap)
{
    private bool _signingOut;

    public IReadOnlyList<McpServerTool> Create() =>
    [
        Tool("get_account_status", "Get the sign-in status, account ID and nickname for the active publisher.",
            new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
            () => Task.FromResult(JsonMcpTool.Result(ReadStatus(), GuiMcpAccountJsonContext.Default.McpAccountStatus))),
        Tool("sign_in", "Open the active publisher's sign-in dialog in HyperLauncher. The user completes sign-in in that window.",
            new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
            () => Task.FromResult(SignIn())),
        Tool("sign_out", "Sign out of the active publisher's account in HyperLauncher.",
            new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false },
            SignOutAsync),
    ];

    private bool IsAvailable => bootstrap.Channel == LauncherChannel.Official;

    private McpAccountStatus ReadStatus()
    {
        var region = accounts.Region;
        var user = IsAvailable && accounts.ForRegion(region).CurrentUser is { IsSignedIn: true } signedIn
            ? signedIn : null;
        return new(region == LauncherRegion.Global ? "gryphline" : "hypergryph",
            IsAvailable, user is not null, dialogs.CurrentRequest is DialogRequest.Login,
            user?.UserId, user?.NickName);
    }

    private CallToolResult SignIn()
    {
        if (!IsAvailable) return Unavailable();
        if (_signingOut || dialogs.HasPendingConfirmation) return Busy();
        var region = accounts.Region;
        if (accounts.ForRegion(region).CurrentUser?.IsSignedIn == true)
            return JsonMcpTool.Result(new McpOperationResult("ok", "Already signed in for this publisher."));
        if (dialogs.CurrentRequest is { } dialog &&
            (dialog is not DialogRequest.Login login || login.Region is { } loginRegion && loginRegion != region))
            return Busy();
        if (GuiMcpOperations.GetWindow() is not { } window)
            return JsonMcpTool.Error("unavailable", "The launcher window is unavailable.");

        window.ShowAndActivate();
        if (dialogs.CurrentRequest is null) dialogs.Show(new DialogRequest.Login(region));
        return JsonMcpTool.Result(new McpOperationResult("accepted",
            "Complete sign-in in HyperLauncher and use get_account_status to check the result."));
    }

    private async Task<CallToolResult> SignOutAsync()
    {
        if (!IsAvailable) return Unavailable();
        if (_signingOut || dialogs.HasPendingConfirmation || dialogs.CurrentRequest is not null) return Busy();
        var account = accounts.Active;
        _signingOut = true;
        try
        {
            // 固定请求开始时的发行方，异步注销期间切换发行方也只会清除此会话。
            await account.SignOutAsync();
            return JsonMcpTool.Result(new McpOperationResult("ok"));
        }
        finally
        {
            _signingOut = false;
        }
    }

    private static McpServerTool Tool(string name, string description, ToolAnnotations annotations,
        Func<Task<CallToolResult>> callback) => new JsonMcpTool(new Tool
        {
            Name = name,
            Description = description,
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = annotations,
        }, async (arguments, token) => arguments is { Count: > 0 }
            ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.")
            : await await Dispatcher.UIThread.InvokeAsync(callback, DispatcherPriority.Background, token));

    private static CallToolResult Busy() => JsonMcpTool.Error("busy", "The launcher has an account action or dialog open.");

    private static CallToolResult Unavailable() => JsonMcpTool.Error("unavailable", "Account access is unavailable in this launcher channel.");
}

internal sealed record McpAccountStatus(
    string Publisher, bool Available, bool SignedIn, bool SignInDialogOpen, string? AccountId, string? Nickname);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpAccountStatus))]
internal sealed partial class GuiMcpAccountJsonContext : JsonSerializerContext;
