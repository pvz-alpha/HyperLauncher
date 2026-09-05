# 服务层

> 核对日期：2026-09-02。接口签名以 `HyperSDK/Abstractions/` 当前定义为准，本文重点描述服务边界和副作用归属。

## 概述

项目服务层分为两部分：
- **HyperLauncher/Services/**：应用级服务（UI 相关）
- **HyperSDK/**：业务层服务（通过 Abstractions/ 接口暴露给 UI）

## 应用级服务

### TrayLifecycleService

实现关闭到托盘、托盘菜单、双击恢复和第二实例唤醒：

- 拦截窗口关闭事件，ShowInTaskbar = false 隐藏到托盘
- 托盘右键菜单（显示、退出）
- 双击托盘图标恢复窗口
- 第二实例启动时激活已有窗口

### SafeLink

安全打开外部链接：

```csharp
public static class SafeLink
{
    public static void Open(string? url);
}
```
### UiServices

UI 辅助服务，提供窗口句柄、DPI 缩放等信息。

## 业务层服务（HyperSDK）

服务的副作用边界如下：API/Content 只访问网络和缓存，Games 读取安装证据并启动进程，Download 负责传输，Install
负责文件事务，Orchestration 负责状态组合，Storage/Session 负责持久化。UI 服务只处理窗口、托盘、对话框和 Toast，
不把业务文件操作放进视图事件。

### ISettingsService

启动器和游戏设置管理：

```csharp
public interface ISettingsService
{
    LauncherSettings Launcher { get; }
    IObservable<LauncherSettings> LauncherChanged { get; }
    Task UpdateLauncherAsync(Func<LauncherSettings, LauncherSettings> update,
        CancellationToken cancellationToken = default);
    Task FlushAsync(CancellationToken cancellationToken = default);
    GameSettings GetGame(string appCode);
    IObservable<GameSettings> GameChanged { get; }
    Task UpdateGameAsync(string appCode, Func<GameSettings, GameSettings> update,
        CancellationToken cancellationToken = default);
    Task LoadAsync(CancellationToken cancellationToken = default);
}
```
**实现要点：**
- 设置持久化到 JSON 文件（%LOCALAPPDATA%\HyperLauncher\）
- LauncherChanged 是 IObservable<LauncherSettings>，提供响应式设置监听
- 设置变更时自动通知所有订阅者
- 支持首次运行时从官方启动器导入设置（importOfficialOnFirstRun: true）

### ILocalizationService

多语言支持：

```csharp
public interface ILocalizationService
{
    string Language { get; }
    IReadOnlyList<LocaleInfo> Available { get; }
    string this[string key] { get; }
    IObservable<string> LanguageChanged { get; }
    Task SetLanguageAsync(string language, CancellationToken cancellationToken = default);
}
```
**实现要点：**
- 语言资源存储在 Resources/ 目录
- 支持中文简体、中文繁体、英文
- LanguageChanged 流通知 UI 更新

### IAccountService

账号管理（密码/短信验证码登录、会话恢复）：

```csharp
public interface IAccountService
{
    IObservable<UserInfo?> User { get; }
    UserInfo? CurrentUser { get; }
    Task RestoreAsync(CancellationToken cancellationToken = default);
    Task<PhoneCodeResult> SendPhoneCodeAsync(string phone, CancellationToken cancellationToken = default);
    Task<UserInfo> SignInWithPasswordAsync(string phone, string password, CancellationToken cancellationToken = default);
    Task<UserInfo> SignInWithPhoneCodeAsync(string phone, string code, CancellationToken cancellationToken = default);
    Task SignOutAsync(CancellationToken cancellationToken = default);
}
```
**实现要点：**
- 会话 Token 通过 ITokenStore 用 DPAPI 加密存储
- 生产接口有安全验证挑战（验证码、风控等）
- User 流观察当前登录状态

### IGameRegistry

游戏安装探测与注册：

```csharp
public interface IGameRegistry
{
    IObservable<IReadOnlyList<InstalledGame>> Installed { get; }
    IReadOnlyList<InstalledGame> Current { get; }
    InstalledGame? Find(string appCode);
    IReadOnlyList<InstalledGame> FindAll(string appCode);
    Task<bool> SelectInstallationAsync(string appCode, string channelId,
        CancellationToken cancellationToken = default);
    Task RefreshAsync(CancellationToken cancellationToken = default);
    Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default);
    Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default);
}
```
**实现要点：**
- 从官方启动器安装目录探测已安装游戏，并按 appcode 聚合
- 为同一 appcode 保留多个渠道安装，`Find` 返回当前活动路径，`FindAll` 返回全部路径
- 支持多游戏（终末地、明日方舟、泡姆泡姆）
- 游戏目录按只读证据源处理，不主动写入

### IGameProcessLauncher

游戏进程启动：

```csharp
public interface IGameProcessLauncher
{
    Task<GameLaunchResult> LaunchAsync(InstalledGame game, GameSettings settings,
        CancellationToken cancellationToken = default);
}
```
**实现要点：**
- 构造正确的启动命令行参数（AppCode、渠道、渲染模式等）
- 三款游戏使用统一的启动参数构造逻辑
- 渲染模式能力统一由 KnownGames 定义（仅终末地为真）

### IGameInjectionService

启动成功前按游戏设置加载用户选择的 DLL：

```csharp
public interface IGameInjectionService
{
    GameInjectionResult Inject(int processId, GameInjectionSettings settings);
}
```

`GameInjectionSettings` 位于 `GameSettings.Injection`，因此配置天然按游戏 appcode 隔离。`Enabled=false` 或 DLL 列表为空时
直接返回成功，不打开目标进程；路径在 Win32 调用前规范化为绝对路径、限定 `.dll` 扩展名并检查文件存在。`RemoteThread`
使用 `VirtualAllocEx`、`WriteProcessMemory`、`CreateRemoteThread` 和 `LoadLibraryW`；`ThreadContext` 使用
`SuspendThread`/`GetThreadContext`/`SetThreadContext`，远程调用桩由 Iced 生成，限定 x64 `CONTEXT_FULL_AMD64`。
两种实现都通过 CsWin32 生成 API，直接使用生成的 `HANDLE.IsNull` 判断句柄。`GameProcessLauncher` 在后台线程等待注入完成，
只有全部 DLL 成功才登记运行状态；失败会终止刚启动的进程，遥测只记录方法、数量、失败索引和 Win32 错误码，不记录路径。

### IGameSelectionService

游戏选择与顺序持久化：

```csharp
public interface IGameSelectionService
{
    IObservable<Game?> Current { get; }
    Game? CurrentGame { get; }
    Task SelectAsync(string appCode, CancellationToken cancellationToken = default);
    Task ReorderAsync(IReadOnlyList<string> appCodesInOrder, CancellationToken cancellationToken = default);
}
```
**实现要点：**
- 当前选中游戏持久化到设置
- 游戏顺序可拖拽排序（ReorderGesture）
- Current 流驱动主页内容加载

### IShortcutService

桌面快捷方式管理：

```csharp
public interface IShortcutService
{
    Task<bool> CreateDesktopShortcutAsync(
        string name,
        string targetPath,
        string? arguments = null,
        string? iconPath = null,
        CancellationToken cancellationToken = default);
    bool DesktopShortcutExists(string name);
}
```
### IRunAtLoginService

开机启动注册：

```csharp
public interface IRunAtLoginService
{
    bool IsEnabled { get; }
    void SetEnabled(bool enabled);
}
```
**实现要点：**
- 使用 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 注册表
- 默认不注册，设置或注册表写入失败时必须回滚
- 启动时以持久设置为准清理残留项

### IHardwareInfo

硬件信息采集：

```csharp
public interface IHardwareInfo
{
    Task<HardwareSnapshot> GetAsync(CancellationToken ct);
}
```
### IMicrocodeService

微码通知服务（CPU 微码更新提醒）。

### ITelemetry

遥测服务（FileTelemetry 实现），将事件记录到本地文件。日志不得包含密码、验证码、Token、签名 URL 或完整账号响应。

## 更新相关服务

`DownloadHost` 把并发和速度限制同步到所有真实下载器；`GameActionService` 管理主按钮操作；`PreDownloadService` 只缓存
无密码的加密分卷；`GameInstaller` 负责正式 v2 更新中预下载缓存的 AES 解压或 `patch.url` 普通 ZIP 解压，以及 HDiff、完整文件回退、`verify_files` 校验和
`InstallJournal` 事务。正式更新不要调用官方 7z 程序集，也不能在没有对应源版本游戏目录时伪造 patch 基础文件。
