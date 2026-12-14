using HyperSDK.Api;
using HyperSDK.Models;
using ReactiveUI.Primitives;

namespace HyperSDK.Abstractions;

/// <summary>管理账号登录、登出以及本地会话恢复。</summary>
public interface IAccountService
{

    /// <summary>账号状态变化流。</summary>
    IObservable<UserInfo?> User { get; }

    /// <summary>服务端确认当前会话过期并已退出登录。</summary>
    IObservable<RxVoid> SessionExpired { get; }

    /// <summary>服务端确认当前会话的账号受限并已退出登录。</summary>
    IObservable<AccountRestriction> SessionRestricted { get; }

    /// <summary>获取当前已登录账号；未登录时为 <see langword="null"/>。</summary>
    UserInfo? CurrentUser { get; }

    /// <summary>从安全存储恢复并验证上次会话。</summary>
    Task RestoreAsync(CancellationToken cancellationToken = default);

    /// <summary>验证当前会话，服务端确认过期时清除登录状态。</summary>
    Task ValidateSessionAsync(CancellationToken cancellationToken = default);

    /// <summary>向指定手机号发送登录验证码。</summary>
    Task<PhoneCodeResult> SendPhoneCodeAsync(
        string phone,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default);

    /// <summary>使用当前发行方支持的账号标识和密码登录。</summary>
    Task<UserInfo> SignInWithPasswordAsync(
        string phone,
        string password,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default);

    /// <summary>使用手机号和短信验证码登录。</summary>
    Task<UserInfo> SignInWithPhoneCodeAsync(
        string phone,
        string code,
        AccountSecurityVerifier? verify = null,
        CancellationToken cancellationToken = default);

    /// <summary>申请一个待用户扫码授权的国服登录二维码。</summary>
    Task<ScanLoginTicket> CreateScanLoginAsync(CancellationToken cancellationToken = default);

    /// <summary>查询二维码状态，用户确认后换取并保存登录会话。</summary>
    Task<ScanLoginResult> PollScanLoginAsync(ScanLoginTicket ticket, CancellationToken cancellationToken = default);

    /// <summary>为受支持的官方页面生成浏览器登录链接，短时交换失败时返回普通链接。</summary>
    Task<Uri> CreateBrowserSignInLinkAsync(Uri destination, string language, CancellationToken cancellationToken = default);

    /// <summary>为本次待注销结果生成撤销注销页面链接。</summary>
    Task<Uri?> CreateRecoveryLinkAsync(AccountRestriction restriction, string language, CancellationToken cancellationToken = default);

    /// <summary>清除当前账号和持久化会话。</summary>
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

/// <summary>通过国际服提供的浏览器授权流程登录。</summary>
public interface IThirdPartySignIn
{
    Task<UserInfo> SignInWithProviderAsync(ThirdPartyProvider provider, Func<Uri, bool> openBrowser,
        CancellationToken cancellationToken = default);
}

public enum ThirdPartyProvider { Google, Apple, Facebook }

/// <summary>继续一个因通行证协议更新而暂停的登录。</summary>
public interface IAccountAgreementService
{
    Task<UserInfo> AcceptUpdatedAgreementAsync(AccountAgreementRequiredException pending,
        CancellationToken cancellationToken = default);
}

/// <summary>持久化受保护的账号会话载荷。</summary>
public interface ITokenStore
{
    /// <summary>读取会话载荷；不存在或无法解密时返回 <see langword="null"/>。</summary>
    Task<string?> ReadAsync(CancellationToken cancellationToken = default);
    /// <summary>写入并覆盖会话载荷。</summary>
    Task WriteAsync(string token, CancellationToken cancellationToken = default);
    /// <summary>删除已保存的会话载荷。</summary>
    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>加载启动器页面内容和账号关联的游戏数据。</summary>
public interface IContentService
{

    /// <summary>当前所选游戏的内容变化流。</summary>
    IObservable<MainContent?> Content { get; }

    /// <summary>携带游戏身份的内容更新流。</summary>
    IObservable<ContentUpdate> Updates { get; }

    /// <summary>获取当前所选游戏的主页内容。</summary>
    MainContent? CurrentContent { get; }

    /// <summary>获取最近一次带身份的内容更新。</summary>
    ContentUpdate CurrentUpdate { get; }

    /// <summary>加载指定 AppCode 的主页内容。</summary>
    Task<MainContent?> LoadAsync(string appCode, string language, CancellationToken cancellationToken = default);

    /// <summary>刷新当前内容。目标改变后，迟到的刷新不得重选游戏。</summary>
    Task RefreshAsync(string appCode, string language, CancellationToken cancellationToken = default);

    /// <summary>预取内容并返回结果，保持当前游戏和语言不变。</summary>
    Task<MainContent?> PreloadAsync(string appCode, string language, CancellationToken cancellationToken = default);

    /// <summary>批量加载全部游戏页专用背景和封面，结果带有游戏身份。</summary>
    Task<IReadOnlyList<GameImageEntry>> LoadGameImagesAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default);

    /// <summary>批量加载左栏图标，返回的键为规范 AppCode。请求失败时返回 null。</summary>
    Task<IReadOnlyDictionary<string, Uri>?> LoadGameIconsAsync(
        IReadOnlyList<string> appCodes,
        string language,
        CacheMode cacheMode,
        CancellationToken cancellationToken = default);

    /// <summary>加载指定游戏和角色的角色看板。</summary>
    Task<GetKanbanResponse?> LoadDashboardAsync(
        string appCode,
        GameAccount? account = null,
        CancellationToken cancellationToken = default);

    Task<GetSurveyPotResponse?> LoadSurveyAsync(string appCode, long lastTime, CancellationToken cancellationToken = default);

    /// <summary>加载指定游戏下的账号角色列表；请求失败时返回 <see langword="null"/>。</summary>
    Task<IReadOnlyList<GameAccount>?> LoadGameAccountsAsync(
        string appCode,
        CancellationToken cancellationToken = default);
}

public readonly record struct ContentUpdate(
    string AppCode, string Language, MainContent? Content, LauncherRegion Publisher = LauncherRegion.China);
