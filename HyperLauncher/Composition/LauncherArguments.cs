using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Web;
using HyperSDK.Games;

namespace HyperLauncher.Composition;

internal readonly record struct LauncherArguments(string? AppCode, int Reason, bool RegisterLinks)
{
    public const string LinkScheme = "hyperlauncher";
    private const string GameName = "--game";
    private const string ReasonName = "--reason";

    private static readonly Option<string[]> GameOption = Option(GameName);
    private static readonly Option<string[]> ReasonOption = Option(ReasonName);
    private static readonly Option<bool> RegisterLinksOption = new("--register-links");
    private static readonly Argument<string?> LinkArgument = new("uri") { Arity = ArgumentArity.ZeroOrOne };
    private static readonly Command Command = new("HyperLauncher")
    {
        TreatUnmatchedTokensAsErrors = false,
        Options = { GameOption, ReasonOption, RegisterLinksOption },
        Arguments = { LinkArgument },
    };

    private static readonly ParserConfiguration Configuration = new()
    {
        EnablePosixBundling = false,
        ResponseFileTokenReplacer = null,
    };

    public static LauncherArguments Parse(string[] args)
    {
        var result = Command.Parse([.. args.Select(NormalizeOptionName)], Configuration);
        if (result.GetResult(LinkArgument)?.Tokens is [var link, ..] && TryReadLink(link.Value, out var appCode))
            return new(appCode, 6, false);

        // 缺少参数值时，解析结果仍保留其他有效选项。只消费解析器识别出的值。
        var game = KnownGames.ByIdentifier(LastValue(result.GetResult(GameOption)));
        var reason = int.TryParse(LastValue(result.GetResult(ReasonOption)), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 7 ? value : 0;
        var registerLinks = args.Length == 1 && result.Errors.Count == 0 && result.GetValue(RegisterLinksOption);
        return new(game?.AppCode, reason, registerLinks);
    }

    private static string? LastValue(OptionResult? option) =>
        option?.Tokens is [.., var token] ? token.Value : null;

    private static bool TryReadLink(string? raw, out string? appCode)
    {
        appCode = null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var link) ||
            link.Scheme is not (LinkScheme or "hypergryphlauncher-abyezz16bplucfyt" or "gryphlinklauncher-abyezz16bplucfyt") ||
            link.Host != "open" || link.UserInfo.Length > 0 || link.Port != -1) return false;

        appCode = KnownGames.ByIdentifier(HttpUtility.ParseQueryString(link.Query)["ta"])?.AppCode;
        return true;
    }

    private static Option<string[]> Option(string name) => new(name)
    {
        Arity = ArgumentArity.OneOrMore,
        AllowMultipleArgumentsPerToken = false,
    };

    private static string NormalizeOptionName(string arg)
    {
        var equals = arg.IndexOf('=');
        var name = equals < 0 ? arg.AsSpan() : arg.AsSpan(0, equals);
        foreach (var option in Command.Options)
        {
            if (name.Equals(option.Name, StringComparison.OrdinalIgnoreCase))
                return equals < 0 ? option.Name : string.Concat(option.Name, arg.AsSpan(equals));
        }
        return arg;
    }
}
