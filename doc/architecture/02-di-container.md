# 依赖注入容器（AppHost 与 CliHost）

项目采用 `Microsoft.Extensions.DependencyInjection 11.0.0`，GUI 与 CLI 各自维护独立的组合根，禁止在业务服务或 ViewModel 中散落隐式服务定位。

- **GUI 组合根**：[HyperLauncher/Composition/AppHost.cs](../../HyperLauncher/Composition/AppHost.cs)
- **对话框工厂**：[HyperLauncher/Composition/DialogViewModelFactory.cs](../../HyperLauncher/Composition/DialogViewModelFactory.cs)
- **CLI 组合根**：[HyperLauncher.Cli/Composition/CliHost.cs](../../HyperLauncher.Cli/Composition/CliHost.cs)

---

## 1. GUI 组合根（`AppHost`）生命周期

`AppHost` 是进程唯一的 GUI 静态组合根，在 `App.OnFrameworkInitializationCompleted()` 中构建一次，在应用退出时通过 `AppHost.Shutdown()` 释放 `ServiceProvider`（级联释放 `SettingsService`、`GameProcessLauncher`、`DownloadHost`、`MediaFileCache`、`GuiMcpServer` 等 `IDisposable` 单例）。

```csharp
public static IServiceProvider Build(BootstrapContext bootstrap, ISingleInstanceGuard? guard = null)
{
    var services = new ServiceCollection();
    AddServices(services, bootstrap, guard);
    AddViewModels(services);
    _services = services.BuildServiceProvider();
    return _services;
}
```

- `AppHost.Get<T>()`：仅在组合边界（如 `App`、`MainWindow`、`GuiMcpOperations` 等入口）解析服务。
- `AppHost.GetForDesign<T>()` / `DesignBuild()`：仅供 XAML 设计器无参构造函数使用。

---

## 2. `AddServices` 的四种注册模式

### 模式 A：普通泛型注册（AOT 首选）
无运行时特殊参数的服务直接注册为 `AddSingleton<TInterface, TImpl>()` 或 `AddSingleton<T>()`，由编译期构造路径保证 AOT 兼容：

```csharp
services.AddSingleton<ITelemetry, FileTelemetry>();
services.AddSingleton<IHardwareInfo, HardwareInfo>();
services.AddSingleton<LauncherHardwareRulesClient>();
services.AddSingleton<IMicrocodeService, MicrocodeService>();
services.AddSingleton<IShortcutService, ShortcutService>();
services.AddSingleton<IRunAtLoginService, WindowsRunAtLoginService>();
services.AddSingleton<IGameRegistry, GameRegistry>();
services.AddSingleton<IGameInjectionService, WindowsGameInjectionService>();
services.AddSingleton<IPatchApplier, NativeHdiffPatchApplier>();
services.AddSingleton<IIntegrityService, IntegrityService>();
services.AddSingleton<IChannelSwitchService, ChannelSwitchService>();
```

### 模式 B：Keyed Services（按发行方/用途区分同类型依赖）
当同一服务类型需要按区域或 HTTP 策略区分多个实例时，使用 `AddKeyedSingleton`：

| Key | 服务类型 | 用途 |
| :--- | :--- | :--- |
| `LauncherRegion.Global` | `LauncherApiClient` | GRYPHLINE 国际服 API 客户端 |
| `nameof(AccountService)` | `HttpClient` | 禁用自动重定向（`allowAutoRedirect: false`），用于账号登录与换码 |
| `LauncherRegion.Global` | `AccountService` | 国际服独立账号服务与独立 `TokenStore` |

`RegionalAccountService` 聚合默认国服 `AccountService` 与 `[FromKeyedServices(LauncherRegion.Global)] AccountService`，按当前发行方切换活动会话并对外暴露为 `IAccountService`。

### 模式 C：具体类型注册 + 接口转发（共享同一实例）
当 GUI 内部需要具体类型能力，而其他层只需接口时，先注册具体类再转发接口：

```csharp
services.AddSingleton<DiskResponseCache>();
services.AddSingleton<IResponseCache>(sp => sp.GetRequiredService<DiskResponseCache>());

services.AddSingleton<RegionalAccountService>();
services.AddSingleton<IAccountService>(sp => sp.GetRequiredService<RegionalAccountService>());

services.AddSingleton<GameCatalogService>();
services.AddSingleton<IGameCatalogService>(sp => sp.GetRequiredService<GameCatalogService>());
services.AddSingleton<IGameStateSink>(sp => sp.GetRequiredService<GameCatalogService>());

services.AddSingleton<GameActionService>();
services.AddSingleton<IGameActionService>(sp => sp.GetRequiredService<GameActionService>());

services.AddSingleton<PreDownloadService>();
services.AddSingleton<IPreDownloadService>(sp => sp.GetRequiredService<PreDownloadService>());
```

### 模式 D：显式工厂（含运行时配置或初始化副作用）
用于注入 `BootstrapContext` 衍生选项、绑定设置或开启 GUI 专用能力：

```csharp
services.AddSingleton<ISettingsService>(sp => new SettingsService(
    sp.GetRequiredService<BootstrapContext>(), importOfficialOnFirstRun: true));

services.AddSingleton<IGameProcessLauncher>(sp => new GameProcessLauncher(
    sp.GetRequiredService<BootstrapContext>(), sp.GetRequiredService<ISettingsService>(),
    localization: sp.GetRequiredService<ILocalizationService>(), telemetry: sp.GetRequiredService<ITelemetry>(),
    injection: sp.GetRequiredService<IGameInjectionService>(), writeLauncherMetadata: true));

services.AddSingleton<DownloadHost>(sp =>
{
    var host = new DownloadHost(new OrchestrationOptions
    {
        ScheduleGameDownloads = true,
        KeepSystemAwakeDuringGameTasks = true,
        Installer = new InstallerOptions { PatchConcurrency = Math.Min(4, Environment.ProcessorCount) },
    });
    host.BindSettings(sp.GetRequiredService<ISettingsService>());
    return host;
});
```

### GUI 专属应用服务与 MCP 服务
除 `HyperSDK` 业务服务外，`AddServices` 还注册：
- **业务流与平台服务**：`ContentLinkService`、`CharacterBindingService`、`GameUninstallSurveyService`、`GameUninstallFlow`、`LauncherProtocolGate`、`GameIntegrityFlow`、`GamePrimaryActionFlow`、`GamePurchaseGate`、`EndfieldDriverAdvisory`、`RunningGameGuard`、`LauncherShortcutService`、`IToastService`、`IDialogService`、`INavigationService`。
- **MCP 工具与宿主**：`GameMcpStateReader`、`GameMcpToolset`、`GuiMcpOperations`、`GuiMcpPresentationTools`、`AccountMcpTools`、`GuiMcpAccountTools`、`GuiMcpCharacterTools`、`SettingsMcpTools`、`GuiMcpSettingsTools`、`GuiMcpServer`。

---

## 3. `AddViewModels` 与 `DialogViewModelFactory`

所有长期存活的页面/壳层 ViewModel 与对话框工厂集中注册在 `AddViewModels`：

```csharp
private static void AddViewModels(IServiceCollection services)
{
    services.AddSingleton<MainViewModel>();
    services.AddSingleton<GameHomeViewModel>();
    services.AddSingleton<AllGamesViewModel>();
    services.AddSingleton<GameRailViewModel>();
    services.AddSingleton<BannerCarouselViewModel>();
    services.AddSingleton<NoticePanelViewModel>();
    services.AddSingleton<PrimaryActionViewModel>();
    services.AddSingleton<DialogViewModelFactory>();
}
```

短生命周期的对话框 ViewModel 不注册为容器单例，而是由 `DialogViewModelFactory.Create(DialogRequest request, IDialogPlatform platform)` 按请求即时构造（涵盖 `LauncherSettings`、`GameSettings`、`PersonalCenter`、`Login`、`AccountRestricted`、`MessageCenter`、`Activity`、`MicrocodeNotice`），依赖均从 `IServiceProvider` 解析，避免在 ViewModel 内部引入静态 `Resolve<T>()`。

---

## 4. CLI 组合根（`CliHost`）

`HyperLauncher.Cli/Composition/CliHost.cs` 构建无 Avalonia、无 GUI 服务的精简 `ServiceProvider`：
- 注册 `BootstrapContext`、`FileTelemetry`、`SettingsService`、`LocalizationService`、`LauncherApiClient`、`DiskResponseCache`、`AccountService`、`ContentService`、`GameRegistry`、`WindowsGameInjectionService`、`GameProcessLauncher`、`DownloadHost`、`GameCatalogService`、`GameSelectionService`、`LiveGameContentResolver`、`IntegrityService`、`ChannelSwitchService`、`GameActionService`、`PreDownloadService` 及 `CliOperationService`。
- 命令行结束后随 `using var services = CliHost.Build(...)` 自动释放全部资源。
