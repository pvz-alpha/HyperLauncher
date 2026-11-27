using HyperSDK.Models;

namespace HyperLauncher.Mcp;

internal static class McpPublisher
{
    public static string Name(LauncherRegion publisher) => publisher == LauncherRegion.Global ? "gryphline" : "hypergryph";
}
