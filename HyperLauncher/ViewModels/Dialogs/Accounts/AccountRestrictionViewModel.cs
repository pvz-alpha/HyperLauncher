using System.Globalization;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Dialogs.Accounts;

public sealed class AccountRestrictionViewModel(
    IDialogService dialogs,
    ILocalizationService localization,
    IAccountService account,
    AccountRestriction restriction) : DialogViewModelBase(dialogs, localization)
{
    private readonly AccountRestriction _restriction = restriction;

    public override string Title => S["hyperlauncher.login.restriction.title"];

    public string Description => _restriction.Kind switch
    {
        AccountRestrictionKind.DeletionPending => S["hyperlauncher.login.restriction.deletion"],
        AccountRestrictionKind.DeactivationPending => S["hyperlauncher.login.restriction.deactivation"],
        AccountRestrictionKind.Banned => S["hyperlauncher.login.restriction.banned"],
        _ => S["login.mgr.unknown_error"],
    };

    public bool CanRecover => _restriction.CanRecover;
    public string RecoveryLabel => S["hyperlauncher.login.restriction.recover"];
    public string DoneLabel => S["login.mgr.ok"];

    public string? Details
    {
        get
        {
            var banned = _restriction.Kind == AccountRestrictionKind.Banned;
            List<string> lines = [];
            if (!string.IsNullOrWhiteSpace(_restriction.Reason))
                lines.Add(Localization.Format("hyperlauncher.login.restriction.reason", _restriction.Reason));
            if (!banned && DateText(_restriction.StartTimestamp) is { } start)
                lines.Add(Localization.Format("hyperlauncher.login.restriction.requested_at", start));
            if (DateText(_restriction.EndTimestamp) is { } end)
                lines.Add(Localization.Format(
                    banned ? "hyperlauncher.login.restriction.ban_ends" : "hyperlauncher.login.restriction.deletion_at", end));
            return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
        }
    }

    public bool HasDetails => Details is not null;

    public ReactiveCommand<RxVoid, RxVoid> OpenRecovery { get; } = ReactiveCommand.CreateFromTask(async () =>
        {
            var link = await account.CreateRecoveryLinkAsync(restriction, localization.Language).ConfigureAwait(true);
            if (link is not null) SafeLink.Open(link);
        });

    protected override IEnumerable<IObservable<Exception>> CommandFailures => [OpenRecovery.ThrownExceptions];

    private static string? DateText(long? seconds) => seconds is > 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
        : null;
}
