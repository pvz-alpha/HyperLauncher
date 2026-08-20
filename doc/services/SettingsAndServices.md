# SettingsService

## 概述

ISettingsService 管理启动器和游戏设置，数据持久化到 JSON 文件（%LOCALAPPDATA%\HyperLauncher\），通过 IObservable 提供响应式设置变更通知。

## 接口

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

## 实现

`csharp
public class SettingsService : ISettingsService
{
    private readonly BootstrapContext _bootstrap;
    private readonly bool _importOfficialOnFirstRun;
    private readonly StateSignal<LauncherSettings> _launcher;
}
`

- StateSignal<LauncherSettings> 是 ISettingsService 内部使用的 BehaviorSubject 等价物（ReactiveUI.Primitives），保存当前设置值
- LauncherChanged 暴露为 IObservable<LauncherSettings>，供 ViewModel 订阅
- UpdateLauncherAsync 使用 Func<LauncherSettings, LauncherSettings> 进行不可变更新（with 表达式）

## 启动器设置 (LauncherSettings)

`csharp
public record LauncherSettings
{
    public bool DynamicWallpaper { get; init; }
    public bool ReduceMotion { get; init; }
    public bool ImmersionMode { get; init; }
    public bool RunAtLogin { get; init; }
    public bool CloseToTray { get; init; }
    public int MaxParallelDownloads { get; init; }
    public int DownloadSpeedLimit { get; init; }
    public string Language { get; init; }
    public string InstallRoot { get; init; }
    public IReadOnlyList<string> GameOrder { get; init; }
}
`

## 游戏设置 (GameSettings)

`csharp
public record GameSettings
{
    public string InstallPath { get; init; }
    public bool UseDirectX11 { get; init; }
    public string LaunchArguments { get; init; }
    public bool AutoUpdate { get; init; }
}
`

- LaunchArguments 对三款游戏都有效
- AutoUpdate 暂无生产消费者，仅用于设置兼容

## 持久化

- 启动器设置：settings.json
- 游戏设置：game_{appCode}.json
- 首次运行时从官方启动器导入（importOfficialOnFirstRun: true）
- 使用 System.Text.Json 源生成 JsonSerializerContext

## 响应式通知

StateSignal<T> 在 UpdateLauncherAsync 中更新时自动通知所有 LauncherChanged 订阅者。GameHomeViewModel、MainViewModel 等通过 _settings.LauncherChanged.Subscribe(...) 接收变更。

# LocalizationService

## 概述

ILocalizationService 提供多语言支持，支持中文简体、中文繁体、英文。

## 接口

`csharp
public interface ILocalizationService
{
    string this[string key] { get; }
    IObservable<RxVoid> LanguageChanged { get; }
}
`

## 实现

- 语言资源存储在 Resources/ 目录
- LanguageChanged 是 Signal<RxVoid>（Subject 等价物），在语言切换时触发
- 所有 ViewModel 通过 LanguageChanged.Subscribe(...) 或 LanguageChanged.Select(_ => ...).ToProperty(...) 响应语言变化

# TrayLifecycleService

## 概述

实现关闭到托盘、托盘菜单、双击恢复和第二实例唤醒。

## 功能

- 拦截窗口关闭事件（ShutdownRequested），ShowInTaskbar = false 隐藏到托盘
- 托盘右键菜单：显示、退出
- 双击托盘图标恢复窗口（ShowInTaskbar = true + Activate()）
- 第二实例启动时通过 SingleInstanceGuard 激活已有窗口
- 不阻止系统关机或显式退出

# 其他服务

## INavigationService

页面导航：CurrentPage（AppPage）、NavigateTo(AppPage)。

## IDialogService

对话框管理：Show(AppDialog) 打开指定对话框。

## IToastService

消息提示：Show(string message)。

## IShortcutService

桌面快捷方式：Create(Game, GameLaunchProfile) / Delete(Game)。

## IRunAtLoginService

开机启动：SetEnabled(bool)，使用 HKCU\Software\Microsoft\Windows\CurrentVersion\Run 注册表。

## IHardwareInfo

硬件信息采集：GetAsync(CancellationToken) 返回 HardwareSnapshot。

## IMicrocodeService

CPU 微码更新提醒。

## ITelemetry

遥测：FileTelemetry 实现，将事件记录到本地文件。