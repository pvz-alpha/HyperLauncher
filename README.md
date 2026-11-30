# HyperLauncher

HyperLauncher 是一个使用 C#、.NET 11 与 Avalonia 构建的非官方开源 Windows 桌面启动器，支持《明日方舟》、《明日方舟：终末地》与《泡姆泡姆》。项目采用原生桌面应用架构（不内嵌网页作为主界面），提供游戏管理、下载更新、账号看板、AI（MCP）接入与命令行工具等完整能力。

> [!WARNING]
> **免责声明**
>
> 1. **非官方项目**：本项目为独立开源实现，与鹰角网络（Hypergryph）及 GRYPHLINE 没有任何隶属、合作、背书或官方授权关系。
> 2. **按“现状”提供，风险自担**：软件依据 GNU GPL v3.0 协议按“现状（AS IS）”分发，不提供任何明示或默示的担保。项目仍处于持续迭代中，涉及大文件下载、热更新或自定义启动参数前，请自行备份重要游戏目录与本地数据；因使用本项目产生的任何直接或间接损失（包括但不限于数据损坏、版本异常、账号或环境风险等），均由使用者自行承担。
> 3. **知识产权归属**：本仓库的开源协议（`GPL-3.0-or-later`）**仅适用于本项目的原创源代码**。所有游戏名称、商标、图标、角色形象、美术素材、公告内容及在线接口服务均归原权利人所有。
> 4. **合规使用**：本项目仅供学习、技术交流与个人合规使用。请遵守对应游戏、平台与服务条款，切勿用于任何违法、侵权或破坏游戏公平性的用途。远程接口、资源地址与认证方式均可能随官方更新而变化，本项目不对长期可用性作保证。

---

## 界面预览

> **[查看完整界面截图 →](doc/screenshots.md)**

[![《明日方舟：终末地》主页，展示壁纸、公告和游戏启动入口](doc/screenshots/endfield-home.jpg)](doc/screenshots/endfield-home.jpg)

---

## 主要功能

### 游戏管理与主页体验
- **多游戏支持**：自动探测本机已安装的《明日方舟》、《明日方舟：终末地》与《泡姆泡姆》目录，支持在左侧栏与全部游戏页中拖动排序并持久化。
- **实时内容与动态壁纸**：加载官方公告、新闻、活动轮播图、右侧媒体栏与版本热点入口；支持静态与动态视频壁纸切换、沉浸模式（双击主页空白处可临时切换）与减少动效选项。
- **角色看板**：登录后可在《明日方舟》与《明日方舟：终末地》主页展开角色看板，查看默认/已绑定角色的理智、任务与玩法进度。
- **硬件与兼容性提醒**：为《明日方舟：终末地》提供显卡驱动建议与受影响 Intel 第 13/14 代处理器的 BIOS 微代码提醒。

### 下载、更新、预下载与校验
- **整包安装、正式热更新与预下载**：支持官方分卷下载、WinZip AES 加密分卷解密与 `HDiffPatch` 单文件差分（`HDIFFSF20` / `HDIFF13` / `HDIFFW26`）；支持与官方启动器共享同一游戏目录的下载暂存与断点续传。
- **多任务队列与限速**：支持在设置中配置全局最大同时下载数与下载限速，并在多款游戏间自动排队调度。
- **完整性校验与修复**：按当前安装版本核对游戏文件完整性，支持一键修复缺失或损坏文件。

### 账号与登录
- 支持国服账号的密码、短信验证码与 App 扫码登录（遇到极验交互验证时通过系统 WebView2 完成），登录会话使用 Windows DPAPI 加密保存在本机。
- 支持短时浏览器登录码换取，可直接跳转官方通行证中心、充值页及带登录态的活动页面。

### 快捷启动与日常设置
- 支持创建单游戏桌面快捷方式、自定义启动命令行参数、《明日方舟：终末地》Vulkan / DirectX 11 渲染模式与异常排查模式。
- 支持最小化到系统托盘、当前用户开机自启（无需管理员权限）、单实例唤醒及自定义协议链接：
  - 命令行直达游戏页：`HyperLauncher.exe --game=Endfield`
  - 注册协议链接：`HyperLauncher.exe --register-links`，注册后支持 `hyperlauncher://open?ta=Endfield`

---

## 系统要求

- **操作系统**：Windows 10 / 11（64 位 `win-x64`）
- **交互验证依赖**：[Microsoft Edge WebView2 Runtime](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution)（Windows 11 默认自带，仅账号登录安全验证需要）
- **从源码构建额外要求**：
  - 支持 `net11.0` 的 .NET SDK（本机验证版本 `.NET SDK 11.0.100`）
  - 发布 Native AOT 版本需安装 Visual Studio 的「使用 C++ 的桌面开发」工作负载（用于编译静态链接的 `hdiff.lib`）
  - 打包 Windows 安装器需安装 [Inno Setup 7](https://jrsoftware.org/inno-setup/downloads)

---

## 使用与进阶能力

### AI 接入（MCP）

在「启动器设置」中开启 **AI 接入（MCP）** 后，启动器会在本机启动 Streamable HTTP MCP 服务（默认从 `127.0.0.1:7999` 起自动选取可用端口，使用 Bearer Token 鉴权）。

- 可在设置页展开「连接设置」自定义起始端口与访问令牌，并一键复制客户端配置；**连接配置含本机访问令牌，请妥善保管**。
- 通过 MCP 可查询游戏列表与运行/下载状态、检索当前正式版本清单并获取官方单文件直链、管理下载/预下载/更新/校验与卸载请求、查看公告与主页内容、查询账号与角色看板以及读写常规设置。
- 在启动器设置中点击「查看工具」可浏览当前版本注册的全部 MCP 工具说明。
- 最小化到系统托盘时仍可使用 MCP，退出启动器会断开本机 MCP 连接。

### 无界面命令行（CLI）

仓库提供独立于 Avalonia 的命令行程序 `HyperLauncher.Cli`（`hyperlauncher`），支持以下子命令：

- `list`：列出支持的游戏与已探测安装
- `launch`：启动已安装游戏
- `install` / `update` / `predownload`：安装、更新或预下载游戏
- `verify` / `repair`：检查或修复游戏文件完整性

支持 `--json` 输出结构化 JSON 结果，`--quiet` 静默输出，以及 `--timeout`、`--log` 等全局选项。

### 独立引用 `HyperSDK`

`HyperSDK` 不依赖 Avalonia，Windows x64 上的 .NET 11 应用可直接引用 `HyperSDK/HyperSDK.csproj` 复用账号、内容缓存、游戏探测与部署服务：

```csharp
using HyperSDK;
using HyperSDK.Games;
using HyperSDK.Orchestration;

var appCode = KnownGames.ByProductName("Endfield")!.AppCode;
using var sdk = new HyperSdkClient(new HyperSdkClientOptions
{
    DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyGameTool"),
    Channel = GameChannel.Official,
});

await sdk.Account.RestoreAsync();
var roles = await sdk.Content.LoadGameAccountsAsync(appCode);
var home = await sdk.Content.PreloadAsync(appCode, "zh-CN");
```

如需在独立项目中接入可复用的 MCP 工具集，可引用 `HyperSDK.Mcp/HyperSDK.Mcp.csproj`。

---

## 本地数据与缓存目录

默认数据目录位于：

```text
%LOCALAPPDATA%\HyperLauncher
```

- `settings.json`：启动器与各游戏的偏好设置
- `session.bin`：经 Windows DPAPI 加密保存的本机登录会话
- `Cache\Media\`：主页静态图、轮播图与动态视频壁纸缓存（图片上限 256 MiB，视频上限 512 MiB，按 LRU 自动淘汰）
- `cache\api\`：主页与接口响应缓存
- `logs\launcher.log`：运行日志

> 请勿将 `session.bin`、日志文件或包含本机令牌的配置分享给他人或提交至公开仓库。

---

## 已知限制

- 当前不提供启动器自动更新渠道，新版本需手动重新安装或自行构建。
- 账号登录与角色看板目前主要面向国服账号。
- 游戏自动更新与真实超大型分卷在极端磁盘/权限异常下的边界仍在持续完善，重要安装建议保留备份。

---

## 从源码构建与打包

### Debug 运行与测试

```powershell
dotnet restore HyperLauncher.slnx
dotnet build HyperLauncher.slnx -c Debug
dotnet test HyperLauncher.slnx -c Debug --no-build
dotnet run --project HyperLauncher\HyperLauncher.csproj -c Debug
```

### 发布 Windows x64 Native AOT 版本

```powershell
# GUI 桌面版（自动编译并静态链接 HDiff/hdiff.lib）
dotnet publish HyperLauncher\HyperLauncher.csproj -c Release -r win-x64 /p:PublishAot=true

# CLI 无界面版
dotnet publish HyperLauncher.Cli\HyperLauncher.Cli.csproj -c Release -r win-x64 /p:PublishAot=true
```

### 打包 Windows 安装器

安装 Inno Setup 7 后，在仓库根目录运行：

```powershell
pwsh -File .\packaging\Build-Installer.ps1
```

安装包默认输出到 `artifacts\installer\HyperLauncher-<版本>-win-x64-setup.exe`，需要管理员权限安装（默认目录 `C:\Program Files\HyperLauncher`），卸载时不会删除用户设置与已下载的游戏资源（可选清理）。

---

## 仓库结构

| 目录 / 文件 | 说明 |
| :--- | :--- |
| `HyperLauncher/` | Avalonia 桌面端主程序（界面、控件、主题、ViewModel、MCP 宿主与许可声明） |
| `HyperSDK/` | 无 UI 依赖的核心业务 SDK（API、缓存、账号、下载、安装、校验、游戏探测与启动） |
| `HyperSDK.Mcp/` | 可跨宿主复用的 MCP 工具集与协议模型 |
| `HyperLauncher.Cli/` | 仅依赖 `HyperSDK` 的无界面命令行工具 |
| `HDiff/` | 用于 Native AOT 静态链接的 HDiffPatch 5.1.3 C 工程与多格式解码器 |
| `HyperSDK.Tests/` | 单元测试与回归测试集 |
| `packaging/` | Windows Inno Setup 安装器脚本 |
| `doc/` | 架构与模块技术文档 |

---

## AI 使用说明

本项目在开发与维护过程中深度使用了多个大语言模型辅助研发，包括 **Claude**、**GPT**、**DeepSeek**、**GLM** 与 **Gemini**。

- **使用范围**：涵盖代码编写与重构、问题排查与调试、单元测试补充、界面与交互实现以及项目文档整理等环节。
- **审核与校验**：AI 产出的代码与文档均经过人工审阅、本地构建、自动化测试及实际运行核对后合入，但仍可能存在未覆盖的边界情况或疏漏。
- **反馈与共建**：如在使用或阅读源码过程中发现问题、潜在缺陷或可改进之处，欢迎提交 Issue 或 Pull Request 共同完善。

---

## 开源协议与第三方许可

本项目全仓库采用 **GNU General Public License v3.0 or later**（`GPL-3.0-or-later`）开源，完整协议正文见 [LICENSE](LICENSE)。

- 本项目依赖并随发行产物分发若干第三方开源组件（包括以独立动态库形式链接的 **FFmpeg** `LGPL-3.0-or-later`、静态链接的 **HDiffPatch** `MIT` 及其解压库、**Avalonia UI** `MIT`、**ReactiveUI** `MIT`、**ModelContextProtocol** `Apache-2.0`、**Inter** `SIL OFL 1.1` 等）。
- 完整的第三方组件清单、版权声明与许可正文见 [HyperLauncher/THIRD-PARTY-NOTICES.md](HyperLauncher/THIRD-PARTY-NOTICES.md) 及 `HyperLauncher/Licenses/` 目录（同时包含 `GPL-3.0.txt` 与 `FFmpeg-LGPL-3.0.txt`）。
- 再次提醒：本项目的开源许可仅涵盖原创代码，不包含任何第三方游戏的商标、美术资源与官方内容。
