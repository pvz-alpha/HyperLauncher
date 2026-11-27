using Avalonia.Threading;
using ModelContextProtocol.Protocol;

namespace HyperLauncher.Integrations.Mcp;

internal static class GuiMcpDispatch
{
    public static async ValueTask<CallToolResult> InvokeAsync(
        Func<ValueTask<CallToolResult>> invoke, CancellationToken token) =>
        await await Dispatcher.UIThread.InvokeAsync(() => invoke().AsTask(), DispatcherPriority.Background, token);
}
