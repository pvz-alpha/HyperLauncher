using System.Text;
using HyperSDK.Models;

namespace HyperSDK.Games;

public sealed record GameLaunchRequest
{
    public required string ExecutablePath { get; init; }

    public string? Language { get; init; }

    public string? SubChannel { get; init; }

    public string? TrackingCode { get; init; }

    public RenderMode RenderMode { get; init; } = RenderMode.Vulkan;

    public string? AppCode { get; init; }

    public bool DeepProfiler { get; init; }

    public string? UserArguments { get; init; }

    public GameLaunchProfile Profile { get; init; } = GameLaunchProfile.Default;
}

public readonly record struct GameCommandLine(string Arguments, string FullCommandLine);

public static class GameCommandLineBuilder
{
    private static readonly System.Buffers.SearchValues<char> NeedsQuoting =
        System.Buffers.SearchValues.Create(" \t\n\v\"");

    public static GameCommandLine Build(GameLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExecutablePath);

        var profile = request.Profile;
        var arguments = new StringBuilder();

        // 参数顺序与官方启动模板一致，游戏端可能依赖该顺序。
        AppendSwitch(arguments, profile.LanguageSwitch, request.Language?.ToLowerInvariant());

        if (profile.AllowsRenderMode(request.AppCode))
            Append(arguments, profile.RenderModeSwitch(request.RenderMode));

        if (request.DeepProfiler) Append(arguments, profile.DeepProfilerSwitch);

        Append(arguments, Truncate(request.UserArguments?.Trim(), profile.MaxUserArgumentLength));

        AppendSwitch(arguments, profile.TrackingCodeSwitch, request.TrackingCode, profile.QuoteTrackingCode);
        AppendSwitch(arguments, profile.SubChannelSwitch, request.SubChannel);

        var argumentText = arguments.ToString();
        var full = argumentText.Length == 0
            ? Quote(request.ExecutablePath)
            : Quote(request.ExecutablePath) + ' ' + argumentText;

        return new GameCommandLine(argumentText, full);
    }

    // 按 CommandLineToArgvW 规则转义单个参数。
    public static string Quote(string value) => Quote(value, force: false);

    public static string Quote(string value, bool force)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (!force && value.Length > 0 && !value.AsSpan().ContainsAny(NeedsQuoting)) return value;

        var quoted = new StringBuilder(value.Length + 8);
        quoted.Append('"');

        var i = 0;
        while (i < value.Length)
        {
            var backslashes = 0;
            while (i < value.Length && value[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == value.Length)
            {
                // 末尾反斜杠必须加倍，否则会转义右引号。
                quoted.Append('\\', backslashes * 2);
                break;
            }

            if (value[i] == '"')
            {
                quoted.Append('\\', (backslashes * 2) + 1).Append('"');
            }
            else
            {
                quoted.Append('\\', backslashes).Append(value[i]);
            }

            i++;
        }

        quoted.Append('"');
        return quoted.ToString();
    }

    private static void AppendSwitch(StringBuilder arguments, string? template, string? value, bool forceQuote = false)
    {
        if (string.IsNullOrWhiteSpace(template) || string.IsNullOrWhiteSpace(value)) return;

        Append(arguments, string.Format(
            System.Globalization.CultureInfo.InvariantCulture, template, Quote(value, forceQuote)));
    }

    private static void Append(StringBuilder arguments, string? fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment)) return;
        if (arguments.Length > 0) arguments.Append(' ');
        arguments.Append(fragment);
    }

    // 官方启动器按字符数截断自定义参数。
    private static string? Truncate(string? value, int limit) =>
        value is null || limit <= 0 || value.Length <= limit ? value : value[..limit];
}
