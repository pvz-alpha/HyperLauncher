using System.Diagnostics;
using HyperLauncher.Services.Content;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.ViewModels.Home;

/// <summary>管理当前游戏的问卷入口和新问卷提示。</summary>
public sealed class SurveyViewModel : ReactiveObject, IDisposable
{
    private readonly IContentService _content;
    private readonly ISettingsService _settings;
    private readonly IAccountService _account;
    private readonly ContentLinkService _links;
    private readonly IDisposable _commandErrors;
    private CancellationTokenSource? _request;
    private string _appCode = "";
    private Uri? _destination;
    private string? _token;
    private long _initialRevision;
    private long _dismissedRevision;
    private long _revision;
    private bool _disposed;

    public SurveyViewModel(IContentService content, ISettingsService settings, IAccountService account, ContentLinkService links)
    {
        _content = content;
        _settings = settings;
        _account = account;
        _links = links;
        Open = ReactiveCommand.CreateFromTask(OpenAsync);
        _commandErrors = Open.ThrownExceptions.Subscribe(static ex =>
            Trace.WriteLine($"[survey] open failed ({ex.GetType().Name})."));
    }

    public ReactiveCommand<RxVoid, RxVoid> Open { get; }

    public bool IsVisible => _revision > 0;

    public bool IsNew => _revision > Math.Max(_initialRevision, _dismissedRevision);

    public void SetContext(string appCode, string? url, UserInfo? user)
    {
        if (_disposed) return;
        var token = user?.IsSignedIn == true ? user.Token : null;
        Uri? destination = SafeLink.TryParse(url, out var uri) ? uri : null;
        if (_appCode == appCode && _destination == destination && _token == token) return;

        ResetRequest();
        _appCode = appCode;
        _destination = destination;
        _token = token;
        _initialRevision = appCode.Length == 0 ? 0 : _settings.GetGame(appCode).SurveyLastUpdate;
        _dismissedRevision = 0;
        ShowRevision(0);
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_disposed || _request is not null || _appCode.Length == 0 || _destination is null ||
            string.IsNullOrEmpty(_token) || _account.CurrentUser?.Token != _token) return;

        var appCode = _appCode;
        var request = new CancellationTokenSource();
        _request = request;
        var cancellationToken = request.Token;
        try
        {
            var response = await _content.LoadSurveyAsync(appCode, _initialRevision, cancellationToken);
            if (cancellationToken.IsCancellationRequested || _account.CurrentUser?.Token != _token ||
                response is null) return;

            var revision = response.UpdateTime.GetValueOrDefault();
            ShowRevision(revision);
            // 官方收到较新的时间戳后立即持久化，本次页面仍保留提示直到打开问卷。
            if (revision > _settings.GetGame(appCode).SurveyLastUpdate)
            {
                await _settings.UpdateGameAsync(appCode, game => revision > game.SurveyLastUpdate
                    ? game with { SurveyLastUpdate = revision }
                    : game);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[survey] refresh failed ({ex.GetType().Name}).");
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            request.Dispose();
        }
    }

    private Task OpenAsync()
    {
        if (!IsVisible || _destination is null || _account.CurrentUser?.Token != _token)
            return Task.CompletedTask;

        _dismissedRevision = _revision;
        this.RaisePropertyChanged(nameof(IsNew));
        return _links.OpenAsync(_destination.AbsoluteUri, needsToken: true);
    }

    private void ShowRevision(long revision)
    {
        _revision = revision;
        this.RaisePropertyChanged(nameof(IsVisible));
        this.RaisePropertyChanged(nameof(IsNew));
    }

    private void ResetRequest()
    {
        var previous = _request;
        _request = null;
        previous?.Cancel();
    }

    public void Dispose()
    {
        _disposed = true;
        ResetRequest();
        _commandErrors.Dispose();
        Open.Dispose();
    }
}
