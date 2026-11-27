# HyperLauncher

HyperLauncher 是一个使用 C#、.NET 11 和 Avalonia 实现的非官方 Windows 鹰角游戏启动器项目。项目目标是复现官方启动器的主要交互和业务能力，同时保持原生桌面应用架构，不嵌入网页作为主界面。

界面与业务行为以对应版本的官方启动器为准。接手还原任务先读 [官方还原工作流](AGENTS.md#0-官方还原工作流)，从官方 Web、原生程序或运行结果找依据，再在实际窗口验证。

> 项目仍在开发和验证阶段，与鹰角网络无隶属或授权关系。请勿将当前版本视为稳定发行版，也不要在没有备份的情况下用于重要游戏安装。

## 当前状态

截至 2026-09-04，项目已能构建并运行，当前界面基线为官方启动器风格的固定尺寸窗口。以下内容已有实际代码路径或已在本机界面中验证：

- 明日方舟、明日方舟：终末地、泡姆泡姆的游戏目录和已安装状态探测。
- 游戏主页、左侧游戏栏、全部游戏页、拖动排序和排序持久化。
- 生产环境公告、轮播图、游戏标识、静态壁纸、视频壁纸、热点入口和右侧媒体栏。
- 静态/动态壁纸切换、公告滚动、媒体二维码/工具弹层和角色看板入口。
- 下载、安装、更新、校验、修复、预下载和启动游戏的服务层及界面状态编排。
- 识别同一目录被官方启动器更新后的版本。完整性检查按当前安装版本校验，悬停显示文件数与实际读取速度，确认一键修复后仅下载同版本的缺失或损坏文件。
- 支持的三款国服游戏通过官方原生批量接口更新停服、预约和下载限制。主按钮与预下载共用远端可用性，预约记录按游戏保存，接口失败时保留上次收到的状态。
- 正式更新取决于活动安装版本请求返回的 `action`。启动、窗口激活、切换游戏和运行中的定时刷新会更新判定。确认更新时锁定游戏和目标版本，CLI 对已确认最新的版本直接返回成功。官方 1.6.0 分支和实测见 `Temp/findings/R31-game-availability-and-updates.md`。
- GUI 安装、更新和预下载共用后台调度。手动发起另一款游戏的任务会让当前可暂停的下载进入队列，结束或暂停前台任务后自动接续。校验、解压和文件提交期间等候操作完成。
- GUI 依安装路径发现外部启动的游戏，维护操作前检查进程。主按钮只清理当前游戏的暂存，启动器设置仍可清理全部受管暂存。维护操作使用系统同步对象按安装路径互斥。证据见 `Temp/findings/R32-background-download-and-process.md`。
- 官方 v2 热更新：预下载按 `pre_patch.patches[]` 下载并校验 WinZip AES-256 分卷。正式更新按 `patch.patches[]`
  获取正式分卷，缺少该字段时使用 `patch.url` 的单包计划。正式归档使用响应提供的 `cd_key` 解密，并读取
  `patch.json`/`verify_files`，在官方 `decompress/patch_tmp` 中生成差分结果。
  完整文件和差分结果复制后按当次 `verify_files` 检查一次，损坏或缺失时再取 CDN 完整文件。
  `launcher_tmp/<UUID>/update_state.data` 记录差分、文件检查和续作状态，版本取自游戏目录的 `config.ini`。
  已用终末地 `1.6.4 -> 1.7.2` 真实样本复验应用差分、复制和中断后复用，见 `Temp/scratch/endfield-formal-172/README.md`。
- 明日方舟生产更新链路已分别验证：`76.0.0 -> 77.0.0` 的 `pre_patch` 四卷下载、MD5 校验和
  重复运行复用均成功；另对 `75.0.0 -> 76.0.0` 响应中的 AES `patch.patches[]` 完成下载、解压和元数据解析（12,897
  条 patch、2,670 个 HDiff、3,954 条 `verify_files`）。本机缺少 75.0.0 基础安装，该版本的最终文件替换尚待验证。
- 预下载圆形按钮已与当前游戏主题绑定：终末地使用黄色强调色，明日方舟使用青蓝色，泡姆泡姆使用蓝色；正常、悬停、
  按下和下载浮窗均通过同一主题快照取色，完成图标继续使用独立资源。
- 终末地 `1.4.4 -> 1.5.3` 生产 `pre_patch` 已能被主动发现，主页按官方布局在主按钮左侧显示独立的 `60px`
  圆形预下载按钮。点击后只下载、校验并缓存加密分卷。正式更新接管当次响应能识别且通过校验的本地分卷，整套可用时
  取更新元数据后直接解包。缺失或损坏的卷使用当次正式 URL，成功后清理当前渠道的下载、解压和预下载成品目录。
- GUI 首次下载通过系统提示选择安装位置，显示所需及剩余空间，并可创建桌面快捷方式。默认目录名为 `Arknights`、
  `Arknights Endfield`、`POPUCOM`，包清单按实际目标盘类型请求。快捷方式使用各自的游戏名和 ICO，通过启动器打开对应游戏页。
- GUI 整包安装、正式分卷更新和预下载直接读写官方 `launcher_tmp/<UUID>` 下的 `download_sdk_config` 和分卷断点，
  可在同一安装目录接续另一边暂停的下载。预下载成品继续使用 `preload`。游戏版本和清单使用 `config.ini` 与
  `game_files`。解压与补丁输出在 `decompress`，中断后复用官方路径里的暂存文件。
- 主按钮和预下载按钮已对照官方启动器 1.6.0：主按钮保持主题色，进度以图标外圈进度环显示，不再填充按钮或显示百分比；
  下载浮窗的数值格式、各阶段显示项和斜纹进度条与官方一致。主游戏下载进行时隐藏预下载按钮。
- 从主页或全部游戏页点击“更新游戏”时按官方 1.6.0 先显示更新确认框，包含所需空间（含补丁）、剩余空间与占用条，以及“补丁 X”“补丁 X，其中已预下载 Y”
  或“下载过程中，依旧可以正常游戏”。空间不足时显示官方提示并禁用确认；续传、修复或无法取得版本信息时不弹窗直接继续。
  终末地安装在可识别的机械盘且有正式补丁时，额外提示本次补丁大小和 SSD 建议。盘型与补丁对照见 `Temp/findings/R40-update-confirmation.md`。
- 下载、更新、校验和预下载期间，主按钮或预下载按钮悬停会显示官方样式的 `320px` 下载信息卡，包含百分比、
  已处理量、实时速度和预计剩余时间；暂停、排队和错误态保留最后进度但隐藏陈旧速率。
- 暂停的主按钮显示“下载暂停”，悬停显示“继续下载”。菜单固定显示游戏设置、桌面快捷方式、完整性检查和清理下载缓存，
  后两项根据当前阶段启用。菜单独立于主按钮悬停并使用 `300ms` 淡入淡出，清理后提示结果并刷新本游戏的共享断点状态。
- 用户点击预下载后，服务端确认计划结束时会提示失效并收起入口，查询失败可重试。游戏资源被占用而卸载失败时保留登记和清单。
  终末地启动空间不足时，可从提示打开游戏所在卷。实窗与探针见 [少见状态核对](Temp/findings/R41-rare-windows.md)。
- 三款游戏以官方 `appcode` 作为跨渠道唯一游戏键，官服（`1/1`）与哔哩哔哩服（`2/2`）仍是安装实例。注册表探测会按 appcode 合并多个渠道目录并保留每个安装，设置页选择已安装渠道时只切换启动路径；目标渠道未安装时才进入原有清单差异规划和文件替换流程。
- 每个游戏独立保存 DLL 注入设置，可选择 `RemoteThread` 或 `ThreadContext`，并按顺序加载一个或多个用户明确选择的绝对 `.dll` 路径。注入使用 CsWin32 生成的 Windows API；ThreadContext 的 x64 远程调用桩由 Iced 生成。注入失败时不会登记游戏为已启动，刚创建的进程会被终止。
- 启动器使用 `asInvoker`，游戏进程继承启动器的权限。日常安装、更新和启动游戏使用当前用户权限。
- 国服支持密码、短信和 App 扫码登录。密码登录、发送短信和短信登录遇到极验 V3 挑战时，在 WebView2 中由用户完成
  验证，随后继续原请求。扫码页支持等待扫码、手机确认、过期刷新及离开即停止查询。三种登录方式均通过
  `/user/info/v1/basic` 初始化用户，再将会话写入 DPAPI 安全存储。
- 通行证账号中心及明日方舟、终末地充值页支持用当前会话兑换短时浏览器登录码。换码失败时打开普通链接。
  游戏主页的充值入口位于顶栏。
- 公告、轮播、热点和媒体链接按服务端的 `need_token` 标记传递登录态。登录码只交付给已核对的官方 HTTPS 站点，
  访客、外站和换码失败时打开普通链接。
- 国服会话在启动恢复、窗口重新激活和登录后每 30 分钟通过 `/user/info/v1/basic` 校验。账号服务确认过期后清除
  本地登录凭据，隐藏角色看板入口并提示重新登录。网络异常时保留会话。官方 1.6.0 的校验依据
  见 `Temp/findings/R26-account-session-expiry.md`。
- 账号服务确认封禁、待删除或注销冷静期时，启动器显示账号状态并阻止登录。已登录会话遇到这些状态时会退出。
  冷静期响应提供鹰角通行证撤销页面时，用户可以选择打开该页面。
- 设置、消息中心、个人中心、游戏设置、完整性检查、提示消息和单实例运行；个人中心按当前游戏查询默认角色，不展示账号资料；下载并发、限速、沉浸模式、开机启动和关闭到托盘均已接入实际消费者。
- 个人中心区分成功返回空列表与角色数据加载失败。加载失败可重试，任一接口已提供可用角色时仍显示角色。角色接口的异常诊断只带请求路径和错误码，保护查询凭据。
- 中文等多语言资源、按游戏切换主题色、接口响应与远程媒体的分层磁盘缓存和离线回退。
- 终末地与明日方舟角色看板使用当前游戏图标和主题强调色。两款面板按官方 1.6.0 的字段分组展示默认角色、理智、任务和玩法进度，支持复制 UID。刷新失败时保留已有读数并显示数据时间。
- 密码输入框获得焦点时停用输入法候选，避免中文输入法干扰密码录入。

这些功能的存在不等于所有真实环境分支都已完成端到端验证。尤其要注意以下边界：

- 国服极验和扫码的真实授权、浏览器短时登录码的实际兑换尚未做端到端验证。取码和待扫码状态已连接生产接口验证，
  登录分支及 WebView2 宿主已用隔离数据验证。活动换码和账号特殊状态使用合成响应验证，真实受限账号仍待实测。
  国际服登录尚未完整接入。
- 下载、安装、更新和修复涉及大文件、权限、磁盘空间及不同历史版本，尚无系统化自动测试覆盖。
- 官方 SDK `2.6.3.1` 与 HyperLauncher 已在隔离目录双向续传两卷 ZIP。两个方向都只请求未完成卷的尾段。
  同一实盘安装上两个启动器的窗口交接和多 GB 更新仍待实测。
- DLL 注入仅面向 Windows x64；RemoteThread 和 ThreadContext 的真实加载需要目标进程权限匹配。已在管理员启动器下对明日方舟 `EndfieldToolkit.Runtime.dll` 分别完成两种方式的真实注入测试；其他游戏、其他用户 DLL、反向权限场景仍未完整验证。
- 启动器可由普通用户运行，开机自启写入当前用户的注册表。
- 渠道切换已接入三款游戏的设置页；游戏业务键使用 appcode，安装实例按绝对路径和渠道信息保留。选择已安装实例不会改写文件，选择未安装渠道才执行官服/哔哩哔哩服清单差异切换。已在授权的明日方舟安装目录完成官服到哔哩哔哩服的大文件切换验证，多个独立渠道安装和反向切换仍未做完整端到端验证。
- 官方 v2 热更新已用终末地真实文件完成样本应用和中断续作验证。完整的 `16.6 GB` 分卷包未进行隔离安装。
  GUI 原生发布版统一使用静态链接的 HDiffPatch。单文件差分支持 `HDIFFSF20`、`HDIFF13` 与 `HDIFFW26`，
  覆盖无压缩、zlib/pzlib、bzip2、LZMA/LZMA2、Zstandard 和 LZ4。无法应用的目标通过现有流程下载完整文件。
  当前 `1.5.3` 预下载按钮和生产元数据发现已实测，小型隔离分卷的下载、MD5 校验与不解压已有自动测试，但没有
  下载该版真实约 `8.6 GB` 预下载包。权限不足、磁盘耗尽和暂停恢复仍需在真实大文件
  流程中验证。原生对照记录见 `Temp/findings/R19-hdiff-native-vs-managed.md`。
- 终末地正式 `patch.url` 已通过 Range 确认是普通 ZIP，并确认 CDN 实际总长度可能与 `patch.package_size` 不同；当前
  没有完整下载或安装该约 48 GB 普通包。普通包与预下载缓存的自动测试使用小型隔离归档。
- 生产接口实测 `1.2.4`、`1.3.3` 都直接提供到 `1.4.4` 的源版本专用补丁，不要求逐版本升级；两者分卷数量和大小
  不同，不能跨源版本混用。直连接口与官方 `batch_proxy` 上下文当前也返回不同的分卷规划，运行时必须完整使用同一
  次响应，不能拼接两种请求的字段。证据见 `Temp/findings/R22-cross-version-update.md`。
- 当前没有可用的启动器更新发布渠道，因此设置页不提供自动更新开关，关于页也不会虚报“已是最新版本”。
- 已有启动命令行、游戏能力及小型官方更新 fixture 的单元测试，但真实大文件下载、安装和 UI 仍缺少系统化自动测试。
- UI 仍处于持续对照官方启动器调整的阶段，不能用完成度百分比替代逐项实测。

## 项目结构

### 独立使用 HyperSDK

Windows x64 上的 .NET 11 应用可以直接引用 `HyperSDK/HyperSDK.csproj`。一个
`HyperSdkClient` 对应一个渠道，数据目录由调用方指定。客户端为账号和角色查询共用会话，
并在该目录管理设备 ID、凭据和缓存。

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
var wallpaper = (await sdk.Content.PreloadAsync(appCode, "zh-CN"))?.Images;

// 由调用方指定完整的游戏安装路径，并等待部署结果。
// var result = await sdk.Deployment.InstallAsync(appCode, installPath);
// var status = await sdk.Deployment.CheckUpdateAsync(appCode, installPath);
// var update = await sdk.Deployment.UpdateAsync(appCode, installPath);
```

- 国际服使用 `GameChannel.Gryphline` 和相应的内容语言。国服和国际服会话按发行方保存。
  首次登录可调用 `sdk.Account.SignInWithPasswordAsync`。调用方可以替换令牌存储，
  并提供 `AccountSecurityVerifier` 处理需要交互的验证。
- `sdk.Media` 可缓存壁纸图片和视频。部署 API 接受 `IProgress<InstallProgress>` 和
  `CancellationToken`，安装可续传目标目录的官方暂存。更新按该目录的 `config.ini` 查询渠道和版本，
  已是最新版时返回 `null`。部署结果由调用方用于维护自己的安装记录和交互状态。
- 差分默认使用托管实现。独立 Native AOT 程序可在自己的项目中导入 `HDiff/hdiff.targets`，
  并配置 `HyperSdkClientOptions.PatchApplier = new NativeHdiffPatchApplier()` 使用 `hdiff.lib`。

### 无界面 CLI

仓库同时包含 `HyperLauncher.Cli`，它只引用 `HyperSDK`，不启动 Avalonia。命令行入口为 `hyperlauncher`，当前提供
`list`、`launch`、`install`、`update`、`predownload`、`verify`、`repair` 和 `channel list/select/convert`。
最终结果可用 `--json` 输出，进度和诊断写入 stderr。CLI 使用 System.CommandLine 3.0，退出码遵循
`Temp/handoff/CLI-DESIGN.md` 的 0-8 约定。成功结果用 C# 15 `union` 限定类型，再单独使用各结果的源生成 JSON 元数据序列化。
校验、修复、预下载和渠道转换直接复用 SDK 服务；安装与更新通过现有主操作编排器执行并等待后台任务完成。
当前安装/更新编排器不接受命令行临时安装路径或渠道覆盖，`--path`/`--channel` 会明确报参数错误；请先在启动器中登记或用
`channel select` 选择已有安装。CLI 的 AOT 发布已在本机执行，真实大文件下载、UAC、跨进程锁竞争和 DLL 注入仍未端到端验证。

| 路径 | 职责 |
|---|---|
| `HyperLauncher/` | Avalonia 桌面应用，包括窗口、页面、控件、主题、视图模型和 UI 服务。 |
| `HyperSDK/` | 不依赖 Avalonia 的业务层，包括 API、内容缓存、账号、设置、下载、安装、校验、游戏探测和进程启动。 |
| `HDiff/` | GUI 原生发布使用的 C 静态库工程，包含 HDiffPatch 5.1.3 的补丁源码和 C# 调用所需的接口。 |
| `HyperSDK.Tests/` | HyperSDK 单元测试，覆盖游戏能力、启动参数、缓存和设置边界，以及官方更新的接口映射、AES 分卷、路径安全、HDIFFSF20、完整文件回退和中断状态。 |
| `Temp/` | 官方启动器研究材料、抓取结果和历史交接文档，不参与构建。其中文档状态见 `Temp/README.md`。 |
| `Directory.Build.props` | 全局目标框架、平台、AOT/裁剪分析和运行时特性开关。 |
| `HyperLauncher.slnx` | 解决方案入口。 |

### GUI 的 MCP 接入

在「启动器设置」开启「AI 接入（MCP）」，服务从 `127.0.0.1:7999` 开始监听，端口不可用时逐个向上尝试。
展开「连接设置」可修改起始端口和连接令牌，清空令牌后点击「应用」会生成新的令牌。页面显示实际端口，复制的连接配置包含实际
Streamable HTTP 地址和 Authorization 请求头。连接配置含本机访问令牌，请按凭据保管。
修改连接配置后，客户端需要使用重新复制的配置。缩进托盘时服务继续运行，关闭开关或退出进程会停止监听。
「查看工具」可在服务关闭时打开，显示 GUI 宿主注册的全部工具和当前界面语言的说明。MCP 客户端继续接收原有协议说明。

公共工具可列出游戏及渠道安装（含 `product_name` 与规范 `app_code`）、读取及按需刷新状态、查询版本与单文件清单、请求安装/更新/校验/卸载或启动游戏，以及暂停、继续主下载和预下载。`get_game_status` 支持可选 `refresh: true` 刷新远端更新与预下载可用性。GUI 还支持选择游戏、查看和切换页面、切换本次主页沉浸态，以及打开当前游戏的公告、新闻、资讯、充值中心和版本资讯。`uninstall_game` 沿用游戏设置的卸载确认，只处理当前活动安装。安装、更新、校验和卸载的最近请求结果可从 `get_game_status` 的 `last_request` 查询，下载和安装进度见 `main_progress`。更新、启动、校验和卸载可通过 `install_path` 核对 `list_games` 返回的活动安装路径。`list_games` 按启动器当前顺序返回游戏。调用 `set_game_order` 时，把列表中每个游戏的 `app_code` 按所需顺序放入 `app_codes`。保存后，左侧栏与全部游戏页同步更新。

- `open_top_up_center` 无需参数，在浏览器中打开当前游戏主页顶栏对应的充值中心。
- `get_game_versions` 按 `app_code` 查询当前发行方和活动安装（或未安装时的当前发行方）的版本信息，包括已安装、最新正式、可更新和预下载版本。
  完整安装、正式更新和预下载分别返回官方提供的 ZIP、分卷和逐文件下载前缀。单包和分卷是服务端提供的归档信息，签名链接过期后可重新查询。
  正式更新的 `cd_key` 仅在服务端发布时返回，用于解密对应归档。预下载阶段通常没有此密码。
- `search_game_files` 接收 `app_code`、`query` 和可选 `limit`，在已解密的当前正式版本 `game_files` 清单中按文件名、路径后缀或路径片段检索文件，返回排序后的精确相对路径、大小、MD5 和下一步提示；未安装游戏也可查询。
- `get_game_file_download` 接收 `app_code` 和 `file_path`（支持精确相对路径，或在未知目录时直接传文件名/路径后缀，例如 `GameAssembly.dll`），从当前正式版本的 `game_files` 返回该文件的官方直链、大小和 MD5。同名不唯一时返回 `ambiguous_file` 与候选相对路径，未找到时返回 `file_not_found`、相近建议和下一步引导。
- `verify_game_integrity` 使用 `app_code` 校验活动安装，可选 `install_path` 用于核对目标。确认后，启动器会校验文件并修复缺失或损坏的文件。
  提交结果和校验进度见 `get_game_status` 的 `last_request` 与 `main_progress`。
- `create_game_desktop_shortcut` 使用游戏显示名和图标创建快捷方式，打开启动器中的对应游戏主页。传入 `app_code` 即可。
- `get_game_home_content` 查询当前游戏的主页内容，也可用 `app_code` 查询同一发行方的其他游戏。结果包含静态壁纸图、动态壁纸视频、公告轮播图、媒体栏二维码和子链接，以及公告页签、问卷和充值链接。
  `version_hotspots` 分别返回静态和动态壁纸的版本标志、按钮、悬停图和跳转地址。官方未下发的热点层会省略。公告文章和定位 ID 通过 `list_announcements` 查询。
- `pre_download_game` 可开始或继续当前安装的预下载，支持用 `install_path` 核对活动安装，进度见 `get_game_status` 的 `pre_download_progress`。
  `pause_game_pre_download` 按 `app_code` 暂停正在进行或排队的预下载，保留暂存数据。游戏可启动时，预下载期间可继续使用 `launch_game`。
  正式更新发布后调用 `update_game`，启动器会校验并应用匹配的缓存分卷，缺失或损坏的卷使用正式更新链接下载。
- `list_announcements` 返回当前或指定游戏（可选 `app_code`）公告、新闻和资讯各页签的条目，包含分类 `tab` 和条目 ID。`open_announcement` 接收所选条目的 `id` 及可选 `app_code`。
  `action: "locate"` 在启动器中切到对应页签，滚动并高亮当前选中游戏的条目。`action: "open"` 或省略 `action` 时直接在浏览器中打开。
- `open_version_info` 无需参数，打开当前游戏主页版本标志下的版本资讯链接，使用当前静态或动态壁纸对应的入口。
- `sign_in` 打开当前发行方的登录窗口，由用户在窗口中完成验证。`get_account_status` 返回登录状态及可用的账号 ID、昵称，
  `sign_out` 退出当前发行方。
- `set_character_panel_visibility` 用 `open: true` 或 `open: false` 打开或关闭当前游戏的角色看板。
- `get_game_roles` 按 `app_code` 查询当前发行方的游戏角色，返回 UID、角色 ID、昵称和服务器。
  `get_game_dashboard` 按 `app_code` 查询默认或已绑定角色的等级、理智和任务进度等看板数据。
  国际服查询看板数据前须在启动器内绑定角色。
- `set_immersion_mode` 用 `enabled: true` 或 `enabled: false` 进入或退出当前主页本次访问的沉浸模式。切换游戏或页面后恢复设置中的偏好。
  `get_launcher_view` 返回主页当前的 `immersion_mode`、`wallpaper_mode`、`dynamic_wallpaper_available` 和 `dashboard_open`。
- `get_launcher_settings` 和 `set_launcher_settings` 支持界面语言、发行方、下载并发与限速、关闭行为、沉浸模式、减少动效、动态壁纸（`dynamic_wallpaper`）、
  `audit_mode` 和 GUI 的 `dev_mode`。切换发行方要求审计模式开启，可随发行方一起提交。两边账号会话各自保留。
- `get_game_settings` 和 `set_game_settings` 支持修改启动参数，以及适用游戏的渲染模式和游戏异常排查模式。
  GUI 宿主在 `audit_mode` 与 `dev_mode` 双模式开启后，MCP 可以查看注入状态、注入方式与 DLL 名称，并通过 `set_game_settings` 的 `injection_enabled`、
  `injection_method`（`remote_thread` / `thread_context`）、`add_injection_dll_paths`（本地绝对 `.dll` 路径）和
  `remove_injection_dll_ids`（`injection_dlls` 中的 ID）配置或移除 DLL 注入条目。使用 `open_game_settings` 的 `page: "development"`
  可直接进入 DLL 注入页。

共享工具库 `HyperSDK.Mcp` 通过 `GameMcpToolset`、`AnnouncementMcpTools`、`AccountMcpTools` 和 `SettingsMcpTools` 复用 HyperSDK，可由其他应用注册游戏状态、版本与清单文件检索/直链、维护操作、预下载与暂停/恢复、账号与角色查询、主页内容、公告和通用设置工具。
GUI 在同一组服务实例上处理工具请求，下载、账号和设置的变更沿用现有通知更新窗口。窗口视图与导航、登录/看板/设置弹窗、开发模式与 DLL 注入门禁、
安装与卸载确认、公告定位与浏览器跳转及 HTTP 监听由 GUI 宿主接入。CLI 当前仍使用原命令行入口。

## 项目结构

- `HyperLauncher` 使用 Avalonia 和 ReactiveUI 实现 MVVM。视图、控件和 ViewModel 各自按功能分组，GUI 的 MCP 宿主和工具放在 `Integrations/Mcp`。
- `HyperSDK` 提供游戏、账号、设置等共享模型以及对应业务服务。GUI、CLI 和其他调用方可以直接使用这些模型，页面专用状态随相关 ViewModel 定义。
- `HyperSDK.Mcp` 提供跨应用复用的协议类型、游戏、账号、公告与通用设置工具。`HyperLauncher.Cli` 提供独立命令行入口。
- `HyperSDK.Tests` 存放回归测试及其专用的测试替身。

## 技术栈

- 目标框架 `net11.0`，使用目标框架默认的 C# 15。本机已验证 .NET SDK `11.0.100`
- Windows x64，自包含发布
- Avalonia `12.1.6`
- ReactiveUI.Avalonia `12.1.7`（lean 发行线）
- ReactiveUI.Primitives `10.0.0`
- FFmpeg.AutoGen `9.0.1.1`
- Microsoft.Extensions.DependencyInjection 和 System.Security.Cryptography.ProtectedData `11.0.0`
- System.CommandLine `3.0.0`、Microsoft.Windows.CsWin32 `0.3.371` 和 Iced `1.22.0`

个人中心用 C# 15 封闭层次表示加载状态，角色数据由成功状态携带。补丁格式探测用带标签的 `continue` 跳到下一条
签名。媒体缓存用 .NET 9 的 Span 查找规范扩展名，避免额外字符串。安装器通过 .NET 10 的异步 ZIP API 打开归档和条目。

响应式代码已迁移到 `ReactiveUI.Primitives` 的 lean 类型体系，使用 `RxVoid`、`ISequencer`、`Signal<T>` 和
`StateSignal<T>`。项目不再直接或间接依赖 `System.Reactive`，也不混用带 `.Reactive` 后缀的兼容发行线。

## 构建与运行

要求 Windows 10/11 x64 和支持 `net11.0` 的 .NET SDK。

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

发布使用 Visual Studio 的「使用 C++ 的桌面开发」工具链，从 `HDiff/hdiff.vcxproj` 生成并静态链接 `hdiff.lib`。
普通 Debug 运行使用托管补丁器。

发布产物默认位于：

```text
HyperLauncher\bin\Release\net11.0\win-x64\publish\
```

### 打包 Windows 安装器

安装 [Inno Setup 7](https://jrsoftware.org/inno-setup/downloads) 后，在仓库根目录执行：

```powershell
pwsh -File .\packaging\Build-Installer.ps1
```

脚本发布 Windows x64 Native AOT GUI，再生成 `artifacts\installer\HyperLauncher-<版本>-win-x64-setup.exe` 并打印 SHA-256。
默认使用项目版本。可传入 `-Version 1.2.0` 同时指定程序版号和安装包版号。脚本会从 PATH、默认安装目录和注册表查找 Inno Setup 7，也可用 `-IsccPath 'D:\Program Files\Inno Setup 7\ISCC.exe'` 显式指定编译器。

安装使用当前用户权限，默认路径为 `%LOCALAPPDATA%\Programs\HyperLauncher`，可在向导内修改。安装包创建开始菜单入口和可选桌面图标，
包含 FFmpeg 原生库及第三方许可。卸载只清理由安装包部署的文件和快捷方式，保留用户设置与已下载游戏。
登录安全验证需要系统的 [WebView2 Runtime](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution)。

验证改动时至少应完成 Debug 构建和单元测试，并实际运行对应界面；涉及 AOT、裁剪、JSON、COM 或原生库的改动还应执行 Release 发布。现有单元测试不能替代真实账号、游戏下载和 UI 交互验证。

## 游戏设置边界

- DirectX 11/Vulkan 渲染模式仅适用于终末地，在游戏设置的游戏管理页选择。
- 游戏设置左侧提供游戏管理和高级设置。终末地另有游戏日志页，可打开当前安装的客户端日志目录。高级设置中的异常排查模式会为终末地启动加上诊断参数，成功启动十次后自动关闭。
- 游戏设置和安装确认共用弹窗外框。游戏完整性检查与添加桌面快捷方式从主按钮右侧菜单进入。
- 桌面快捷方式按官方行为打开指定游戏页。点击“开始游戏”时读取三款游戏各自的自定义启动参数与其他启动设置。
- 游戏由普通 `CreateProcess` 启动，权限随启动器当前用户。
- 三款游戏的设置页会先从加密 `config.ini` 读取当前安装实例的渠道；所有安装按 appcode 聚合为一个游戏条目。目标渠道已有独立目录时，设置页只更新当前启动路径；目标渠道没有独立目录时才执行原有清单差异规划和文件替换。切换期间主按钮显示检测、清单差异、下载和替换进度，并显示与当前阶段匹配的文字；切换进行时主按钮不可启动游戏，菜单提供暂停、恢复和取消。切换后启动参数使用活动安装目录 `config.ini` 的 `sub_channel`。
- 游戏自动更新目前没有执行链路，因此不在游戏设置界面中展示；模型字段仅为兼容已有设置保留。

## 启动器设置边界

- 启动器设置弹窗使用左侧页签和分组卡片。常用设置在「启动器设置」页，版本、协议、本地日志、设备信息和许可证在同窗的「关于」页。关闭按钮和 Escape 可退出设置。
- 默认游戏下载根目录为启动器可执行文件同目录下的 `games`。首次安装会检查目标是否允许当前用户写入。较早的系统级安装若指向只读位置，可在安装确认时选择当前用户可写的目录。
- “同时下载数”和“下载限速”是整个启动器共享的总预算，会实时作用于已经运行和后续创建的下载传输。
- 同时下载数和下载限速位于同一个「下载」分组。限速可手动输入 `100–20480 KB/s`，回车或离开输入框时生效。不限速时输入框禁用，并记住上次的数值。
- “减少动态效果”只缩短或取消背景、轮播和弹层等过渡，不再隐式关闭动态壁纸；动态壁纸由独立开关控制。
- 「审计模式」默认关闭，可在「启动器设置」页底部切换，保存为 `launcher.audit_mode`。开启后显示发行方选择和已安装游戏的渠道切换。关闭后保留已选发行方和安装渠道。
- 「DLL 注入」页需要同时开启审计模式和开发模式。通过 MCP 的 `set_launcher_settings` 可以开启两项。也可以在退出启动器后，
  在 `%LOCALAPPDATA%\HyperLauncher\settings.json` 的 `launcher` 对象中加入 `"dev_mode": true`，重启后在启动器设置开启审计模式。
- 设置页和游戏页的沉浸模式使用同一设置流，切换后立即更新主窗口。
- “开机自动启动”默认关闭；启用后写入当前用户的 Windows `Run` 注册表项，无需管理员权限，启动器移动后会用当前可执行文件路径刷新注册命令。
- “最小到托盘”会在关闭主窗口时保留进程；托盘菜单可恢复窗口或明确退出，双击图标以及再次启动程序也会恢复原窗口。默认关闭行为仍是退出启动器。
- `HyperLauncher.exe --game=Endfield` 可以直接打开终末地页。已有主窗口时，第二次启动会切换到指定游戏并唤醒该窗口。需要从浏览器打开时，可显式执行 `HyperLauncher.exe --register-links`，再使用 `hyperlauncher://open?ta=Endfield`。
- 启动器自更新尚未实现，因此不提供对应开关。关于页的协议入口使用官方启动器内置的公开协议地址。

## 窗口与界面基线

- 主窗口固定为 `1312 x 754`，不可缩放。
- 外层保留 `16px` 透明阴影区。
- 左侧游戏栏宽 `88px`，与右侧页面之间保留 `8px` 透明细缝。
- 主题强调色必须随游戏变化，不能固定写成终末地黄色。
- 主按钮上方只显示操作状态提示，不显示已安装版本；游戏设置页保留版本信息。
- 预下载箭头和校验弧线的动画按 `#PreDownloadArrow`、`#PreDownloadSpinner` 静态名称限定目标，避免 Avalonia
  为其他 `Path`/`Panel` 准备动态类样式动画时因变换类型不匹配而产生警告。
- 角色看板贴于主页底部，主体高 `80px`。有角色数据时，面板使用官方 SVG 的弧形凸起和斜向分层，凸起内放置数据延迟说明。终末地使用点阵、斜纹刻度和右侧矢量纹样，任务进度条为 `2px` 白色填充。明日方舟使用独立的罗德岛 SVG、斜线分隔和官方 `pattern3` 图片。背景 SVG 按各自的原始画布定位和裁剪。
- 角色看板按游戏记住本次启动器会话中的展开状态。面板在 `300ms` 内上下滑动，显示角色数据时底板、标志和各项读数分批入场。终末地进度在入场后以 `600ms` 填充至目标值。开启减少动态效果时跳过看板动画。
- 角色看板入口仅在已登录的明日方舟和终末地主页显示。注销或会话失效会立即隐藏入口并收起面板。
- 视频背景启用时，透明或半透明覆盖层应能透出视频，不能用静态截图伪装动态背景。
- 同一游戏内切换静态/动态壁纸时，视频背景与热点一起按官方 `800ms` 淡入淡出。
- 动态壁纸使用 `FfmpegVideoSurface` 播放；官方视频只有单个 `loop`，循环边界的柔和过渡来自素材尾首交叉淡化，不额外叠加双视频循环淡出。
- Avalonia 当前没有可靠且低成本的元素级背景模糊。静态和动态壁纸场景下，右栏都统一使用约 30% 的半透明黑色层，避免复制完整视频帧或启动第二路解码造成明显的内存和 CPU 开销。
- 右侧媒体栏使用生产接口数据。主栏以 `30×30` 官方 SVG 画布显示图标，保留各自留白和填充规则。工具网格和二维码弹层依靠跨 `Popup` 悬停状态保持打开。
- 切换游戏时不会先清空背景：旧静态图保留到目标图准备完成，再按官方参数执行 `400ms ease-in-out` 双层交叉淡化。旧视频在选择变化时立即开始 `300ms` 淡出，随后才撤帧并停止解码；新视频首帧使用 `800ms` 淡入。
- 页脚与热点从下方 `20px`、右侧媒体栏从右侧 `20px` 配合透明度完成 `300ms` 入场。选择变化时先设置隐藏起点并切换目标身份，下一渲染拍开始入场；内容读取保持并行，快速连续切换时旧代次回调不得覆盖新状态。
- 主页热点 logo 和跳转按钮与壁纸模式绑定：静态壁纸显示 `single_ent`，动态壁纸显示 `video_single_ent`；后者为空时视频背景下不显示热点，与官方启动器 1.6.0（Web 0.2.15）一致。
- 轮播图预载前八张并跳过加载失败的图片，按方向水平滑动，自动轮播间隔为 5 秒。同一游戏更新时保留当前帧至新图就绪，切换游戏或语言时清除旧图。公告页签使用单条指示线在 `300ms` 内平移并调整宽度。
- 轮播图片直接显示。多图时，切换箭头和位置指示条随鼠标进入、离开轮播区域以 `300ms` 淡入淡出。
- 游戏设置按钮跟随菜单真实开关状态，在两个连续的 `100ms` 阶段中由三横线变为 X，点击外部或按 Escape 关闭菜单后反向复位。
- 轮播图和公告共用一个裁剪、圆角与边框容器，中间不再绘制单独分隔线；只有公告或只有轮播时也分别按实际内容显示。
- 全部游戏页的 `200ms` 入场、`100ms` 退场只作用于内容层，底层深色背景保持不透明；导航重复点击不会反复延长退场计时。
- 左栏游戏图标垂直居中，打开全部游戏页时高亮目录入口，返回主页恢复游戏高亮。横向游戏网格保留快捷操作和拖动排序。
- 全部游戏页的卡片按行居中，使用官方 `474 × 474` 国服封面。封面区随卡宽保持 `1:1` 并等比完整显示，游戏名称、行内状态、进度和快捷操作位于封面下方。
- 全部游戏页用同一张卡片控制背景预览和主题色边框。进入时预览首张卡片，移开鼠标后保留最后一次预览。
- 全部游戏页按当前语言批量请求官方 `get_game_image`。专用背景与远程封面分别读取 `bg` 和 `cover`，缺图或加载失败时使用对应的包内资源。卡片悬停 `200ms` 后匿名预取该游戏主页并预热壁纸、首张轮播和静态热点，刷新缓存期间保持目录选中状态。
- 主页按游戏和语言读取七天缓存，正常请求带设备标识和当前会话。窗口重新激活或网络恢复时尝试刷新，前台主页每五分钟刷新。连续请求最多每 `30s` 重新验证一次，失效响应保留已有内容。
- 双击主页空白处可临时隐藏公告轮播、热点和媒体栏，并收起数据面板。再次双击恢复页面。右击空白处只收起数据面板。左栏和开始游戏按钮在主页沉浸态仍可操作。
- 右栏问卷入口由 `survey_url`、登录态及 `get_survey_pot` 响应共同决定。新问卷红点按游戏记录，打开问卷后消失。
- 终末地启动时按官方规则提示显卡驱动问题。通用提醒可打开厂商页面，NVIDIA 特殊版本提醒可切换到 DirectX 11。
  受影响的 Intel 设备在首次进入终末地主页时自动展开 BIOS 微代码提醒，之后可从消息中心重开。
  已用官方规则响应和模拟硬件读数实窗验证，实体设备上的适配器选择和真实游戏启动仍待联验。[硬件提示核对](Temp/findings/R42-hardware-alerts.md)
- 左栏在下载、排队、暂停和异常时用全图遮罩显示圆环和对应状态。已预约游戏开放下载时显示预约提示和边框动效。

## 远程媒体缓存

实际显示的静态背景、轮播图、热点图片与按钮、右侧栏图片和动态背景视频会持久化到：

```text
%LOCALAPPDATA%\HyperLauncher\Cache\Media\Images
%LOCALAPPDATA%\HyperLauncher\Cache\Media\Videos
```

- 文件名由去除片段后的 URL 计算 SHA-256，保留受支持的安全扩展名；同一资源的并发请求只执行一次下载。
- 新鲜期为 30 天，与当前官方媒体 CDN 的 `max-age=2592000` 一致。过期文件先用于离线回退，同时在后台刷新。
- 图片总预算为 `256 MiB`，单文件上限 `16 MiB`；视频总预算和单文件上限均为 `512 MiB`。启动时和新文件落盘后按最近使用时间淘汰；刚交付给界面的文件有 1 分钟保护期，并发突发时可暂时超过软预算，后续写入或下次启动会继续收敛。
- 视频缓存未命中时立即在线播放，同时后台完整下载到临时文件并原子提交；下载完成后在当前视频播放结束时切到本地文件，后续启动直接使用本地文件。两分钟超时分别约束响应头和单次读取停滞，不限制完整视频必须在两分钟内下载完。
- 启动器设置页的“清理缓存”统计并清理接口响应、媒体缓存与游戏下载暂存；游戏主页主按钮菜单中的“清理下载缓存”仍只处理游戏下载暂存。

接口 JSON 使用独立的磁盘缓存，不能与媒体文件混为一谈；安装包和更新分片仍由下载/安装服务管理。

## 本地数据

默认数据目录为：

```text
%LOCALAPPDATA%\HyperLauncher
```

其中包含：

- `settings.json`：启动器与各游戏设置。
- `session.bin`：使用 Windows DPAPI 保护的登录会话。
- `Cache\Media\`：按图片和视频分区的远程媒体缓存。
- `cache\api\`：主页接口 JSON 响应缓存。
- `logs\launcher.log`：项目自己的运行日志。

调试问题前应先备份该目录。不要把会话文件、日志或本机路径提交到仓库。

## 文档入口

- [README.md](README.md)：面向开发者的项目概览、构建方式和能力边界。
- [AGENTS.md](AGENTS.md)：官方还原工作流、代码地图、约束和验证清单。
- [Temp 研究索引](Temp/README.md)：按问题定位官方资源、IDA 数据库及研究记录，并判断旧文档是否仍适用。

确认功能是否已接入时，以当前代码和实测结果为准，再参考根目录文档和 `Temp` 中的研究记录。确认还原目标时，优先查对应版本的官方实现。

## 说明

本项目用于学习和技术研究。仓库中的接口分析与兼容实现不代表官方承诺；远程接口、资源地址和认证流程可能随时变化。
