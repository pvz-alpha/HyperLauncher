namespace HyperSDK.Models;

public sealed record PhoneCodeResult
{
    public bool Sent { get; init; }

    public bool RequiresSecurityVerification { get; init; }
}

public sealed class AccountAuthenticationException : Exception
{
    public AccountAuthenticationException(
        string message,
        int? status = null,
        int? customStatus = null,
        bool requiresSecurityVerification = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Status = status;
        CustomStatus = customStatus;
        RequiresSecurityVerification = requiresSecurityVerification;
    }

    public int? Status { get; }

    public int? CustomStatus { get; }

    public bool RequiresSecurityVerification { get; }
}
