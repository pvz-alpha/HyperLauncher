using System.Diagnostics;
using System.Text.Json;
using ReactiveUI.Primitives;
using ReactiveUI.Primitives.Concurrency;
using ReactiveUI.Primitives.Extensions;
using ReactiveUI.Primitives.Signals;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Models;

namespace HyperSDK.Session;

public sealed class AccountService : IAccountService, IDisposable
{
    private static readonly TimeSpan ValidationInterval = TimeSpan.FromMinutes(30);

    private readonly LauncherApiClient _api;
    private readonly AccountApiClient _authentication;
    private readonly ITokenStore _tokens;
    private readonly LauncherRegion _region;
    private readonly StateSignal<UserInfo?> _user = new(null);
    private readonly Signal<RxVoid> _sessionExpired = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LauncherSession? _validatingSession;
    private IDisposable? _validationTimer;
    private bool _disposed;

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
        _region = context.Region;
    }

    public IObservable<UserInfo?> User => _user.AsObservable();

    public IObservable<RxVoid> SessionExpired => _sessionExpired.AsObservable();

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
        if (_region != LauncherRegion.China) return;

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

        var expired = await CheckExpirationAsync(session, cancellationToken).ConfigureAwait(false);

        // 即使请求方已取消，也要释放校验占位并处理服务端已确认的过期结果。
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_validatingSession, session))
                _validatingSession = null;

            // 旧请求的结果不能退出校验期间已重新登录的账号。
            if (_disposed || !expired || !ReferenceEquals(_api.Session, session)) return;

            Apply(null);
            await TryClearStoreAsync(CancellationToken.None).ConfigureAwait(false);
            _sessionExpired.OnNext(RxVoid.Default);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveSessionAsync(UserInfo user, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                var payload = JsonSerializer.Serialize(
                    new PersistedSession { User = user },
                    SessionJsonContext.Default.PersistedSession);
                await _tokens.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[session] the session could not be persisted ({ex.GetType().Name}).");
            }

            Apply(user);
        }
        finally
        {
            _gate.Release();
        }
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
        _validationTimer = _api.Session is not null && _region == LauncherRegion.China
            ? Signal.Interval(ValidationInterval, TaskPoolSequencer.Instance).Subscribe(tick =>
            {
                _ = ValidateSessionAsync();
            })
            : null;
        _user.OnNext(user);
    }

    private async Task<bool> CheckExpirationAsync(LauncherSession session, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_api.Options.RequestTimeout);
            return await _authentication.IsSessionExpiredAsync(session.Token, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[session] validation could not complete ({ex.GetType().Name}); keeping the session.");
            return false;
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
