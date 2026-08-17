using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed class LoginViewModel : DialogViewModelBase, IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private const int CodeCooldownSeconds = 60;

    private readonly IAccountService _account;
    private readonly IToastService _toasts;
    private readonly IDialogPlatform _platform;

    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _countdown;
    private UserInfo? _user;
    private string _phone = "";
    private string _password = "";
    private string _phoneCode = "";
    private string _activityText = "";
    private string? _error;
    private int _selectedMode;
    private int _remainingSeconds;
    private bool _busy;
    private bool _disposed;

    public LoginViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IAccountService account,
        IToastService toasts,
        IDialogPlatform platform)
        : base(dialogs, localization)
    {
        _account = account;
        _toasts = toasts;
        _platform = platform;
        _user = account.CurrentUser;

        SignInWithPassword = ReactiveCommand.CreateFromTask(SignInWithPasswordAsync);
        RequestPhoneCode = ReactiveCommand.CreateFromTask(RequestPhoneCodeAsync);
        SignInWithPhoneCode = ReactiveCommand.CreateFromTask(SignInWithPhoneCodeAsync);
        OpenAccountCentre = ReactiveCommand.Create(() => _platform.OpenUrl(AccountCentreUri));
        ShowPersonalCentre = ReactiveCommand.Create(() => Dialogs.Show(AppDialog.PersonalCenter));
        SignOut = ReactiveCommand.CreateFromTask(SignOutAsync);
    }

    public LoginViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IAccountService>(),
            AppHost.GetForDesign<IToastService>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => IsSignedIn ? S["header.userCenter"] : S["header.login"];

    public override bool AllowLightDismiss => !IsBusy;

    public bool IsSignedIn => _user?.IsSignedIn == true;

    public bool IsSignedOut => !IsSignedIn;

    public string PasswordModeLabel => S["login.account_login"];

    public string PhoneCodeModeLabel => S["login.phone_code_login"];

    public string PhoneLabel => S["login.phone.input_phone"];

    public string PasswordLabel => S["login.account.input_password"];

    public string PhoneCodeLabel => S["login.phone.input_code"];

    public string PasswordSignInLabel => S["login.account.login"];

    public string PhoneCodeSignInLabel => S["login.phone.login_regist"];

    public string PrivacyNoteText => S["login.account.logging_here_not_affect_game_account_login"];

    public string RequestCodeLabel => RemainingSeconds > 0
        ? $"{RemainingSeconds}{S["login.phone.seconds_later_resend"]}"
        : S["login.phone.input_code_2"];

    public int SelectedMode
    {
        get => _selectedMode;
        set => this.RaiseAndSetIfChanged(ref _selectedMode, value);
    }

    public string Phone
    {
        get => _phone;
        set
        {
            this.RaiseAndSetIfChanged(ref _phone, value);
            RaiseFormState();
        }
    }

    public string Password
    {
        get => _password;
        set
        {
            this.RaiseAndSetIfChanged(ref _password, value);
            RaiseFormState();
        }
    }

    public string PhoneCode
    {
        get => _phoneCode;
        set
        {
            this.RaiseAndSetIfChanged(ref _phoneCode, value);
            RaiseFormState();
        }
    }

    public string ActivityText
    {
        get => _activityText;
        private set => this.RaiseAndSetIfChanged(ref _activityText, value);
    }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            this.RaiseAndSetIfChanged(ref _busy, value);
            this.RaisePropertyChanged(nameof(IsIdle));
            this.RaisePropertyChanged(nameof(AllowLightDismiss));
            RaiseFormState();
        }
    }

    public bool IsIdle => !IsBusy;

    public int RemainingSeconds
    {
        get => _remainingSeconds;
        private set
        {
            this.RaiseAndSetIfChanged(ref _remainingSeconds, value);
            this.RaisePropertyChanged(nameof(RequestCodeLabel));
            this.RaisePropertyChanged(nameof(CanRequestPhoneCode));
        }
    }

    public bool CanSignInWithPassword => IsIdle && IsValidPhone(Phone) && !string.IsNullOrWhiteSpace(Password);

    public bool CanRequestPhoneCode => IsIdle && RemainingSeconds == 0 && IsValidPhone(Phone);

    public bool CanSignInWithPhoneCode => IsIdle && IsValidPhone(Phone) && IsValidCode(PhoneCode);

    public string? Error
    {
        get => _error;
        private set
        {
            this.RaiseAndSetIfChanged(ref _error, value);
            this.RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);

    public string SignedInAs => string.IsNullOrWhiteSpace(_user?.NickName) ? Uid : _user!.NickName!;

    public string Uid => string.IsNullOrEmpty(_user?.UserId) ? "—" : _user!.UserId;

    public string UidLabel => S["dashboard.uid_label"];

    public string AccountCentreLabel => S["header.userCenter"];

    public string PersonalCentreLabel => S["personal.center"];

    public string SignOutLabel => S["header.logout"];

    public Uri AccountCentreUri { get; } = new("https://user.hypergryph.com/");

    public ReactiveCommand<Unit, Unit> SignInWithPassword { get; }

    public ReactiveCommand<Unit, Unit> RequestPhoneCode { get; }

    public ReactiveCommand<Unit, Unit> SignInWithPhoneCode { get; }

    public ReactiveCommand<Unit, Unit> OpenAccountCentre { get; }

    public ReactiveCommand<Unit, Unit> ShowPersonalCentre { get; }

    public ReactiveCommand<Unit, Unit> SignOut { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        SignInWithPassword.ThrownExceptions,
        RequestPhoneCode.ThrownExceptions,
        SignInWithPhoneCode.ThrownExceptions,
        OpenAccountCentre.ThrownExceptions,
        ShowPersonalCentre.ThrownExceptions,
        SignOut.ThrownExceptions,
    ];

    protected override void OnActivated(ActivationDisposable disposables)
    {
        _account.User
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(user =>
            {
                _user = user;
                this.RaisePropertyChanged(string.Empty);
            })
            .DisposeWith(disposables);

        Disposable.Create(CancelPendingWork).DisposeWith(disposables);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingWork();
    }

    private async Task SignInWithPasswordAsync()
    {
        var phone = NormalizePhone(Phone);
        if (!IsValidPhone(phone))
        {
            Error = S["login.phone.phone_error_format"];
            return;
        }

        if (string.IsNullOrWhiteSpace(Password))
        {
            Error = S["login.account.passwd_not_allowed_empty"];
            return;
        }

        await RunAsync(
            "正在登录…",
            token => _account.SignInWithPasswordAsync(phone, Password, token),
            closeOnSuccess: true).ConfigureAwait(true);
    }

    private async Task RequestPhoneCodeAsync()
    {
        var phone = NormalizePhone(Phone);
        if (!IsValidPhone(phone))
        {
            Error = S["login.phone.phone_error_format"];
            return;
        }

        var result = await RunAsync(
            "正在发送验证码…",
            token => _account.SendPhoneCodeAsync(phone, token),
            closeOnSuccess: false).ConfigureAwait(true);

        if (result is null) return;
        if (result.RequiresSecurityVerification)
        {
            Error = "账号服务要求先完成安全验证，当前版本暂不支持该验证流程。";
            return;
        }

        if (result.Sent)
        {
            StartCountdown();
            _toasts.Show("验证码已发送", ToastKind.Success);
        }
    }

    private async Task SignInWithPhoneCodeAsync()
    {
        var phone = NormalizePhone(Phone);
        if (!IsValidPhone(phone))
        {
            Error = S["login.phone.phone_error_format"];
            return;
        }

        if (!IsValidCode(PhoneCode))
        {
            Error = S["login.phone.code_error_format"];
            return;
        }

        await RunAsync(
            "正在登录…",
            token => _account.SignInWithPhoneCodeAsync(phone, PhoneCode.Trim(), token),
            closeOnSuccess: true).ConfigureAwait(true);
    }

    private async Task<T?> RunAsync<T>(
        string activity,
        Func<CancellationToken, Task<T>> action,
        bool closeOnSuccess)
        where T : class
    {
        if (IsBusy) return null;

        Error = null;
        ActivityText = activity;
        IsBusy = true;

        _operation?.Cancel();
        _operation?.Dispose();
        _operation = new CancellationTokenSource(RequestTimeout);

        try
        {
            var result = await action(_operation.Token).ConfigureAwait(true);
            if (closeOnSuccess)
            {
                Password = "";
                PhoneCode = "";
                _toasts.Show("登录成功", ToastKind.Success);
                RequestClose();
            }

            return result;
        }
        catch (AccountAuthenticationException ex)
        {
            Error = ex.Message;
        }
        catch (OperationCanceledException) when (!_disposed)
        {
            Error = "请求超时，请检查网络后重试。";
        }
        catch (Exception)
        {
            Error = S["login.mgr.unknown_error"];
        }
        finally
        {
            _operation?.Dispose();
            _operation = null;
            IsBusy = false;
        }

        return null;
    }

    private async Task SignOutAsync()
    {
        await _account.SignOutAsync().ConfigureAwait(true);
        RequestClose();
    }

    private void StartCountdown()
    {
        _countdown?.Cancel();
        _countdown?.Dispose();
        var source = new CancellationTokenSource();
        _countdown = source;
        _ = CountDownAsync(source);
    }

    private async Task CountDownAsync(CancellationTokenSource source)
    {
        try
        {
            for (var seconds = CodeCooldownSeconds; seconds > 0; seconds--)
            {
                RemainingSeconds = seconds;
                await Task.Delay(TimeSpan.FromSeconds(1), source.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_countdown, source)) RemainingSeconds = 0;
        }
    }

    private void CancelPendingWork()
    {
        _operation?.Cancel();
        _operation?.Dispose();
        _operation = null;

        _countdown?.Cancel();
        _countdown?.Dispose();
        _countdown = null;
        RemainingSeconds = 0;
    }

    private void RaiseFormState()
    {
        this.RaisePropertyChanged(nameof(CanSignInWithPassword));
        this.RaisePropertyChanged(nameof(CanRequestPhoneCode));
        this.RaisePropertyChanged(nameof(CanSignInWithPhoneCode));
    }

    private static string NormalizePhone(string value)
    {
        var phone = value.Trim().Replace(" ", "", StringComparison.Ordinal);
        return phone.StartsWith("+86", StringComparison.Ordinal) ? phone[3..] : phone;
    }

    private static bool IsValidPhone(string value)
    {
        var phone = NormalizePhone(value);
        return phone.Length == 11 && phone[0] == '1' && phone.All(char.IsAsciiDigit);
    }

    private static bool IsValidCode(string value)
    {
        var code = value.Trim();
        return code.Length == 6 && code.All(char.IsAsciiDigit);
    }
}
