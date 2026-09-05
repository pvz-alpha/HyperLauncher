# SettingsService

> 核对日期：2026-09-02。设置服务是应用内唯一的设置写入者；接口定义位于 `HyperSDK/Abstractions/ISettingsService.cs`。

## 概述

ISettingsService 管理启动器和游戏设置，数据持久化到 JSON 文件（%LOCALAPPDATA%\HyperLauncher\），通过 IObservable 提供响应式设置变更通知。

## 接口

```csharp
public interface ISettingsService
{
    LauncherSettings Launcher { get; }
    IObservable<LauncherSettings> LauncherChanged { get; }
    Task UpdateLauncherAsync(Func<LauncherSettings, LauncherSettings> update, CancellationToken cancellationToken = default);
    Task FlushAsync(CancellationToken cancellationToken = default);
    GameSettings GetGame(string appCode);
    IObservable<GameSettings> GameChanged { get; }
    Task UpdateGameAsync(string appCode, Func<GameSettings, GameSettings> update, CancellationToken cancellationToken = default);
    Task LoadAsync(CancellationToken cancellationToken = default);
}
```
实际接口还提供 `FlushAsync`、`GetGame`、`GameChanged` 和 `LoadAsync`。`GetGame` 是同步快照读取，游戏设置按官方
`appcode` 保存。渠道实例的 `channel/sub_channel` 和所选安装路径属于安装选择状态，不会生成额外游戏条目。

## 实现

```csharp
public class SettingsService : ISettingsService
{
    private readonly BootstrapContext _bootstrap;
    private readonly bool _importOfficialOnFirstRun;
    private readonly StateSignal<LauncherSettings> _launcher;
}
```
- StateSignal<LauncherSettings> 是 ISettingsService 内部使用的 BehaviorSubject 等价物（ReactiveUI.Primitives），保存当前设置值
- LauncherChanged 暴露为 IObservable<LauncherSettings>，供 ViewModel 订阅
- UpdateLauncherAsync 使用 Func<LauncherSettings, LauncherSettings> 进行不可变更新（with 表达式）

## 启动器设置 (LauncherSettings)

```csharp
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
```
当前启动器设置还包括 `LastGameAppCode`、窗口位置、`MicrocodeNoticeAcknowledged`、`DownloadSpeedLimit`（字节/秒）和
`ReduceMotion`。默认游戏下载根目录由 `InstallLocations.DefaultParentRoot` 决定，设置为空时不应在不同服务中各自构造
备用路径。

## 游戏设置 (GameSettings)

```csharp
public record GameSettings
{
    public string AppCode { get; init; }
    public string? InstallPath { get; init; }
    public string? InstalledVersion { get; init; }
    public RenderMode RenderMode { get; init; }
    public string? LaunchArguments { get; init; }
    public string? ServerId { get; init; }
    public bool AutoPreDownload { get; init; }
}
```
- LaunchArguments 对三款游戏都有效
- AutoUpdate 暂无生产消费者，仅用于设置兼容

渠道切换实际写入游戏目录的加密 `config.ini`，不是 `settings.json` 中的 `ServerId`。当同一 appcode 下存在多个渠道安装时，
`ServerId` 记录用户选择的活动安装，硬盘上的实际渠道仍以活动路径的 `config.ini` 为准。

## 持久化

- 启动器设置和全部游戏设置：同一个 `settings.json` 文档中的 `launcher` 与 `games` 节点
- 首次运行时从官方启动器导入（importOfficialOnFirstRun: true）
- 使用 System.Text.Json 源生成 JsonSerializerContext

## 响应式通知

StateSignal<T> 在 UpdateLauncherAsync 中更新时自动通知所有 LauncherChanged 订阅者。GameHomeViewModel、MainViewModel 等通过 _settings.LauncherChanged.Subscribe(...) 接收变更。

更新采用不可变 `with` 变换：先在内存中发布新快照，再由 500ms 防抖、最长 2s 的定时器批量写盘。写盘先生成同目录临时
文件并原子替换；序列化或 I/O 失败会重新标记 dirty，避免内存状态与磁盘状态无提示地分叉。损坏的 settings 文件会被隔离，
随后使用默认值或官方首次导入值恢复。

# LocalizationService

## 概述

ILocalizationService 提供多语言支持，支持中文简体、中文繁体、英文，并通过 `LanguageChanged` 发出新的语言标签。

## 接口

```csharp
public interface ILocalizationService
{
    string this[string key] { get; }
    string Language { get; }
    IReadOnlyList<LocaleInfo> Available { get; }
    IObservable<string> LanguageChanged { get; }
    string Get(string key);
    string Format(string key, params object?[] args);
    Task SetLanguageAsync(string language, CancellationToken cancellationToken = default);
}
```
## 实现

- 语言资源存储在 Resources/ 目录
- LanguageChanged 是带语言标签的 Signal，在语言切换时触发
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
