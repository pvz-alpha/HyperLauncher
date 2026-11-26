using HyperSDK.Api;

namespace HyperSDK.Models;

/// <summary>账号服务提供了必须由用户确认的新版通行证协议。</summary>
public sealed class AccountAgreementRequiredException : Exception
{
    private UserInfo? _unconfirmedUser;

    internal AccountAgreementRequiredException(object owner, LauncherSession? previousSession, UserInfo user)
        : base("The account agreement requires confirmation.")
    {
        Owner = owner;
        PreviousSession = previousSession;
        _unconfirmedUser = user;
        Documents = user.PendingAgreementDocuments ?? [];
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
    }

    public IReadOnlyList<string> Documents { get; }
    internal object Owner { get; }
    internal LauncherSession? PreviousSession { get; }
    private DateTimeOffset ExpiresAt { get; }

    internal UserInfo? TakeUser()
    {
        var user = Interlocked.Exchange(ref _unconfirmedUser, null);
        return DateTimeOffset.UtcNow < ExpiresAt ? user : null;
    }
}
