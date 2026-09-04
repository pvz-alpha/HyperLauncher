# 架构概览

> 核对日期：2026-09-02。本文只描述当前代码；`Temp/` 中的逆向报告是证据资料，不是实现接口。

## 技术栈

| 层面 | 技术 | 说明 |
|------|------|------|
| **UI 框架** | Avalonia 12.1 | 跨平台 XAML UI，仅 Windows x64 目标 |
| **MVVM** | ReactiveUI + ReactiveUI.Primitives | 函数式响应式编程，lean 发行线 |
| **DI** | Microsoft.Extensions.DependencyInjection 10.0 | 泛型注册 + AOT 源生成器 |
| **视频解码** | FFmpeg.AutoGen 9.0 | 静态绑定，自定义 AVIO 内存读取 |
| **HTTP** | System.Net.Http + LauncherHttpClientFactory | 连接池、超时、HTTP/2 |
| **JSON** | System.Text.Json + JsonSerializerContext | 源生成，AOT 兼容 |
| **AOT** | Native AOT (net11.0) | 完整 AOT 编译，无 JIT |
| **语言** | C# 14 (.NET 11 Preview) | field 关键字、Lock 类型 |

## 项目层级

```
HyperLauncher.slnx
├── HyperLauncher/          # 主项目：UI + ViewModel + 启动入口
│   ├── Composition/        # DI 容器（AppHost）
│   ├── Controls/           # 自定义控件（GameRail、FfmpegVideoSurface 等）
│   ├── Converters/         # 值转换器
│   ├── Extensions/         # 扩展方法
│   ├── Services/           # 应用级服务（TrayLifecycle、SafeLink）
│   ├── ViewModels/         # ViewModel 层（含 Dialogs 子目录）
│   └── Views/              # View 层（含 Pages、Dialogs、Panels 子目录）
├── HyperSDK/               # 业务层：不引用 Avalonia
│   ├── Abstractions/       # 接口定义（UI 通过此层访问服务）
│   ├── Api/                # 启动器 HTTP API 客户端
│   ├── Content/            # 媒体缓存、响应缓存
│   ├── Download/           # 下载引擎（分块、限速、恢复）
│   ├── Games/              # 游戏注册、安装探测、启动
│   ├── Install/            # 安装、更新、校验（含 HDiff 补丁）
│   ├── Localization/       # 多语言
│   ├── Models/             # 领域模型
│   ├── Orchestration/      # 主按钮、预下载、完整性校验编排
│   ├── Platform/           # 平台抽象（硬件信息、开机启动）
│   ├── Selection/          # 游戏选择与顺序持久化
│   ├── Session/            # 账号、会话、Token 存储
│   └── Storage/            # 启动器与游戏设置
├── HyperSDK.Tests/         # 单元测试
├── Temp/                   # 研究归档（不参与构建）
└── runtimes/               # 原生 FFmpeg 库
```
## 关键设计决策

### 1. Native AOT 优先

整个项目以 Native AOT 为目标（PublishAot=true），所有代码路径必须兼容：

- **DI**：泛型 AddSingleton<T>() 由 .NET 11 的源生成器生成构造代码，避免运行时反射
- **JSON**：使用 JsonSerializerContext 源生成，不用 JsonSerializer.Deserialize<T>()
- **XAML**：编译绑定（x:CompileBindings="True"），避免反射路径
- **互操作**：P/Invoke 用源生成 LibraryImport，FFmpeg.AutoGen 静态绑定是 AOT 安全的

### 2. ReactiveUI.Primitives lean 分支

不使用 System.Reactive，改用 ReactiveUI.Primitives：

| 传统 ReactiveUI / Rx | 本项目 Primitives |
|---|---|
| Subject<T> / BehaviorSubject<T> | Signal<T> / StateSignal<T> |
| IScheduler | ISequencer |
| Unit | RxVoid |
| CompositeDisposable | MultipleDisposable |

### 3. HyperSDK 不引用 Avalonia

业务层（HyperSDK）与 UI 框架完全解耦。UI 通过 HyperSDK/Abstractions/ 接口访问业务服务，服务实现在 HyperSDK 中。这保证业务逻辑可独立测试，且不依赖 UI 框架。

### 4. 静态绑定 FFmpeg

使用 FFmpeg.AutoGen 静态绑定（DllImport），原生库放在 untimes/win-x64/native/。通过 ffmpeg.RootPath 显式指定路径。视频解码使用自定义 AVIO 从内存读取，支持清除缓存后继续播放。

### 5. 显式属性通知

运行时边界：启动器只面向 Windows x64 发布。`HyperLauncher` 可以引用 Avalonia 和桌面平台服务，`HyperSDK` 不得引用
Avalonia，因此下载、清单、补丁、会话和设置都能在无窗口环境中测试。`HyperSDK.Tests` 使用临时目录和本地 HTTP handler，
不需要启动官方启动器，也不应写入官方游戏目录。

一次更新由三类身份共同约束：游戏 UUID 决定目录和服务状态，`AppCode/channel/sub_channel` 决定官方接口上下文，源版本
和目标版本决定分卷、预下载缓存和补丁清单是否可复用。缺少任一身份时宁可回退到完整文件或拒绝操作，也不能混用不同版本
的 CDN URL。

ViewModel 属性使用 this.RaiseAndSetIfChanged(ref field, value) 进行 ReactiveUI 响应式通知。计算属性使用 ObservableAsPropertyHelper + ToProperty 派生。field 关键字（C# 14）减少样板。
