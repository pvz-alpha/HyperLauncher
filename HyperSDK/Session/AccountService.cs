using System.Diagnostics;
using System.Net;
using System.Text.Json;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperSDK.Session;

public sealed class AccountService : IAccountService, IDisposable
{
    private static readonly string[] SignedOutMarkers = ["未登录", "登录已失效", "not login", "unauthorized", "invalid token"];

    private readonly LauncherApiClient _api;
    private readonly AccountApiClient _authentication;
    private readonly ITokenStore _tokens;
    private readonly BootstrapContext _context;
    private readonly StateSignal<UserInfo?> _user = new(null);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AccountService(
        LauncherApiClient apiClient,
        HttpClient httpClient,
        ITokenStore tokenStore,
        BootstrapContext context)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(tokenStore);
        ArgumentNullException.ThrowIfNull(context);

        _api = apiClient;
        _authentication = new AccountApiClient(httpClient, context);
        _tokens = tokenStore;
        _context = context;
    }

    public IObservable<UserInfo?> User => _user.AsObservable();

    public UserInfo? CurrentUser => _user.Value;

    public Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        CancellationToken cancellationToken = default) =>
        _authentication.SendPhoneCodeAsync(phone, cancellationToken);

    public async Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        CancellationToken cancellationToken = default)
    {
        var user = await _authentication
            .SignInWithPasswordAsync(phone, password, cancellationToken)
            .ConfigureAwait(false);
        await SaveSessionAsync(user, cancellationToken).ConfigureAwait(false);
        return user;
    }

    public async Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        CancellationToken cancellationToken = default)
    {
        var user = await _authentication
            .SignInWithPhoneCodeAsync(phone, code, cancellationToken)
            .ConfigureAwait(false);
        await SaveSessionAsync(user, cancellationToken).ConfigureAwait(false);
        return user;
    }

    public async Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        string? payload;
        UserInfo? restored;
        try
        {
            payload = await _tokens.ReadAsync(cancellationToken).ConfigureAwait(false);
            restored = Decode(payload);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[session] restore failed while reading storage ({ex.GetType().Name}); staying signed out.");
            return;
        }

        if (restored is null || string.IsNullOrEmpty(restored.Token))
        {
            if (!string.IsNullOrWhiteSpace(payload))
                await TryClearStoreAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        Apply(restored);

        switch (await ClassifyAsync(cancellationToken).ConfigureAwait(false))
        {
            case Verdict.Rejected:
                Trace.WriteLine("[session] the stored session was rejected by the server; signing out.");
                await SignOutAsync(cancellationToken).ConfigureAwait(false);
                break;

            case Verdict.Accepted:
            case Verdict.Indeterminate:
            default:
                break;
        }
    }

    private async Task SaveSessionAsync(UserInfo user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        Apply(user);

        try
        {
            if (string.IsNullOrEmpty(user.Token))
            {
                await _tokens.ClearAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var payload = JsonSerializer.Serialize(
                new PersistedSession { User = user },
                SessionJsonContext.Default.PersistedSession);

            await _tokens.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {

            Trace.WriteLine($"[session] the session could not be persisted ({ex.GetType().Name}).");
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        Apply(null);
        await TryClearStoreAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _user.Dispose();
        _gate.Dispose();
    }

    private void Apply(UserInfo? user)
    {
        _gate.Wait();
        try
        {
            _api.Session = LauncherSession.FromUserInfo(user);
        }
        finally
        {
            _gate.Release();
        }

        _user.OnNext(user);
    }

    private async Task<Verdict> ClassifyAsync(CancellationToken cancellationToken)
    {
        var appCode = _context.AppCode;
        if (string.IsNullOrEmpty(appCode)) return Verdict.Indeterminate;

        try
        {
            await _api.GetSurveyPotAsync(appCode, lastTime: 0, cancellationToken).ConfigureAwait(false);
            return Verdict.Accepted;
        }
        catch (LauncherApiException ex)
        {
            return IsRejection(ex) ? Verdict.Rejected : Verdict.Indeterminate;
        }
        catch (OperationCanceledException)
        {
            return Verdict.Indeterminate;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[session] validation could not complete ({ex.GetType().Name}); keeping the session.");
            return Verdict.Indeterminate;
        }
    }

    private static bool IsRejection(LauncherApiException ex)
    {

        if (ex.RequiresSignIn) return false;
        if (ex.IsTransient) return false;

        if (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return true;
        if (ex.StatusCode != HttpStatusCode.BadRequest) return false;

        foreach (var marker in SignedOutMarkers)
        {
            if (ex.Message.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static UserInfo? Decode(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;

        var trimmed = payload.AsSpan().TrimStart();
        if (trimmed.Length == 0) return null;

        if (trimmed[0] != '{') return null;

        try
        {
            var session = JsonSerializer.Deserialize(payload, SessionJsonContext.Default.PersistedSession);
            return session?.Version == PersistedSession.CurrentVersion ? session.User : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task TryClearStoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _tokens.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[session] could not discard the stored session ({ex.GetType().Name}).");
        }
    }

    private enum Verdict
    {

        Accepted,

        Rejected,

        Indeterminate,
    }
}
