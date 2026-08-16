using System.Net;
using System.Text.Json.Serialization;

namespace HyperSDK.Api;

public sealed record ApiErrorEnvelope
{

    [JsonPropertyName("code")] public int? Code { get; init; }

    [JsonPropertyName("reason")] public string? Reason { get; init; }

    [JsonPropertyName("message")] public string? Message { get; init; }

    [JsonPropertyName("metadata")] public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    [JsonIgnore]
    public bool IsError => Code is > 0 && !string.IsNullOrEmpty(Reason);
}

public static class ApiErrorReasons
{

    public const string InvalidParam = "INVALID_PARAM";
    public const string ResourceNotFound = "RESOURCE_NOT_FOUND";

    public const string Transport = "TRANSPORT_FAILURE";
    public const string Timeout = "TIMEOUT";
    public const string InvalidResponse = "INVALID_RESPONSE";
    public const string SignInRequired = "SIGN_IN_REQUIRED";
}

public sealed class LauncherApiException : Exception
{

    public const int TransportFailureCode = 10001;

    private static readonly IReadOnlyDictionary<string, string> NoMetadata =
        new Dictionary<string, string>(0);

    private LauncherApiException(
        int code,
        string reason,
        string message,
        HttpStatusCode? statusCode,
        IReadOnlyDictionary<string, string>? metadata,
        bool isTransient,
        Exception? inner)
        : base(message, inner)
    {
        Code = code;
        Reason = reason;
        StatusCode = statusCode;
        Metadata = metadata ?? NoMetadata;
        IsTransient = isTransient;
    }

    public int Code { get; }

    public string Reason { get; }

    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyDictionary<string, string> Metadata { get; }

    public bool IsTransient { get; }

    public bool RequiresSignIn => Reason == ApiErrorReasons.SignInRequired;

    public static LauncherApiException FromEnvelope(
        ApiErrorEnvelope? envelope,
        HttpStatusCode statusCode,
        string endpoint)
    {
        var code = envelope?.Code ?? (int)statusCode;
        var reason = envelope?.Reason ?? statusCode.ToString();
        var message = string.IsNullOrEmpty(envelope?.Message)
            ? $"{endpoint} failed with HTTP {(int)statusCode} ({reason})."
            : $"{endpoint} failed with HTTP {(int)statusCode} ({reason}): {envelope.Message}";

        return new LauncherApiException(
            code,
            reason,
            message,
            statusCode,
            envelope?.Metadata,
            isTransient: (int)statusCode >= 500,
            inner: null);
    }

    public static LauncherApiException Transport(string endpoint, Exception inner) =>
        new(TransportFailureCode,
            ApiErrorReasons.Transport,
            $"{endpoint} could not be reached: {inner.Message}",
            statusCode: null,
            metadata: null,
            isTransient: true,
            inner);

    public static LauncherApiException Timeout(string endpoint, TimeSpan timeout, Exception? inner = null) =>
        new(TransportFailureCode,
            ApiErrorReasons.Timeout,
            $"{endpoint} timed out after {timeout.TotalSeconds:0.#}s.",
            statusCode: null,
            metadata: null,
            isTransient: true,
            inner);

    public static LauncherApiException InvalidResponse(string endpoint, Exception? inner = null) =>
        new(TransportFailureCode,
            ApiErrorReasons.InvalidResponse,
            $"{endpoint} returned a body that could not be parsed.",
            statusCode: null,
            metadata: null,
            isTransient: false,
            inner);

    public static LauncherApiException SignInRequired(string endpoint) =>
        new((int)HttpStatusCode.Unauthorized,
            ApiErrorReasons.SignInRequired,
            $"{endpoint} requires sign-in: no session token is set on the client.",
            statusCode: null,
            metadata: null,
            isTransient: false,
            inner: null);
}
