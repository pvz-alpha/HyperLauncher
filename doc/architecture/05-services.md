# 服务层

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

`csharp
public static class SafeLink
{
    public static void Open(string? url);
}
`

### UiServices

UI 辅助服务，提供窗口句柄、DPI 缩放等信息。

## 业务层服务（HyperSDK）

### ISettingsService

启动器和游戏设置管理：

`csharp
public interface ISettingsService
{
    LauncherSettings Launcher { get; }
    IObservable<LauncherSettings> LauncherChanged { get; }
    Task<GameSettings> GetGameSettingsAsync(string appCode);
    Task UpdateLauncherAsync(Func<LauncherSettings, LauncherSettings> update);
    Task UpdateGameAsync(string appCode, Func<GameSettings, GameSettings> update);
}
`

**实现要点：**
- 设置持久化到 JSON 文件（%LOCALAPPDATA%\HyperLauncher\）
- LauncherChanged 是 IObservable<LauncherSettings>，提供响应式设置监听
- 设置变更时自动通知所有订阅者
- 支持首次运行时从官方启动器导入设置（importOfficialOnFirstRun: true）

### ILocalizationService

多语言支持：

`csharp
public interface ILocalizationService
{
    string this[string key] { get; }
    IObservable<Unit> LanguageChanged { get; }
}
`

**实现要点：**
- 语言资源存储在 Resources/ 目录
- 支持中文简体、中文繁体、英文
- LanguageChanged 流通知 UI 更新

### IAccountService

账号管理（密码/短信验证码登录、会话恢复）：

`csharp
public interface IAccountService
{
    IObservable<UserInfo?> User { get; }
    Task LoginAsync(string account, string password);
    Task LoginBySmsAsync(string phone, string code);
    Task RestoreAsync();
    Task LogoutAsync();
}
`

**实现要点：**
- 会话 Token 通过 ITokenStore 用 DPAPI 加密存储
- 生产接口有安全验证挑战（验证码、风控等）
- User 流观察当前登录状态

### IGameRegistry

游戏安装探测与注册：

`csharp
public interface IGameRegistry
{
    IObservable<IReadOnlyList<Game>> Current { get; }
    Task RefreshAsync();
    InstallLocation? FindInstall(Game game);
}
`

**实现要点：**
- 从官方启动器安装目录探测已安装游戏
- 支持多游戏（终末地、明日方舟、泡姆泡姆）
- 游戏目录按只读证据源处理，不主动写入

### IGameProcessLauncher

游戏进程启动：

`csharp
public interface IGameProcessLauncher
{
    Task LaunchAsync(Game game, GameLaunchProfile profile);
}
`

**实现要点：**
- 构造正确的启动命令行参数（AppCode、渠道、渲染模式等）
- 三款游戏使用统一的启动参数构造逻辑
- 渲染模式能力统一由 KnownGames 定义（仅终末地为真）

### IGameSelectionService

游戏选择与顺序持久化：

`csharp
public interface IGameSelectionService
{
    IObservable<Game?> Current { get; }
    Game? CurrentGame { get; }
    Task SelectAsync(Game game);
    IObservable<IReadOnlyList<Game>> Order { get; }
}
`

**实现要点：**
- 当前选中游戏持久化到设置
- 游戏顺序可拖拽排序（ReorderGesture）
- Current 流驱动主页内容加载

### IShortcutService

桌面快捷方式管理：

`csharp
public interface IShortcutService
{
    void Create(Game game, GameLaunchProfile profile);
    void Delete(Game game);
}
`

### IRunAtLoginService

开机启动注册：

`csharp
public interface IRunAtLoginService
{
    void SetEnabled(bool enabled);
}
`

**实现要点：**
- 使用 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 注册表
- 默认不注册，设置或注册表写入失败时必须回滚
- 启动时以持久设置为准清理残留项

### IHardwareInfo

硬件信息采集：

`csharp
public interface IHardwareInfo
{
    Task<HardwareSnapshot> GetAsync(CancellationToken ct);
}
`

### IMicrocodeService

微码通知服务（CPU 微码更新提醒）。

### ITelemetry

遥测服务（FileTelemetry 实现），将事件记录到本地文件。