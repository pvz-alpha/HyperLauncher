# HyperLauncher 技术文档

本文档以当前代码为准，说明 HyperLauncher 的运行时结构、状态流和 UI 实现方式。`Temp/` 下的逆向材料只用于解释官方行为的证据来源，不是实现规范。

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

单元测试覆盖纯逻辑、清单解析、预下载状态和隔离安装事务；真实大文件下载、完整 UI 自动化、权限和跨机器恢复仍需单独验证。只要改动涉及视图、主题、弹窗或动画，还应在 `1312 x 754` 窗口中检查正常态、悬停态、弹层边界和减少动态效果设置。
