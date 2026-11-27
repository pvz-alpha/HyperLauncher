using HyperLauncher.Services.Accounts;
using HyperLauncher.Services.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Mcp;
using HyperSDK.Models;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HyperLauncher.Integrations.Mcp;

internal sealed class GuiMcpAccountTools(RegionalAccountService accounts, IDialogService dialogs,
    BootstrapContext bootstrap, AccountMcpTools shared)
{
    public IReadOnlyList<McpServerTool> Create() =>
    [
        .. shared.Create(GuiMcpDispatch.InvokeAsync,
            () => dialogs.CurrentRequest is DialogRequest.Login,
            () => dialogs.HasPendingConfirmation || dialogs.CurrentRequest is not null),
        new JsonMcpTool(new Tool
        {
            Name = "sign_in",
            Description = "Open the active publisher's sign-in dialog in HyperLauncher so the user can sign in interactively. Call get_account_status afterward to check whether sign-in completed.",
            InputSchema = JsonMcpTool.EmptyInput,
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true },
        }, (arguments, _) => ValueTask.FromResult(arguments is { Count: > 0 }
            ? JsonMcpTool.Error("invalid_arguments", "This tool takes no arguments.")
            : SignIn()), GuiMcpDispatch.InvokeAsync),
    ];

    private CallToolResult SignIn()
    {
        if (bootstrap.Channel != LauncherChannel.Official)
            return JsonMcpTool.Error("unavailable", "Account access is unavailable in this launcher channel.");
        if (shared.IsSigningOut || dialogs.HasPendingConfirmation) return Busy();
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

    private static CallToolResult Busy() => JsonMcpTool.Error("busy", "The launcher has an account action or dialog open.");
}
