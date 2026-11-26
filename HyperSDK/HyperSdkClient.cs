using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Download;
using HyperSDK.Install;
using HyperSDK.Orchestration;
using HyperSDK.Session;

namespace HyperSDK;

public sealed record HyperSdkClientOptions
{
    public required string DataDirectory { get; init; }
    public GameChannel Channel { get; init; } = GameChannel.Official;
    public string LauncherVersion { get; init; } = "1.0.0";
    public string? DeviceId { get; init; }
    public ITokenStore? TokenStore { get; init; }
    public IPatchApplier? PatchApplier { get; init; }
    public DownloadEngineOptions Download { get; init; } = new();
    public InstallerOptions Installer { get; init; } = new();

    /// <summary>由调用方管理的内容和版本接口客户端。</summary>
    public HttpClient? ApiHttpClient { get; init; }

    /// <summary>由调用方管理的账号客户端，必须关闭自动重定向。</summary>
    public HttpClient? AccountHttpClient { get; init; }

    /// <summary>由调用方管理的游戏文件和媒体传输客户端。</summary>
    public HttpClient? TransferHttpClient { get; init; }
}

/// <summary>组合单个渠道的账号、内容、媒体和游戏部署服务。</summary>
public sealed class HyperSdkClient : IDisposable
{
    private readonly HttpClient? _ownedApiHttp;
    private readonly HttpClient? _ownedAccountHttp;
    private readonly AccountService _account;
    private readonly ContentService _content;
    private readonly DownloadHost _downloads;
    private int _disposed;

    public HyperSdkClient(HyperSdkClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var channel = options.Channel;
        Context = BootstrapContext.Create(options.DataDirectory, channel, options.LauncherVersion, options.DeviceId);
        var apiOptions = LauncherApiOptions.ForRegion(channel.Region) with
        {
            Channel = channel.Channel,
            SubChannel = channel.SubChannel,
            DeviceId = Context.DeviceId,
        };

        try
        {
            _downloads = new DownloadHost(new OrchestrationOptions
            {
                HttpClient = options.TransferHttpClient,
                Download = options.Download,
                Installer = options.Installer,
            });
            var apiHttp = options.ApiHttpClient ?? (_ownedApiHttp = LauncherHttpClientFactory.Create(apiOptions));
            var accountHttp = options.AccountHttpClient ??
                              (_ownedAccountHttp = LauncherHttpClientFactory.Create(apiOptions, allowAutoRedirect: false));
            Api = new LauncherApiClient(apiHttp, apiOptions, new DiskResponseCache(Context));
            _account = new AccountService(Api, accountHttp, options.TokenStore ?? new TokenStore(Context), Context);
            _content = new ContentService(Api);
            var versions = new LiveGameContentResolver(apiHttp, options: apiOptions, bootstrap: Context);
            Deployment = new GameDeploymentService(versions, _downloads, options.PatchApplier);
            Media = new MediaFileCache(_downloads.Http, Context);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public BootstrapContext Context { get; }
    public LauncherApiClient Api { get; }
    public IAccountService Account => _account;
    public IContentService Content => _content;
    public MediaFileCache Media { get; }
    public GameDeploymentService Deployment { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _account?.Dispose();
        _content?.Dispose();
        Media?.Dispose();
        _downloads?.Dispose();
        _ownedAccountHttp?.Dispose();
        _ownedApiHttp?.Dispose();
    }
}
