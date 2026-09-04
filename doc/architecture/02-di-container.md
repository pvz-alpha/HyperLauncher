# DI 容器

> 核对日期：2026-09-02。服务注册以 `HyperLauncher/Composition/AppHost.cs` 为准；普通构造函数服务优先使用泛型注册。

## 概述

项目的 DI 容器由 HyperLauncher/Composition/AppHost.cs 实现，是一个静态类，持有 IServiceProvider。

```csharp
public static class AppHost
{
    private static IServiceProvider? _services;

    public static IServiceProvider Build(BootstrapContext bootstrap, ISingleInstanceGuard? guard = null)
    {
        var services = new ServiceCollection();
        AddServices(services, bootstrap, guard);  // 服务注册
        AddViewModels(services);                  // ViewModel 注册
        _services = services.BuildServiceProvider();
        return _services;
    }
}
```
## 注册方式

当前注册分为三种情形：

1. **直接泛型注册**：构造函数依赖都能由容器解析时使用 `AddSingleton<IService, Service>()`，例如账号、注册表、进程
   启动、选择、完整性和渠道切换服务。
2. **具体类型加接口转发**：一个实例需要同时作为具体类型和多个接口使用时，先注册具体类型，再用
   `sp.GetRequiredService<T>()` 转发，避免容器创建两个实例。`GameCatalogService`、`GameActionService` 和
   `PreDownloadService` 属于此类。
3. **显式工厂**：只有需要运行时参数、配置导入、共享 HTTP 客户端或初始化副作用时才使用工厂。`SettingsService`、
   `DownloadHost`、`LiveGameContentResolver` 和 `DownloadCacheService` 使用此方式；不能为了“保险”给普通服务写冗余 lambda。

### 1. 泛型注册（推荐）

对于构造参数均可从 DI 解析的服务，使用泛型注册。.NET 11 Preview 的 DI 源生成器会在编译期生成 AOT 安全的构造代码：

```csharp
services.AddSingleton<ITelemetry, FileTelemetry>();
services.AddSingleton<IGameSelectionService, GameSelectionService>();
services.AddSingleton<ITokenStore, TokenStore>();
```
包含可选参数（默认值）的构造函数也支持泛型注册，源生成器会使用默认值。

### 2. 显式工厂（lambda）

当服务需要特殊构造逻辑时使用显式工厂：

```csharp
// 传递命名参数/特定值
services.AddSingleton<ISettingsService>(sp => new SettingsService(
    sp.GetRequiredService<BootstrapContext>(), importOfficialOnFirstRun: true));

// 初始化后调用方法
services.AddSingleton<DownloadHost>(sp =>
{
    var host = new DownloadHost();
    host.BindSettings(sp.GetRequiredService<ISettingsService>());
    return host;
});
```
### 3. 转发注册

将同一实例暴露为多个接口（避免泛型注册创建第二个实例）：

```csharp
services.AddSingleton<GameCatalogService>();
services.AddSingleton<IGameCatalogService>(sp => sp.GetRequiredService<GameCatalogService>());
services.AddSingleton<IGameStateSink>(sp => sp.GetRequiredService<GameCatalogService>());
```
## ViewModel 注册

ViewModel 统一注册在 AddViewModels 方法中，与 AddServices 分开：

```csharp
private static void AddViewModels(IServiceCollection services)
{
    services.AddSingleton<MainViewModel>();
    services.AddSingleton<GameHomeViewModel>();
    services.AddSingleton<AllGamesViewModel>();
    services.AddSingleton<GameRailViewModel>();
    services.AddSingleton<NoticePanelViewModel>();
    services.AddSingleton<PrimaryActionViewModel>();
}
```
页面级 ViewModel 使用 Singleton 生命周期（保持状态，跨页面切换复用）。对话框 ViewModel 暂未迁移到 DI（含运行时参数）。

## 解析

- **构造注入**：MainViewModel 等通过 DI 构造函数注入依赖
- **静态访问**：AppHost.Get<T>() 提供便捷的静态解析（App.axaml.cs 等处使用）
- **ViewModel 解析**：视图代码通过 AppHost.Get<XxxViewModel>() 获取已注册的 ViewModel 实例

## AOT 兼容性

.NET 11 Preview 的 Microsoft.Extensions.DependencyInjection 包含源生成器，在 PublishAot=true 时自动为 AddSingleton<T>() 等泛型注册生成无反射的构造代码。项目已验证通过 AOT 发布。

## 设计时支持

AppHost.GetForDesign<T>() 在 AppHost.Build() 尚未运行时自动调用 Build() 提供设计时数据，供 XAML 设计器使用。
