using System.Diagnostics;
using System.Text.Json;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Concurrency;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;
using Microsoft.Extensions.DependencyInjection;

namespace HyperSDK.Session;

public sealed class AccountService : IAccountService, IThirdPartySignIn, IAccountAgreementService, IDisposable
{
    private static readonly TimeSpan ValidationInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan BrowserCodeTimeout = TimeSpan.FromSeconds(3);

    private readonly LauncherApiClient _api;
    private readonly AccountApiClient _authentication;
    private readonly ITokenStore _tokens;
    private readonly LauncherRegion _region;
    private readonly StateSignal<UserInfo?> _user = new(null);
    private readonly Signal<RxVoid> _sessionExpired = new();
    private readonly Signal<AccountRestriction> _sessionRestricted = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LauncherSession? _validatingSession;
    private IDisposable? _validationTimer;
    private bool _disposed;

    public AccountService(
        LauncherApiClient apiClient,
        [FromKeyedServices(nameof(AccountService))] HttpClient httpClient,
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
        _region = context.Region;
    }

    public IObservable<UserInfo?> User => _user.AsObservable();

    public IObservable<RxVoid> SessionExpired => _sessionExpired.AsObservable();

    public IObservable<AccountRestriction> SessionRestricted => _sessionRestricted.AsObservable();

    public UserInfo? CurrentUser => _user.Value;

    public Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default) =>
        _authentication.SendPhoneCodeAsync(phone, verify, cancellationToken);

    public async Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default)
    {
        var previousSession = _api.Session;
        var user = await _authentication
            .SignInWithPasswordAsync(phone, password, verify, cancellationToken)
            .ConfigureAwait(false);
        await SaveSessionAsync(user, previousSession, cancellationToken).ConfigureAwait(false);
        return user;
    }

    public async Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default)
    {
        var previousSession = _api.Session;
        var user = await _authentication
            .SignInWithPhoneCodeAsync(phone, code, verify, cancellationToken)
            .ConfigureAwait(false);
        await SaveSessionAsync(user, previousSession, cancellationToken).ConfigureAwait(false);
        return user;
    }

    public Task<ScanLoginTicket> CreateScanLoginAsync(CancellationToken cancellationToken = default) =>
        _authentication.CreateScanLoginAsync(cancellationToken);

    public async Task<UserInfo> SignInWithProviderAsync(ThirdPartyProvider provider, Func<Uri, bool> openBrowser,
        CancellationToken cancellationToken = default)
    {
        var previousSession = _api.Session;
        var user = await _authentication.SignInWithProviderAsync(provider, openBrowser, cancellationToken)
            .ConfigureAwait(false);
        await SaveSessionAsync(user, previousSession, cancellationToken).ConfigureAwait(false);
        return user;
    }

    public async Task<ScanLoginResult> PollScanLoginAsync(ScanLoginTicket ticket, CancellationToken cancellationToken = default)
    {
        var previousSession = _api.Session;
        var result = await _authentication.PollScanLoginAsync(ticket, cancellationToken).ConfigureAwait(false);
        if (result is UserInfo user)
            await SaveSessionAsync(user, previousSession, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public Task<Uri> CreateBrowserSignInLinkAsync(
        Uri destination,
        string language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var session = _api.Session;
        return CreateBrowserLinkAsync(destination, language, session?.Token, session, cancellationToken);
    }

    public async Task<Uri?> CreateRecoveryLinkAsync(
        AccountRestriction restriction,
        string language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(restriction);
        if (restriction.RecoveryPage is not { } page || _api.Session is not null) return null;
        return await CreateBrowserLinkAsync(page, language, restriction.RecoveryToken, null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Uri> CreateBrowserLinkAsync(
        Uri destination,
        string language,
        string? token,
        LauncherSession? session,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!destination.IsAbsoluteUri || destination.Scheme is not ("http" or "https"))
            return destination;

        // 官服内容也会标记第三方社媒和短链。只向已核对的官方 HTTPS 主机交付登录码。
        var canExchange = _region == LauncherRegion.China && destination.Scheme == Uri.UriSchemeHttps
            && destination.IsDefaultPort && destination.UserInfo.Length == 0
            && destination.IdnHost is "user.hypergryph.com" or "ak.hypergryph.com" or "endfield.hypergryph.com"
                or "customer-service.hypergryph.com" or "www.skland.com" or "game.skland.com"
                or "act.skland.com" or "event.skland.com";

        List<string> query = [];
        var hasLanguage = false;
        foreach (var item in destination.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Uri.UnescapeDataString(item.Split('=', 2)[0]).ToLowerInvariant();
            if (key is "token" or "hg_token" or "gl_token" or "x_session_code") continue;
            hasLanguage |= key == "i18n_lang";
            query.Add(item);
        }

        if (canExchange && !hasLanguage && !string.IsNullOrWhiteSpace(language))
            query.Add("i18n_lang=" + Uri.EscapeDataString(language));

        if (canExchange && !string.IsNullOrWhiteSpace(token))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(BrowserCodeTimeout);
            try
            {
                var code = await _authentication.CreateBrowserSessionCodeAsync(token, timeout.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(code) && ReferenceEquals(session, _api.Session))
                    query.Add("x_session_code=" + Uri.EscapeDataString(code));
            }
            catch (Exception ex) when (ex is AccountAuthenticationException or HttpRequestException or IOException)
            {
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var cleanedQuery = string.Join('&', query);
        return destination.Query.AsSpan().TrimStart('?').SequenceEqual(cleanedQuery)
            ? destination
            : new UriBuilder(destination) { Query = cleanedQuery }.Uri;
    }

    public async Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _api.Session is not null) return;

            var payload = await _tokens.ReadAsync(cancellationToken).ConfigureAwait(false);
            var restored = Decode(payload);
            if (string.IsNullOrWhiteSpace(restored?.Token))
            {
                if (!string.IsNullOrWhiteSpace(payload))
                    await TryClearStoreAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            Apply(restored);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[session] could not restore the stored session ({ex.GetType().Name}).");
            return;
        }
        finally
        {
            _gate.Release();
        }

        await ValidateSessionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ValidateSessionAsync(CancellationToken cancellationToken = default)
    {
        LauncherSession session;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _api.Session is not { } active || ReferenceEquals(_validatingSession, active)) return;

            session = active;
            _validatingSession = session;
        }
        finally
        {
            _gate.Release();
        }

        var (expired, restriction) = await CheckSessionAsync(session, cancellationToken).ConfigureAwait(false);

        // 即使请求方已取消，也要释放校验占位并处理服务端已确认的过期结果。
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_validatingSession, session))
                _validatingSession = null;

            // 旧请求的结果不能退出校验期间已重新登录的账号。
            if (_disposed || (!expired && restriction is null) || !ReferenceEquals(_api.Session, session)) return;

            Apply(null);
            await TryClearStoreAsync(CancellationToken.None).ConfigureAwait(false);
            if (restriction is not null)
                _sessionRestricted.OnNext(restriction);
            else
                _sessionExpired.OnNext(RxVoid.Default);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveSessionAsync(UserInfo user, LauncherSession? previousSession, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(_api.Session, previousSession)) throw new OperationCanceledException(cancellationToken);
            if (_region == LauncherRegion.China && user.PendingAgreementDocuments is not null)
                throw new AccountAgreementRequiredException(this, previousSession, user);
            await StoreAndApplyAsync(user, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UserInfo> AcceptUpdatedAgreementAsync(AccountAgreementRequiredException pending,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(pending.Owner, this) || !ReferenceEquals(pending.PreviousSession, _api.Session) ||
                pending.TakeUser() is not { Token: { Length: > 0 } token } user)
                throw new AccountAuthenticationException("hyperlauncher.login.agreement_update_failed");

            await _authentication.AcceptUpdatedAgreementAsync(token, cancellationToken).ConfigureAwait(false);
            var accepted = user with { IsLatestUserAgreement = true, PendingAgreementDocuments = null };
            await StoreAndApplyAsync(accepted, cancellationToken).ConfigureAwait(false);
            return accepted;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StoreAndApplyAsync(UserInfo user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var payload = JsonSerializer.Serialize(
                new PersistedSession { User = user }, SessionJsonContext.Default.PersistedSession);
            await _tokens.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[session] the session could not be persisted ({ex.GetType().Name}).");
        }
        Apply(user);
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            Apply(null);
            await TryClearStoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;

            _disposed = true;
            _validationTimer?.Dispose();
            _sessionExpired.Dispose();
            _sessionRestricted.Dispose();
            _user.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Apply(UserInfo? user)
    {
        _api.Session = LauncherSession.FromUserInfo(user);
        _validationTimer?.Dispose();
        _validationTimer = _api.Session is not null
            ? Signal.Interval(ValidationInterval, TaskPoolSequencer.Instance).Subscribe(tick =>
            {
                _ = ValidateSessionAsync();
            })
            : null;
        _user.OnNext(user);
    }

    private async Task<(bool Expired, AccountRestriction? Restriction)> CheckSessionAsync(
        LauncherSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_api.Options.RequestTimeout);
            var expired = await _authentication.IsSessionExpiredAsync(session.Token, timeout.Token).ConfigureAwait(false);
            return (expired, null);
        }
        catch (AccountAuthenticationException ex) when (ex.Restriction is not null)
        {
            return (false, ex.Restriction);
        }
        catch (OperationCanceledException)
        {
            return default;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[session] validation could not complete ({ex.GetType().Name}); keeping the session.");
            return default;
        }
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
}
