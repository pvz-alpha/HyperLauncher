# HyperLauncher 技术文档

本文档以当前代码和生产接口实测为准，说明 HyperLauncher 的运行时结构、状态流、更新管线和 UI 实现方式。
`Temp/` 下的逆向材料只用于解释官方行为的证据来源，不是实现规范；发生冲突时以代码、生产响应和实际运行结果为准。

文档状态：2026-09-04。本文档描述的是 Windows x64、.NET 11 Preview 7、Avalonia 12.1 的当前实现，旧文档中的接口签名和示例
可能已经过时，具体以 `HyperSDK/Abstractions/` 和 `HyperLauncher/Composition/AppHost.cs` 为准。

## 从这里开始

完整设计说明见 [当前架构设计](architecture/current-design.md)。它按一次用户操作的调用链组织内容，适合新接手者从启动、选择游戏、下载到弹窗逐层阅读。

| 主题 | 入口 |
| --- | --- |
| 分层、启动和依赖注入 | [当前架构设计：启动与组合根](architecture/current-design.md#1-启动与组合根) |
| ReactiveUI.Primitives 生命周期 | [当前架构设计：状态与生命周期](architecture/current-design.md#3-状态与生命周期) |
| 主题资源与 `ControlTheme` | [当前架构设计：主题系统](architecture/current-design.md#4-主题系统) |
| 游戏主页、背景和轮播 | [当前架构设计：主页渲染](architecture/current-design.md#5-主页渲染) |
| 对话框、确认框和浮层 | [当前架构设计：弹层系统](architecture/current-design.md#6-弹层系统) |
| 下载浮窗、预下载和更新 | [当前架构设计：安装与下载](architecture/current-design.md#7-安装与下载) |
| 渠道切换、缓存和验证边界 | [当前架构设计：业务服务](architecture/current-design.md#8-业务服务与数据安全) |

## 关键调用链

### 启动器启动

`Program.Main` 建立单实例门禁并启动 Avalonia，`App` 调用 `AppHost.Build` 构造组合根。设置加载、开机启动项同步、
托盘生命周期和主窗口创建在 UI 首帧前完成；账号恢复、注册表刷新、主页内容和预下载刷新随后并行执行。任何网络请求
都不能成为窗口首帧的同步前置条件。

### 游戏主页

`IGameSelectionService.Current` 发出当前游戏后，`GameHomeViewModel` 以选择代次取消旧内容请求，同时更新背景、公告、轮播、
热点、媒体侧栏、角色看板和 `PrimaryActionViewModel`。视图只负责生命周期、指针悬停和动画；下载、安装和更新由
`GameActionService`、`PreDownloadService` 与 `GameInstaller` 执行。

### 官方 v2 更新

`LiveGameContentResolver` 通过 `batch_proxy` 携带当前安装版本请求响应。`pre_patch` 阶段只下载没有密码的加密分卷并记录
源/目标版本；正式 `patch` 阶段取得 `cd_key` 后，只有同身份分卷完整命中时才复用并解密它们，否则下载 `patch.url` 的
普通 ZIP。两条来源都校验分卷和元数据，读取 `patch.json` 和加密 `verify_files`，执行 `HDIFFSF20` 或完整文件回退。
文件复制完成后按 `verify_files` 的 `move`/`patch` 子集校验，再处理删除清单并提交安装状态。

### 主题与浮窗

游戏主题由 `GameTheme` 表示。主按钮、预下载按钮、公告、看板和对话框分别通过伪类、资源键或资源转换器取得对应
画刷。主按钮与预下载按钮各自维护悬停标志和 `Popup`，下载卡只读显示百分比、数量、速度和剩余时间，不参与操作输入。

## 专题文档

旧专题文档仍保留，适合查询单个模块的代码细节：

- [架构旧版概览](architecture/01-overview.md)、[DI 容器](architecture/02-di-container.md)、[ViewModel 层](architecture/03-viewmodel-layer.md)、[View 层](architecture/04-view-layer.md)、[服务层](architecture/05-services.md)
- [ViewModel 详解](viewmodels/)、[View 详解](views/)、[服务实现](services/SettingsAndServices.md)
- [媒体管线](features/media-pipeline.md)、[UI 动画](features/ui-animations.md)、[FFmpeg 视频控件](features/ffmpeg-video-surface.md)
- [HyperSDK 业务层](hyperSDK/README.md)，以及 [API](hyperSDK/api-client.md)、[缓存](hyperSDK/content-cache.md)、[游戏系统](hyperSDK/games.md)、[编排](hyperSDK/orchestration.md)、[下载/安装/会话](hyperSDK/download-install-session.md)

## 验证基线

```powershell
dotnet restore HyperLauncher.slnx
dotnet build HyperLauncher.slnx -c Debug
dotnet test HyperLauncher.slnx -c Debug --no-build
dotnet publish HyperLauncher/HyperLauncher.csproj -c Release -r win-x64 /p:PublishAot=true
```

单元测试覆盖纯逻辑、清单解析、预下载状态和隔离安装事务；当前共 99 项测试。全新安装已按官方 `pkg.packs[]` 普通 ZIP 分卷链路下载、校验、解压和补偿缺失文件。明日方舟 `76.0.0 -> 77.0.0` 预下载已
实测完成并验证重复复用，`75.0.0 -> 76.0.0` 的 AES `patch.patches[]` 已实测下载、解压和元数据解析，但无缓存时的
正式普通 `patch.url` 只做了 Range 格式/长度确认，没有完整下载；也没有 75.0.0 基础目录，因此未伪造最终替换。
真实大文件暂停恢复、权限、磁盘不足、跨机器恢复和完整 UI 自动化仍需单独验证。只要改动涉及视图、
主题、弹窗或动画，还应在 `1312 x 754` 窗口中检查正常态、三款游戏主题色、悬停态、弹层边界和减少动态效果设置。
