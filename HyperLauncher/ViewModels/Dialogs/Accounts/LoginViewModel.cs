using System.Net.Mail;
using Avalonia.Media.Imaging;
using HyperLauncher.Services.Content;
using HyperLauncher.Services.Dialogs;
using HyperLauncher.Services.Notifications;
using HyperLauncher.ViewModels.Dialogs.Confirmations;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using QRCoder;

namespace HyperLauncher.ViewModels.Dialogs.Accounts;

/// <summary>登录流程的短生命周期状态，敏感输入只在当前操作中保留。</summary>
public sealed class LoginViewModel : DialogViewModelBase, IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ScanPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ScanLifetime = TimeSpan.FromMinutes(5);
    private const int ScanMode = 2;
    private const int CodeCooldownSeconds = 60;

    private readonly IAccountService _account;
    private readonly IToastService _toasts;
    private readonly IDialogPlatform _platform;

    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _countdown;
    private CancellationTokenSource? _scan;
    private UserInfo? _user;
    private string _phone = "";
    private string _password = "";
    private string _phoneCode = "";
    private string _activityText = "";
    private IReadOnlyList<string> _scanApps = [];
    private bool _disposed;
    private bool _active;

    public LoginViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        IAccountService account,
        IToastService toasts,
        IDialogPlatform platform,
        LauncherRegion region)
        : base(dialogs, localization)
    {
        _account = account;
        _toasts = toasts;
        _platform = platform;
        _user = account.CurrentUser;
        CanScan = region == LauncherRegion.China;
        AccountCentreUri = new(CanScan ? "https://user.hypergryph.com/" : "https://user.gryphline.com/");

        SignInWithPassword = ReactiveCommand.CreateFromTask(SignInWithPasswordAsync);
        RequestPhoneCode = ReactiveCommand.CreateFromTask(RequestPhoneCodeAsync);
        SignInWithPhoneCode = ReactiveCommand.CreateFromTask(SignInWithPhoneCodeAsync);
        SignInWithProvider = ReactiveCommand.CreateFromTask<ThirdPartyProvider>(SignInWithProviderAsync);
        CancelProviderSignIn = ReactiveCommand.Create(() =>
        {
            var operation = _operation;
            _operation = null;
            operation?.Cancel();
            IsBusy = false;
        });
        RefreshScan = ReactiveCommand.CreateFromTask(LoadScanLoginAsync);
        OpenAccountCentre = ReactiveCommand.CreateFromTask(() => _platform.OpenAccountPageAsync(AccountCentreUri));
        ShowPersonalCentre = ReactiveCommand.Create(() => Dialogs.Show(new DialogRequest.PersonalCenter()));
        SignOut = ReactiveCommand.CreateFromTask(SignOutAsync);
    }

    public LoginViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<IAccountService>(),
            AppHost.GetForDesign<IToastService>(),
            NullDialogPlatform.Instance,
            LauncherRegion.China)
    {
    }

    public override string Title => IsSignedIn ? S["header.userCenter"] : S["header.login"];

    public override bool CanCloseWithEscape => !IsBusy;

    public bool IsSignedIn => _user?.IsSignedIn == true;

    public bool IsSignedOut => !IsSignedIn;

    public string PasswordModeLabel => S[CanScan ? "login.account_login" : "login.email.login"];

    public string PhoneCodeModeLabel => S["login.phone_code_login"];
    public string ScanModeLabel => S["login.qr.scan_qr_login"];
    public string ScanHelp => _scanApps.Count == 0
        ? S["hyperlauncher.login.scan_help"]
        : Localization.Format("hyperlauncher.login.scan_help_apps", string.Join(" · ", _scanApps));
    public string RefreshScanLabel => S["hyperlauncher.login.scan_refresh"];
    public bool CanScan { get; }
    public bool UsesEmail => !CanScan;
    public bool CanUseThirdParty => UsesEmail && _account is IThirdPartySignIn;
    public bool IsProviderSignIn
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }
    public string ThirdPartyLabel => S["login.email.login_via_third_party_account"];
    public string GoogleLabel => S["login.email.google"];
    public string AppleLabel => S["login.email.apple"];
    public string FacebookLabel => S["login.email.facebook"];
    public string CancelLabel => S["modal.cancel"];
    public int AccountMaxLength => UsesEmail ? 254 : 14;

    public string PhoneLabel => S[UsesEmail ? "login.email.enter_email_address" : "login.phone.input_phone"];

    public string PasswordLabel => S[UsesEmail ? "login.email.enter_password" : "login.account.input_password"];

    public string PhoneCodeLabel => S["login.phone.input_code"];

    public string PasswordSignInLabel => S[UsesEmail ? "login.email.login" : "login.account.login"];

    public string PhoneCodeSignInLabel => S["login.phone.login_regist"];

    public string PrivacyNoteText => S[UsesEmail
        ? "login.email.logging_here_not_affect_game_account_login"
        : "login.account.logging_here_not_affect_game_account_login"];

    public string RequestCodeLabel => RemainingSeconds > 0
        ? $"{RemainingSeconds}{S["login.phone.seconds_later_resend"]}"
        : S["login.phone.input_code_2"];

    public int SelectedMode
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            StopScanLogin();
            Error = null;
            if (_active && value == ScanMode && CanScan)
                _ = LoadScanLoginAsync();
        }
    }

    public Bitmap? ScanImage
    {
        get;
        private set
        {
            var previous = field;
            this.RaiseAndSetIfChanged(ref field, value);
            previous?.Dispose();
        }
    }

    public string ScanStatus
    {
        get => S[field];
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "hyperlauncher.login.scan_loading";

    public bool CanRefreshScan
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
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
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsIdle));
            this.RaisePropertyChanged(nameof(CanCloseWithEscape));
            RaiseFormState();
        }
    }

    public bool IsIdle => !IsBusy;

    public int RemainingSeconds
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(RequestCodeLabel));
            this.RaisePropertyChanged(nameof(CanRequestPhoneCode));
        }
    }

    public bool CanSignInWithPassword => IsIdle && IsValidIdentifier(Phone) && !string.IsNullOrWhiteSpace(Password);

    public bool CanRequestPhoneCode => IsIdle && RemainingSeconds == 0 && IsValidPhone(Phone);

    public bool CanSignInWithPhoneCode => IsIdle && IsValidPhone(Phone) && IsValidCode(PhoneCode);

    public string? Error
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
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

    public Uri AccountCentreUri { get; }

    public ReactiveCommand<RxVoid, RxVoid> SignInWithPassword { get; }

    public ReactiveCommand<RxVoid, RxVoid> RequestPhoneCode { get; }

    public ReactiveCommand<RxVoid, RxVoid> SignInWithPhoneCode { get; }
    public ReactiveCommand<ThirdPartyProvider, RxVoid> SignInWithProvider { get; }
    public ReactiveCommand<RxVoid, RxVoid> CancelProviderSignIn { get; }
    public ReactiveCommand<RxVoid, RxVoid> RefreshScan { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenAccountCentre { get; }

    public ReactiveCommand<RxVoid, RxVoid> ShowPersonalCentre { get; }

    public ReactiveCommand<RxVoid, RxVoid> SignOut { get; }

    protected override IEnumerable<IObservable<Exception>> CommandFailures =>
    [
        SignInWithPassword.ThrownExceptions,
        RequestPhoneCode.ThrownExceptions,
        SignInWithPhoneCode.ThrownExceptions,
        SignInWithProvider.ThrownExceptions,
        CancelProviderSignIn.ThrownExceptions,
        RefreshScan.ThrownExceptions,
        OpenAccountCentre.ThrownExceptions,
        ShowPersonalCentre.ThrownExceptions,
        SignOut.ThrownExceptions,
    ];

    protected override void OnActivated(MultipleDisposable disposables)
    {
        _active = true;
        _account.User
            .ObserveOn(AvaloniaScheduler.Instance)
            .Subscribe(user =>
            {
                _user = user;
                this.RaisePropertyChanged(string.Empty);
            })
            .DisposeWith(disposables);

        new ActionDisposable(() =>
        {
            _active = false;
            CancelPendingWork();
        }).DisposeWith(disposables);

        if (CanScan && SelectedMode == ScanMode)
            _ = LoadScanLoginAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingWork();
    }

    private async Task SignInWithPasswordAsync()
    {
        var identifier = UsesEmail ? Phone.Trim() : NormalizePhone(Phone);
        if (!IsValidIdentifier(identifier))
        {
            Error = S[UsesEmail ? "login.email.incorrect_email_format" : "login.phone.phone_error_format"];
            return;
        }

        if (string.IsNullOrWhiteSpace(Password))
        {
            Error = S[UsesEmail ? "login.email.password_required" : "login.account.passwd_not_allowed_empty"];
            return;
        }

        var password = Password;
        await RunAsync(
            "正在登录…",
            (token, verify) => _account.SignInWithPasswordAsync(identifier, password, verify, token),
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
            (token, verify) => _account.SendPhoneCodeAsync(phone, verify, token),
            closeOnSuccess: false).ConfigureAwait(true);

        if (result is null) return;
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

        var code = PhoneCode.Trim();
        await RunAsync(
            "正在登录…",
            (token, verify) => _account.SignInWithPhoneCodeAsync(phone, code, verify, token),
            closeOnSuccess: true).ConfigureAwait(true);
    }

    private async Task SignInWithProviderAsync(ThirdPartyProvider provider)
    {
        if (IsBusy || IsProviderSignIn || !UsesEmail || _account is not IThirdPartySignIn signIn) return;
        IsProviderSignIn = true;
        try
        {
            await RunAsync(S["hyperlauncher.login.browser_authorization"],
                (token, _) => signIn.SignInWithProviderAsync(provider, SafeLink.Open, token),
                closeOnSuccess: true, timeout: TimeSpan.FromMinutes(3) + RequestTimeout);
        }
        finally
        {
            IsProviderSignIn = false;
        }
    }

    private async Task<T?> RunAsync<T>(
        string activity,
        Func<CancellationToken, AccountSecurityVerifier, Task<T>> action,
        bool closeOnSuccess,
        TimeSpan? timeout = null)
        where T : class
    {
        if (IsBusy) return null;

        Error = null;
        ActivityText = activity;
        IsBusy = true;

        using var source = new CancellationTokenSource(timeout ?? RequestTimeout);
        _operation = source;

        try
        {
            var result = await action(source.Token, VerifyAsync).ConfigureAwait(true);
            if (!ReferenceEquals(_operation, source) || source.IsCancellationRequested)
                return null;

            if (closeOnSuccess)
                FinishSignIn();

            return result;
        }
        catch (AccountAgreementRequiredException pending)
        {
            if (ReferenceEquals(_operation, source) &&
                await TryCompleteAgreementAsync(pending, source, () => ReferenceEquals(_operation, source)))
                FinishSignIn();
        }
        catch (AccountAuthenticationException ex)
        {
            if (!ReferenceEquals(_operation, source)) return null;
            if (ex.Restriction is { } restriction)
                Dialogs.Show(new DialogRequest.AccountRestricted(restriction));
            else
                Error = ex.RequiresSecurityVerification ? S["hyperlauncher.login.verify_rejected"] : S[ex.Message];
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_operation, source) && source.IsCancellationRequested)
                Error = "请求超时，请检查网络后重试。";
        }
        catch (Exception)
        {
            if (ReferenceEquals(_operation, source))
                Error = S["login.mgr.unknown_error"];
        }
        finally
        {
            if (ReferenceEquals(_operation, source))
            {
                _operation = null;
                IsBusy = false;
            }
        }

        return null;

        async Task<AccountSecurityProof?> VerifyAsync(AccountSecurityChallenge challenge, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            source.CancelAfter(Timeout.InfiniteTimeSpan);
            try
            {
                return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    () => _platform.VerifyAccountAsync(challenge, token)).ConfigureAwait(false);
            }
            finally
            {
                source.CancelAfter(RequestTimeout);
            }
        }
    }

    private async Task LoadScanLoginAsync()
    {
        if (!_active || !CanScan || IsSignedIn || IsBusy || SelectedMode != ScanMode) return;
        StopScanLogin();
        using var source = new CancellationTokenSource(ScanLifetime);
        _scan = source;
        CanRefreshScan = false;
        ScanStatus = "hyperlauncher.login.scan_loading";
        Error = null;
        try
        {
            var ticket = await _account.CreateScanLoginAsync(source.Token).ConfigureAwait(true);
            if (!ReferenceEquals(_scan, source)) return;

            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode(ticket.ScanUrl, QRCodeGenerator.ECCLevel.M))
            using (var png = new PngByteQRCode(data))
            using (var image = new MemoryStream(png.GetGraphic(8), writable: false))
            {
                ScanImage = new Bitmap(image);
            }

            _scanApps = ticket.SupportedApps;
            this.RaisePropertyChanged(nameof(ScanHelp));
            ScanStatus = "hyperlauncher.login.scan_waiting";

            while (true)
            {
                await Task.Delay(ScanPollInterval, source.Token).ConfigureAwait(true);
                var result = await _account.PollScanLoginAsync(ticket, source.Token).ConfigureAwait(true);
                if (!ReferenceEquals(_scan, source)) return;

                switch (result)
                {
                    case UserInfo:
                        FinishSignIn();
                        return;
                    case ScanLoginProgress.Expired:
                        ScanStatus = "hyperlauncher.login.scan_expired";
                        return;
                    case ScanLoginProgress.AwaitingConfirmation:
                        ScanStatus = "hyperlauncher.login.scan_confirm";
                        break;
                }
            }
        }
        catch (AccountAgreementRequiredException pending)
        {
            if (ReferenceEquals(_scan, source) &&
                await TryCompleteAgreementAsync(pending, source, () => ReferenceEquals(_scan, source)))
                FinishSignIn();
            else if (ReferenceEquals(_scan, source))
                ScanStatus = "hyperlauncher.login.scan_failed";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (ReferenceEquals(_scan, source))
                ScanStatus = "hyperlauncher.login.scan_expired";
        }
        catch (AccountAuthenticationException ex) when (ex.Restriction is not null && ReferenceEquals(_scan, source))
        {
            Dialogs.Show(new DialogRequest.AccountRestricted(ex.Restriction));
        }
        catch (Exception)
        {
            if (ReferenceEquals(_scan, source))
                ScanStatus = "hyperlauncher.login.scan_failed";
        }
        finally
        {
            if (ReferenceEquals(_scan, source))
            {
                _scan = null;
                ScanImage = null;
                CanRefreshScan = true;
            }
        }
    }

    private async Task<bool> TryCompleteAgreementAsync(AccountAgreementRequiredException pending,
        CancellationTokenSource source, Func<bool> isCurrent)
    {
        if (_account is not IAccountAgreementService agreement || source.IsCancellationRequested) return false;
        source.CancelAfter(Timeout.InfiniteTimeSpan);

        var documents = new List<ProtocolDocument>(4);
        AddIfRequested("register", "hyperlauncher.login.passport_terms", "registration");
        AddIfRequested("privacy", "hyperlauncher.login.passport_privacy", "privacy");
        AddIfRequested("childrenPrivacy", "hyperlauncher.login.passport_children_privacy", "children_privacy");
        if (documents.Count == 0 || pending.Documents.Any(static key => key is not ("register" or "privacy" or "childrenPrivacy")))
            documents.Add(new ProtocolDocument(S["hyperlauncher.login.passport_document_index"],
                new Uri("https://user.hypergryph.com/protocol/plain/index")));
        try
        {
            var confirmed = await Dialogs.ConfirmAsync(new ConfirmRequest(
                S["hyperlauncher.login.agreement_updated"], S["hyperlauncher.login.agreement_review"],
                S["agreement.i_read_agreed"], S["game.mgr.refuse"], Detail: new ProtocolConfirmDetail(documents)));
            if (!confirmed || !isCurrent() || source.IsCancellationRequested) return false;
            source.CancelAfter(RequestTimeout);
            await agreement.AcceptUpdatedAgreementAsync(pending, source.Token);
            return isCurrent() && !source.IsCancellationRequested;
        }
        catch (Exception ex) when (ex is AccountAuthenticationException or HttpRequestException or IOException or OperationCanceledException)
        {
            if (isCurrent()) Error = S["hyperlauncher.login.agreement_update_failed"];
            return false;
        }

        void AddIfRequested(string key, string label, string path)
        {
            if (pending.Documents.Count == 0 || pending.Documents.Contains(key, StringComparer.Ordinal))
                documents.Add(new ProtocolDocument(S[label], new Uri("https://user.hypergryph.com/protocol/plain/" + path)));
        }
    }

    private void StopScanLogin()
    {
        var source = _scan;
        _scan = null;
        source?.Cancel();
        ScanImage = null;
        CanRefreshScan = false;
        _scanApps = [];
        this.RaisePropertyChanged(nameof(ScanHelp));
    }

    private void FinishSignIn()
    {
        Password = "";
        PhoneCode = "";
        _toasts.Show("登录成功", ToastKind.Success);
        RequestClose();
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
        var operation = _operation;
        _operation = null;
        operation?.Cancel();
        IsBusy = false;
        StopScanLogin();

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

    private bool IsValidIdentifier(string value) => UsesEmail
        ? MailAddress.TryCreate(value.Trim(), out var email) && email.Address == value.Trim()
        : IsValidPhone(value);

    private static bool IsValidCode(string value)
    {
        var code = value.Trim();
        return code.Length == 6 && code.All(char.IsAsciiDigit);
    }
}
