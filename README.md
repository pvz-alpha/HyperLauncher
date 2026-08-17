# HyperLauncher

HyperLauncher 是一个使用 C#、.NET 10 和 Avalonia 实现的非官方 Windows 鹰角游戏启动器项目。项目目标是复现官方启动器的主要交互和业务能力，同时保持原生桌面应用架构，不嵌入网页作为主界面。

> 项目仍在开发和验证阶段，与鹰角网络无隶属或授权关系。请勿将当前版本视为稳定发行版，也不要在没有备份的情况下用于重要游戏安装。

## 当前状态

截至 2026-08-17，项目已能构建并运行，当前界面基线为官方启动器风格的固定尺寸窗口。以下内容已有实际代码路径或已在本机界面中验证：

- 明日方舟、明日方舟：终末地、泡姆泡姆的游戏目录和已安装状态探测。
- 游戏主页、左侧游戏栏、全部游戏页、拖动排序和排序持久化。
- 生产环境公告、轮播图、游戏标识、静态壁纸、视频壁纸、热点入口和右侧媒体栏。
- 静态/动态壁纸切换、公告滚动、媒体二维码/工具弹层和角色看板入口。
- 下载、安装、更新、校验、修复、预下载和启动游戏的服务层及界面状态编排。
- 国内账号密码登录、短信验证码登录、会话加密存储和恢复的代码路径。
- 设置、消息中心、个人中心、游戏设置、完整性检查、提示消息和单实例运行。
- 中文等多语言资源、按游戏切换主题色、远程内容磁盘缓存和离线回退。

这些功能的存在不等于所有真实环境分支都已完成端到端验证。尤其要注意以下边界：

- 账号安全验证挑战、国际服账号流程以及真实账号登录仍缺少充分验证。
- 下载、安装、更新和修复涉及大文件、权限、磁盘空间及不同历史版本，尚无系统化自动测试覆盖。
- HDiff 增量补丁尚未实现；相关场景目前需要回退到完整文件下载。
- 托盘、开机启动和启动器自更新目前主要存在设置字段或界面，完整系统行为仍需补齐。
- 已有启动命令行与游戏能力的单元测试，但下载、安装和 UI 仍缺少系统化自动测试。
- UI 仍处于持续对照官方启动器调整的阶段，不能用完成度百分比替代逐项实测。

## 项目结构

| 路径 | 职责 |
|---|---|
| `HyperLauncher/` | Avalonia 桌面应用，包括窗口、页面、控件、主题、视图模型和 UI 服务。 |
| `HyperSDK/` | 不依赖 Avalonia 的业务层，包括 API、内容缓存、账号、设置、下载、安装、校验、游戏探测和进程启动。 |
| `HyperSDK.Tests/` | HyperSDK 的单元测试，目前覆盖游戏能力与启动命令行构造。 |
| `Temp/` | 官方启动器研究材料、抓取结果和历史交接文档，不参与构建。其中文档状态见 `Temp/README.md`。 |
| `Directory.Build.props` | 全局目标框架、平台、AOT/裁剪分析和运行时特性开关。 |
| `HyperLauncher.slnx` | 解决方案入口。 |

## 技术栈

- .NET SDK `10.0.400`，目标框架 `net10.0`
- Windows x64，自包含发布
- Avalonia `12.1.0`
- ReactiveUI.Avalonia `12.0.3`
- FFmpegVideoPlayer.Avalonia `3.0.2`
- AngleSharp `1.5.0`
- Microsoft.Extensions.DependencyInjection `10.0.0`
- System.Reactive `6.0.1`

## 构建与运行

要求 Windows 10/11 x64 和 `global.json` 指定的 .NET 10 SDK。

```powershell
dotnet restore HyperLauncher.slnx
dotnet build HyperLauncher.slnx -c Debug
dotnet test HyperLauncher.slnx -c Debug --no-build
dotnet run --project HyperLauncher\HyperLauncher.csproj -c Debug
```

发布 Windows x64 Native AOT 版本：

```powershell
dotnet publish HyperLauncher\HyperLauncher.csproj -c Release -r win-x64 /p:PublishAot=true
```

发布产物默认位于：

```text
HyperLauncher\bin\Release\net10.0\win-x64\publish\
```

验证改动时至少应完成 Debug 构建和单元测试，并实际运行对应界面；涉及 AOT、裁剪、JSON、COM 或原生库的改动还应执行 Release 发布。现有单元测试不能替代真实账号、游戏下载和 UI 交互验证。

## 游戏设置边界

- DirectX 11/Vulkan 渲染模式仅适用于终末地；界面、快捷菜单和实际启动命令均使用同一能力定义。
- 自定义启动命令行是三款游戏的通用设置，会进入实际游戏启动参数和桌面快捷方式。
- 游戏自动更新目前没有执行链路，因此不在游戏设置界面中展示；模型字段仅为兼容已有设置保留。

## 窗口与界面基线

- 主窗口固定为 `1312 x 754`，不可缩放。
- 外层保留 `16px` 透明阴影区。
- 左侧游戏栏宽 `88px`，与右侧页面之间保留 `8px` 透明细缝。
- 主题强调色必须随游戏变化，不能固定写成终末地黄色。
- 视频背景启用时，透明或半透明覆盖层应能透出视频，不能用静态截图伪装动态背景。
- 右侧媒体栏使用生产接口数据，工具网格和二维码弹层依靠跨 `Popup` 悬停状态保持打开。

## 本地数据

默认数据目录为：

```text
%LOCALAPPDATA%\HyperLauncher
```

其中包含：

- `settings.json`：启动器与各游戏设置。
- `session.bin`：使用 Windows DPAPI 保护的登录会话。
- `Cache\`：远程内容缓存及下载相关状态。
- `logs\launcher.log`：项目自己的运行日志。

调试问题前应先备份该目录。不要把会话文件、日志或本机路径提交到仓库。

## 文档入口

- [README.md](README.md)：面向开发者的项目概览、构建方式和能力边界。
- [AGENTS.md](AGENTS.md)：后续 AI 或开发者接手时的代码地图、约束、验证清单和已知问题。
- `Temp/README.md`：历史研究文档的有效性索引。

文档冲突时，优先级为：当前代码和实测结果 > 根目录文档 > `Temp/findings/` 研究证据 > 旧交接或实施计划。`Temp` 中的资料不能单独证明当前功能已经实现。

## 说明

本项目用于学习和技术研究。仓库中的接口分析与兼容实现不代表官方承诺；远程接口、资源地址和认证流程可能随时变化。
