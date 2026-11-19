# AGENTS.md - HyperLauncher 接手说明

本文档是后续 AI 和开发者的工作入口。功能状态以当前代码和实测为准。

## 0. 官方还原工作流

**项目以还原官方启动器为先。** 用户要求还原或指出差异时，先确认对应官方版本的实现，再改 HyperLauncher。官方的布局、素材、动效和状态行为是验收目标，原有 HyperLauncher 界面用于定位差异。截图用来标出问题和比对结果。官方已有的功能无需另起一套视觉方案。

1. **先定位已有证据。** 查 [Temp 研究索引](Temp/README.md)，核对官方启动器版本、地区、对应游戏和页面状态。界面优先查对应版本的 Web JS/CSS、内联 SVG 和静态资源，同时打开官方窗口走一遍实际交互。早期归档和当前版本不一致时，用对应版本的程序或资源复核。
2. **在 `Temp/` 内分析官方副本。** 官方安装目录和游戏目录只读。缺少证据时，将所需的程序集、`res/web` 文件或资源复制到 `Temp/` 下，再格式化脚本、提取资源或建立 IDA 数据库。布局与动效先查 Web；账号、窗口、更新及 Web 桥接查原生层。涉及原生分支时优先用 IDA MCP 查看函数、调用者、字符串和交叉引用，沿实际调用路径核对触发条件、状态码和后续通知。不要凭函数名、单个字符串或单次请求判断行为，也不要记录真实凭据。
3. **按官方素材和参数实现。** 有官方 PNG、WebP、SVG 或内联路径就复用，保留原始路径、`viewBox`、画布留白、裁剪、填充规则和对齐。Avalonia 需要转换资源时，转换后对照原资产。只有官方本身用样式或程序绘制时，才按查到的几何与样式绘制。还原尺寸、色值、层级、时长、延时和缓动曲线；明确状态按游戏、页面还是会话保存。遇到未取得的关键素材或未确认的行为，先记录缺口，避免用猜测补齐并宣称已还原。
4. **在实际窗口比较并记录。** 用相同游戏和对应状态对照官方与本项目，至少检查任务涉及的正常态、悬停、开关、切换顺序、快速反复操作和动画中间帧。涉及异步数据时覆盖加载、空状态和失败分支，必要时用隔离数据复现。业务改动同时核对正常路径、失败响应和状态清理。记录官方版本、来源文件或函数地址、验证结果和未验证项。编译和测试是工程验证，视觉与交互结论来自实际运行。

### 对照范例

- **明日方舟和终末地角色看板**查 `Temp/scratch/dashboard-160-source/` 的 1.6.0 官方 JS、CSS、图案和定位记录。弧形凸起、进度条、分隔线、游戏标志和图案要核对原始坐标和裁剪；开关状态要验证 A 游戏展开 → B 游戏收起或保持它自己上次的状态 → A 游戏保持展开，并检查入场、退场和进度条动效。
- **右侧媒体栏**从官方 SVG 查画布和图形本身的尺寸。官方 `30×30` 画布常含留白，按裁紧的图形边界缩放会让部分图标忽大忽小。
- **左栏与全部游戏页**查 `Temp/findings/R27-catalogue-artwork.md`。全部游戏页保留本项目的横向网格、快捷操作和排序，专用背景按官方 `get_game_image` 批量接口获取。
- **账号凭据**查 `Temp/findings/R20-account-login.md`、`Temp/findings/R26-account-session-expiry.md` 和 `Temp/findings/R29-account-interactive.md`。三份记录分别覆盖基础登录、会话过期、极验与扫码及浏览器换码。

## 1. 信息优先级

判断 HyperLauncher **已经实现什么**时，按以下优先级核对。判断 **应该还原成什么**按第 0 节查官方证据。

1. 当前代码、生产接口返回和实际运行结果。
2. 根目录 `README.md` 与本文档。
3. `Temp/findings/` 中有明确证据的研究报告。
4. `Temp` 下旧的架构、UI、实施计划和交接文档。

`Temp` 是本机研究归档，由 Git 忽略。新克隆缺少归档时按第 0 节从对应官方版本重建证据。具体过时清单见 `Temp/README.md`。

## 2. 接手后的第一轮检查

先确认工作树，禁止清理或覆盖不属于自己的改动：

```powershell
git status --short
git diff --check
```

然后建立最小可信基线：

```powershell
dotnet restore HyperLauncher.slnx
dotnet build HyperLauncher.slnx -c Debug
dotnet test HyperLauncher.slnx -c Debug --no-build
dotnet run --project HyperLauncher\HyperLauncher.csproj -c Debug
```

保留的回归测试覆盖启动参数、安装发现、媒体缓存、下载并发、开机注册回滚、会话失效，以及官方更新的 AES 分卷、
`HDIFFSF20` 和隔离事务。UI 和真实大文件下载须另行实测。涉及 AOT、裁剪、JSON 源生成、COM 或原生视频依赖时还要运行：

```powershell
dotnet publish HyperLauncher\HyperLauncher.csproj -c Release -r win-x64 /p:PublishAot=true
```

对 UI 的判断必须来自实际窗口截图和交互，不要只读 XAML。至少检查 `1312 x 754` 窗口中的正常态、悬停态、动态背景和弹层边界。

## 3. 架构与主要入口

### CLI

`HyperLauncher.Cli/` 是只引用 `HyperSDK` 的无界面命令行项目，不得引用 Avalonia 或 GUI ViewModel。命令、生命周期、退出码和当前
安装/更新路径限制见 `Temp/handoff/CLI-DESIGN.md` 与根目录 README；CLI 的 Debug 构建和 AOT publish 已验证，真实大文件 CLI 流程仍属未验证范围。

### 启动和依赖注入

- `HyperLauncher/Program.cs`：FFmpeg 初始化、单实例门禁和 Avalonia 启动。
- `HyperLauncher/App.axaml.cs`：构建服务、加载设置、创建主窗口、初始化托盘并触发账号/游戏刷新。
- `HyperLauncher/Services/TrayLifecycleService.cs`：关闭到托盘、托盘菜单、双击恢复和第二实例唤醒。
- `HyperLauncher/Composition/LauncherBootstrap.cs`：数据目录、设备 ID、渠道和启动器身份。
- `HyperLauncher/Composition/AppHost.cs`：服务和 ViewModel 的 DI 注册（`AddServices` 与 `AddViewModels` 分开）。

`AppHost` 目前注册真实服务，不要因为 `HyperSDK/Fakes/` 仍存在就误判运行时使用假数据。设计时和个别样例可以使用 Fake，实现代码仍应保持可替换接口。

### 界面

- `HyperLauncher/Views/MainWindow.axaml`：固定窗口、外框、左右分栏和顶栏按钮。
- `HyperLauncher/Controls/GameRail.*`：左侧游戏栏以及共享的 `ReorderGesture`。
- `HyperLauncher/Views/Pages/GameHomeView.*`：游戏主页。
- `HyperLauncher/Views/Pages/AllGamesView.*`：全部游戏页和卡片网格。
- `HyperLauncher/ViewModels/GameHomeViewModel.cs`：远程主页内容、背景、公告和侧栏状态。
- `HyperLauncher/ViewModels/GameRailViewModel.cs`：游戏列表、顺序、选择和快捷操作。
- `HyperLauncher/Controls/SidebarFlyout.*`、`MediaRail.*`：右侧媒体栏及跨窗口弹层。
- `HyperLauncher/Views/Dialogs/`：登录、设置、个人中心、消息、完整性检查等对话框。

### 业务层

- `HyperSDK/Api/`：启动器生产 HTTP API、DTO、源生成 JSON 和缓存键。
- `HyperSDK/Content/`：接口响应缓存、媒体文件缓存及主页内容解析。
- `HyperSDK/Session/`：国服密码、短信、扫码、浏览器会话换码和 DPAPI 存储。极验网页宿主位于 `HyperLauncher/Views/Dialogs/AccountVerificationWindow.cs`。
- `HyperSDK/Games/`：官方安装探测、游戏注册、进程启动和 Windows DLL 注入。
- `HyperSDK/Download/`：分块下载、恢复、限速及任务状态。
- `HyperSDK/Install/`：清单解析、安装、更新、校验和文件提交。
- `HyperSDK/Orchestration/`：主按钮、预下载、校验及 UI 状态编排。
- `HyperSDK/Selection/`：当前游戏与游戏顺序持久化。
- `HyperSDK/Storage/`：启动器和游戏设置。
- `HyperSDK.Tests/`：HyperSDK 单元测试，覆盖三款游戏的启动参数、能力门禁、缓存/设置边界，以及官方更新的格式和隔离事务链。

`HyperSDK` 不得引用 Avalonia。UI 通过 `HyperSDK/Abstractions/` 中的接口访问业务服务。

## 4. 当前界面基线

- 主窗口固定 `1312 x 754`，`CanResize=False`。
- 外层 `Margin=16` 给透明阴影和圆角留空间，不能把背景铺满整个窗口。
- 主内容网格为 `88,8,*`：左栏 `88px`，中间 `8px` 透明细缝，右侧页面占剩余空间。
- 左栏和右侧页面是两个独立表面，不应合成一整块不透明背景。
- 终末地、明日方舟、泡姆泡姆使用各自主题强调色；选中线、按钮和焦点态不能写死黄色。
- 主按钮上方只保留业务状态提示，不再用 `InstalledVersion` 补充副标题；游戏版本仍在设置页显示并参与更新判断。
- 页面级变换动画必须用静态名称限定目标，例如 `Path#PreDownloadArrow` 与 `Panel#PreDownloadSpinner`。
  Avalonia 会在动态类条件生效前准备动画；只用 `Panel.xxx`/`Path.xxx` 可能触及其他模板控件并报变换类型不匹配。
- 预下载圆形按钮通过 `PreDownloadButtonPresentation` 的主题普通类选择各游戏正常、悬停和按下画刷；不能只绑定全局
  `HlAccentBrush`，否则切换到明日方舟或泡姆泡姆仍会显示终末地黄色。
- 角色看板以官方 1.6.0 Web 布局为基准。主页底部 `80px` 是主体，有角色数据时右上方的 `20px` 弧形凸起承载数据延迟说明。装饰层使用统一的 `1160×100` 坐标系，终末地图纹与罗德岛标志按原始 SVG 画布定位和裁剪。终末地用斜纹刻度分隔理智和任务，任务条为 `2px` 白色填充，数字和操作按钮按主题取色。明日方舟主要读数之间用斜线分隔，右侧复用官方 `pattern3` PNG。加载、未登录和空看板沿用平底板。
- 角色看板按 `appcode` 保存当前会话中的展开状态，切换游戏后恢复对应状态。底板上下滑动 `300ms`，有角色数据时分层和读数错峰入场，终末地进度延迟 `500ms` 后在 `600ms` 内填充。减少动态效果时直接显示目标状态，旧帧回调不得影响新一次展开。
- 看板查询随账号和游戏变化更新，晚到的旧查询不得覆盖当前角色。成功返回空看板时显示无角色提示，查询失败时保留同一角色已有数据和更新时间，首次查询失败时允许重试。国内版使用默认角色。
- 密码框通过停用 IME 候选避免中文输入干扰。
- 游戏背景来自生产接口。动态视频存在时应优先显示视频，静态图用于切换或回退。
- 需要模糊的半透明区域必须透出当前动态画面；如果平台效果不可靠，宁可保留半透明变暗，也不能叠一张固定背景截图。当前右侧媒体栏在静态和动态壁纸下都采用统一半透明暗层，不启用实时模糊。
- 用户在同一游戏内切换静态/动态壁纸时，视频按官方 `800ms` 标准 ease-in-out 淡入或淡出，与热点交叉淡化同步；
  切到静态时 `FfmpegVideoSurface.CloseDelay` 同步延长到 `800ms`，淡出结束后才撤帧停解码。
- `FfmpegVideoSurface` 优先 D3D11VA 硬件解码（回读 NV12 后转换），设备创建、解码器打开或表面回读失败时本进程改用
  软件解码（最多 4 线程）。输出按控件实际像素和拉伸方式缩小到显示尺寸，不放大；帧节拍使用高精度可等待计时器，
  不得改回 `Sleep(1)`/`Yield` 空转。终末地 `2324x1392` 视频实测：动态壁纸额外开销由约 65% 单核、+240 MB
  降到约 27% 单核、+35 MB 工作集；强制软件解码约 44% 单核。
- `FfmpegVideoSurface` 自绘必须应用 Skia lease 的 `CurrentOpacity`。Avalonia Skia 默认不为 `PushOpacity` 建图层，
  直接 `DrawImage` 会让控件 `Opacity` 和所有视频淡入淡出失效，表现为背景硬切。
- 官方动态壁纸源码只有单个 `<video loop>`，没有 `ended` 淡出逻辑；已缓存的终末地视频首尾素材本身交叉淡化，循环边界只需让播放器从 `Ended` 状态继续 `Play()`。
- 右侧媒体栏宽 `56px`。工具弹层内容宽度按 `20 + 列数 * 68` 计算，终末地三列为 `224px`，另有 `10px` 透明连接区。缩略图为 `36px`。主栏图标使用官方 `30×30` SVG 画布，保留各自留白和填充规则。
- 公告面板上下部分直角连接，只有外边框圆角；文章列表比上方图片区域略亮，滚到底部后隐藏下方渐暗遮罩。
- 游戏切换时不得先清空背景。旧静态图保留到目标图准备完成，再按官方参数执行 `400ms ease-in-out` 双层交叉淡化；旧视频在选择变化时立即开始 `300ms` 淡出，随后才撤帧并停止解码，新视频首帧用 `800ms` 淡入。
- 页脚和热点从下方 `20px`、右侧媒体栏从右侧 `20px` 配合透明度进行 `300ms` 入场。不得串行等待网络内容；选择变化时先设置隐藏起点、清除旧内容并切换目标身份，下一渲染拍开始入场，内容读取同时进行。快速连续切换时旧渲染回调不得覆盖新状态。
- 主页热点（logo 图和跳转按钮）分两层：`single_ent` 用于静态壁纸，`video_single_ent` 用于动态壁纸（官方 Web 0.2.15 起）。
  内容带 `video_url` 且用户选择动态壁纸时只显示视频层，视频层为空则不显示热点，不得回退到静态层；切换按官方 `800ms`
  交叉淡化，曲线为 Tailwind `ease-in-out` 编译结果 `cubic-bezier(.4,0,.2,1)`（不是视频使用的标准 `.42,0,.58,1`），未激活层不可点击。层选择按内容和设置决定，不等待视频实际出帧。
- 轮播图使用水平滑动而非交叉淡化，自动切换间隔为 5 秒；同一游戏内目标图片未加载时保留当前帧，内容服务切换游戏时仍应立即清除旧帧。
- 公告页签使用一条随选中项平移并改变宽度的指示线，过渡时间 `300ms`。轮播与公告共享外层裁剪和边框，中间不得另加分隔条。
- 游戏设置按钮以实际 `MenuFlyout.IsOpen` 为准：打开时先在 `100ms` 内汇聚三条线并隐藏中线，再用 `100ms` 旋转成 X；关闭时反向执行。`ReduceMotion` 或系统减少动画时直接切换最终状态。
- 全部游戏页的 `200ms` 入场和 `100ms` 退场只作用于 `MotionContent`，根 `Border` 的深色背景必须始终不透明，避免退场时透出窗口后方；重复点击同一导航目标不得重启待定计时器。
- 左栏游戏列表垂直居中，打开全部游戏页时只高亮全部游戏入口，返回主页恢复原游戏高亮。鼠标移过 `8px` 开始左栏拖动排序，磁贴沿纵轴移动并限制在滚动视口内。
- 全部游戏卡片使用官方 `474 × 474` 国服封面，卡宽上限为 `256px`，图像区与卡片等宽等高。等比显示完整画面，状态、进度和快捷操作置于封面下方。卡片的状态图标按图形边界与文字垂直居中。保留横向排序。
- 全部游戏页从 `batch_proxy` 批量读取 `get_game_image_rsp.bg`，按 `appcode` 与卡片关联。请求带当前语言，进入时读取七天有效期的接口缓存并刷新。进入时预览首张卡片，悬停后保留最后一次预览。缺少远程图或加载失败时回退本地同页背景。使用共享媒体缓存和 `400ms` 交叉淡化。较早的预览请求不得覆盖新目标。
- `IContentService.Updates` 必须携带 `AppCode` 与内容，主页用它接收缓存命中后的后台刷新；不得重新用可变游戏变量和无身份的 `Content` 事件异步配对。

UI 改动按第 0 节执行。旧版 `Temp/render/site/` 与 `Temp/web-pretty/` 用于查实现线索，涉及 1.6.0 看板时优先使用该版本的 Web 副本。

## 5. 工程硬约束

- 目标平台只有 Windows x64，目标框架为 `net11.0`，C# 使用目标框架的默认版本。当前仓库未固定 SDK 版本。
- 新写和修改代码时持续优先采用当前 .NET/C# 提供的合适特性，已有逻辑遇到改善类型约束、取消语义、分配或可读性的机会时也一并迁移。有限状态和异构结果优先考虑 `closed`/`union`，嵌套循环需要跨层跳转时考虑标签循环，属性和集合优先考虑 `field`、集合表达式及适用的 BCL API。每次按代码场景取舍并验证 Native AOT。
- `Directory.Build.props` 开启 AOT、裁剪和单文件分析，项目自身的 `IL2xxx`/`IL3xxx` 诊断在普通构建中视为错误。
- JSON 必须使用 `JsonSerializerContext` 源生成元数据，不能依赖反射序列化。
- CLI 的成功结果用 C# 15 `union` 穷尽分支，每个分支继续按具体结果类型走源生成 JSON。个人中心的 `closed` 状态由成功分支携带角色数据。
- XAML 使用编译绑定。新增绑定时设置正确的 `x:DataType`，避免运行时反射路径。
- DI 中服务按需使用泛型 `AddSingleton<T>()`（AOT 下由源生成器生成构造代码）或显式工厂；ViewModel 统一注册到 `AddViewModels`，不再各自持有静态 `Resolve<T>()`。
- 原生互操作优先使用源生成方案，并保持 Native AOT 可用。
- 响应式代码使用 lean `ReactiveUI.Avalonia` 与 `ReactiveUI.Primitives`。不得重新引入 `System.Reactive`、
  `ReactiveUI.Avalonia.Reactive` 或其他 `.Reactive` 兼容包，也不得在同一管线混用两套类型。
- 修改响应式代码前先阅读当前 `ReactiveUI.Primitives` NuGet 包根目录的 `Skill.md`；包内
  `.agents/skills/reactiveui-primitives/SKILL.md` 是同一份规范。迁移边界统一使用 `RxVoid`、`ISequencer`、
  `Signal<T>`、`StateSignal<T>`、`ReplaySignal<T>` 与 `MultipleDisposable` 等 lean API。
- Avalonia UI 通知使用 `AvaloniaScheduler.Instance`，后台工作使用 Primitives 的 sequencer；`HyperSDK`
  只能引用不含 Avalonia 的 `ReactiveUI.Primitives`。完成相关改动后检查传递依赖中不得出现
  `System.Reactive`。
- 新增代码注释使用中文；注释应解释约束或原因，不重复代码字面含义。
- 新增用户可见文本应进入本地化资源，远程内容原文除外。
- 手工修改前先查看工作树。不得重置、覆盖或顺手格式化用户的无关改动。
- 官方启动器安装目录和游戏目录默认按只读证据源处理。除非任务明确要求安装、移动、修复或删除，否则不要写入。

## 6. 已接通能力与验证边界

### 已接通

- 三款游戏的已安装探测和游戏启动。
- 生产公告、轮播图、游戏图标、静态/动态背景、热点和媒体侧栏。
- 接口响应与实际显示媒体的分层磁盘缓存、容量淘汰和网络失败回退。
- 主按钮状态编排、下载/安装/校验/修复服务链。
- 官方 v2 游戏更新：内容解析保留正式 `patch` 与 `pre_patch` 归档元数据，预下载只保存没有密码的加密分卷；正式更新
  在源/目标版本和分卷元数据完全匹配时才使用发布的 `cd_key` 解密缓存，否则下载 `patch.url` 的普通 ZIP。两条来源
  共同解析 `patch.json` 和加密 `verify_files`，使用 .NET 11 `ZipArchiveEntry.Open(password)` 解压 AES，托管应用无压缩/
  zlib `HDIFFSF20`，复制后按 `verify_files` 的 `move`/`patch` 子集逐项校验，再经 `InstallJournal` 提交；不能把
  完整 `game_files` 当成本次更新的最终校验范围。补丁格式不支持、基础文件不匹配或结果校验失败时
  从完整文件 CDN 回退并恢复下载阶段进度；归档路径和 `delete_files.txt` 都必须经过 `PathSafety`。事务日志先于
  文件位移持久化，`installed_files.json` 与游戏文件一同回滚；回滚未能恢复全部文件时保留 pending、日志和备份，
  解除占用后可重试。终末地 `1.3.3 -> 1.4.4` 已按 Range
  提取三份真实补丁完成托管 patch、隔离事务和目标校验，并用临时上游 HDiffPatch 窄 wrapper 交叉验证；没有下载
  完整 16.6 GB 更新包，原生实现尚未接入产品。
- 明日方舟 `76.0.0 -> 77.0.0` 的生产 `pre_patch` 四卷已实测下载、校验和复用；`75.0.0 -> 76.0.0` 响应中的 AES
  `patch.patches[]` 已实测下载、解压和 patch/verify 元数据解析，但这不是无缓存时的正式普通 `patch.url`；因没有
  75.0.0 基础安装，也未执行最终文件替换。明日方舟正式包包含
  大量 `diffType=2`，不能用终末地的小样本结果替代验证。
- 终末地 `1.4.4 -> 1.5.3` 的生产 `pre_patch` 已在 2026-09-01 实测可发现；主页在主按钮左侧显示官方同布局的
  `60px` 圆形预下载按钮。预下载只缓存并校验加密分卷，不要求或推测 `cd_key`，不执行解压、HDiff 和替换；注册表
  发现安装版本后会强制刷新一次内容，避免启动早期的空版本响应缓存隐藏按钮，用户点击时还会刷新短时效签名 URL。
- 预下载缓存身份同时记录源版本和目标版本。正式更新只有两者都与正式 `patch.patches[]` 一致、且所有分卷按文件名、
  大小和 MD5 命中时才复用并用 `cd_key` 解密；否则只下载 `patch.url` 普通 ZIP，不得下载或解密不完整的 AES 分卷。
  全部分卷命中时不得再次下载正式更新归档，只下载正式期元数据。版本不匹配时不得复用或清除该预下载缓存。
- 主按钮对照官方 Web 0.2.15：胶囊始终为主题色（悬停/按下变色），只有游戏中、已预约、服务停止、不可用显示禁用灰；
  进度只体现在 26px 图标外圈进度环（`ActionProgressRing`），按钮内不填充、不显示百分比。下载中箭头循环下潜，悬停换暂停图标；
  暂停/排队/异常悬停换下载箭头。主游戏显示下载进度时隐藏预下载按钮；预下载 tooltip 只在 下载/继续/已完成 悬停显示，
  异常态常驻显示。
- 主按钮处于 `UpdateGame` 时先调用 `IGameActionService.EstimateUpdateAsync`，非空才弹官方更新确认框（`ConfirmRequest` +
  `UpdateConfirmDetail`）。估算与安装器预检共用 `GameInstaller.OfficialPayloadBytes`/`DiskSpace.Plan`；预下载只在身份、
  `cd_key` 和全部分卷大小都命中时计为“已预下载”，与安装器只复用完整缓存的规则一致。估算失败返回 null，不得挡住更新。
  文案来自官方 1.6.0 `GlobalTranslator`（`update.confirm.*`，`i18n_build.py` 的 `gt160:` 来源）。机械硬盘提醒未确认下载行为，不得显示。
- 进度文本规则在 `ProgressDisplay`：字节按 1024 进位、单位止于 GB、`toFixed(1)` 后去掉多余的 0、与系统区域无关；解压隐藏
  已处理量，复制按文件数计数；同一阶段内收到 0/0 进度时保留上一次有效值。浮窗进度条为官方斜纹轨道（`HatchedProgressBar`）。
- 主按钮和预下载按钮的活动进度使用官方 `320px` 悬浮下载卡，显示百分比、已处理量、速度和剩余时间；暂停、排队、
  错误态保留最后进度并把速度显示为 `0 MB/S`、剩余时间显示为 `--:--:--`。
- 国内支持密码、短信及 App 扫码登录，均通过 `/user/info/v1/basic` 初始化用户并写入 DPAPI 会话。扫码只在对应页签
  查询，手机确认后才兑换令牌。二维码过期可以刷新，切换页签或关闭对话框会取消旧轮询。
- 密码登录、短信发送及短信登录的极验 V3 挑战使用独立 WebView2 窗口。验证结果只返回触发挑战的原请求，续发一次，
  取消后终止该操作。账号 HTTP 客户端禁用重定向，避免带凭据的请求被转发。
- 通行证账号中心和已核对的国服充值路径使用服务端下发的 `x_session_code`。三秒超时、服务失败、会话退出或切换
  均回退到普通页面链接。顶栏充值入口使用当前游戏内容的 `payment_url`，页面切换后不复用旧游戏链接。
  主按钮的展开菜单只承载游戏操作和设置，充值入口由顶栏统一提供。
- 国服会话按官方 1.6.0 在启动恢复、窗口重新激活和登录后每 30 分钟调用 basic 接口。该接口确认 `status=3`
  后清除内存及本地会话并提示重新登录；在后台或托盘过期时，提示在窗口重新激活后显示。网络异常保留会话，
  迟到的过期响应只能清理发出请求时的会话。证据见 `Temp/findings/R26-account-session-expiry.md`。
- 全部游戏页、左侧游戏栏和游戏顺序持久化。
- 设置、消息、个人中心、角色看板及多种操作对话框；个人中心按当前游戏查询默认角色，不展示账号资料；下载并发、限速、沉浸模式、动态效果、动态壁纸、开机启动和关闭到托盘均已有实际消费者。
- 个人中心仅在角色请求成功且结果为空时显示无角色。请求失败提供重试，任一接口已提供可用角色时仍显示角色。看板与角色列表通过查询参数提交凭据，SDK 异常和日志只保留安全诊断字段。
- 三款游戏均已接入渠道切换：业务游戏键使用官方 `appcode`，注册表按 appcode 聚合多个安装实例并保留绝对路径及渠道信息；先读取活动安装的加密 `config.ini`，目标只使用代码内置的官方服（`1/1`）与哔哩哔哩服（`2/2`）请求上下文。目标渠道已有独立目录时只切换启动路径，未安装目标才执行清单差异规划和文件替换；设置页显示清单规划完成后的全部差异文件，使用可滚动列表承载大量路径。其余主按钮进度、暂停恢复取消和差异校验规则保持不变。
- 终末地专属渲染模式，以及三款游戏通用的自定义启动命令行。
- 每个游戏独立保存 DLL 注入配置；启动时可按顺序使用 `RemoteThread` 或 `ThreadContext` 加载绝对 `.dll` 路径。两种方式均由 CsWin32 生成 Windows API，ThreadContext 的 x64 远程调用桩使用 Iced 生成；注入失败时不登记运行进程并终止刚创建的进程。已在管理员启动器下对明日方舟 `EndfieldToolkit.Runtime.dll` 分别完成两种方式的真实注入测试；其他游戏、其他用户 DLL、反向权限场景仍未完整验证。启动器清单要求 `requireAdministrator`，游戏由普通 `CreateProcess` 继承启动器管理员令牌，避免每次启动游戏单独 `runas`。

### 仍需谨慎声明

- 扫码申请和未扫描状态已用国服生产接口验证。极验桥接、扫码状态和浏览器换码已做隔离验证，真实账号授权完成后
  的生产登录及浏览器接收短时码仍待验证。WebView2 宿主已用普通用户权限的 Native AOT 隔离程序验证，管理员模式
  待实测。活动链接携带登录态及账号特殊状态处理尚未还原。
- 国际服账号流程尚未完整实现和验证。
- 大文件安装、跨版本更新、修复、断点续传和异常恢复缺少系统化端到端测试。
- 官方 v2 更新已有三份真实终末地文件的 patch 和隔离事务验证，但完整多 GB 更新安装、预下载到正式更新复用、
  暂停恢复、权限、磁盘不足和回滚尚未端到端验证。托管补丁器只支持 `HDIFFSF20` 的无压缩和 zlib；其他 HDiff/
  压缩格式仍依赖完整文件回退。原生 HDiffPatch 仅完成同样本的临时交叉测试，方案评估见
  `Temp/findings/R19-hdiff-native-vs-managed.md`。
- 当前终末地生产预下载元数据和 UI 已实测，小型隔离分卷下载、MD5 校验及“不解压”有自动测试；真实约 `8.6 GB`
  分卷未下载，正式期获得 `cd_key` 后的缓存复用仍未端到端验证，见 `Temp/findings/R21-live-predownload.md`。
- 终末地正式 `patch.url` 已用 Range 确认是普通 ZIP，且 CDN 实际长度可与 `patch.package_size` 不同；约 48 GB 的
  普通包尚未完整下载或安装。当前无缓存正式更新使用小型隔离普通 ZIP 做自动测试。
- `1.2.4` 和 `1.3.3` 的生产响应都以各自专用 patch 直接升级到 `1.4.4`，分卷计划不同；解析与源/目标版本门禁已有
  自动测试，真实多 GB 跨版本安装仍未执行，见 `Temp/findings/R22-cross-version-update.md`。
- 启动器自更新未实现；关于页不得在没有实际检查时声称“已是最新版本”。
- 单元测试目前只覆盖少量纯逻辑；仍没有 UI 自动化和下载、安装端到端测试。
- 渠道配置、差异规划和本地 `config.ini` 识别已有单元测试；明日方舟授权安装目录已实测官服到哔哩哔哩服的大文件切换，反向切换、其他游戏、权限、回滚和渠道登录仍未端到端验证。只有目标清单成功获取后才允许删除，无法获取目标清单时禁止切换。
- 启动器进程现在由应用清单请求管理员权限；游戏使用普通进程创建继承该令牌，启动器启动、开机自启和第二实例唤醒需考虑 UAC 及完整性级别影响。

### 游戏设置约束

- 渲染模式能力统一定义在 `HyperSDK/Games/KnownGames.cs`，仅终末地为真。设置页、主按钮菜单和 `GameLaunchProfile` 都必须使用这份能力，不能只隐藏 UI。
- `GameSettings.LaunchArguments` 对三款游戏都有效。实际启动与桌面快捷方式都应携带它，不要把它误改成终末地专属。
- `GameSettings.AutoUpdate` 暂无生产消费者，字段仅用于设置兼容；在完整更新策略落地前不要重新暴露无效开关。

### 启动器设置约束

- 默认游戏下载根目录统一由 `InstallLocations.DefaultParentRoot` 定义，为 `AppContext.BaseDirectory/Games`。设置页显示、游戏下载、预下载、校验与缓存扫描不得各自定义其他回退目录。
- `DownloadHost.BindSettings` 把 `MaxParallelDownloads` 与 `DownloadSpeedLimit` 接入所有真实下载器共享的总预算；两项设置都会实时约束运行中和后续创建的传输。
- `ReduceMotion` 与 `DynamicWallpaper` 相互独立。减少动态效果可取消背景和轮播过渡，但不得借此隐藏或停止视频背景。
- 根 `MainViewModel` 必须在应用生命周期中激活，否则沉浸模式和内容订阅不会响应设置变化。
- 开机启动使用 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，默认不得注册；设置或注册表写入失败时必须回滚两侧状态并提示。启动时以持久设置为准清理残留项，已启用时同步刷新移动后的可执行文件路径。
- 关闭到托盘只拦截普通窗口关闭，不得阻止系统关机或应用显式退出；托盘菜单、双击图标和第二实例激活都应能恢复并前置同一个主窗口。
- 自更新需要可信版本清单、发布源、完整性验证和独立替换流程；这些能力齐备前不得重新显示自动更新开关或最新版本状态。
- 国内启动器协议地址取自官方 `Games.exe`：`https://user.hypergryph.com/protocol/plain/launcher/privacy` 与 `.../service`。不要改回用户中心空壳路径，也不要臆造地址。

### 媒体缓存约束

- `HyperSDK/Content/MediaFileCache.cs` 只接受绝对 HTTP(S) URL，图片和视频分别保存在 `Cache/Media/Images` 与 `Cache/Media/Videos`。
- 缓存实际渲染的主背景、热点、轮播和侧栏图片以及动态视频，不预下载接口中未被界面使用的字段。
- URL SHA-256 是文件身份；默认新鲜期 30 天，图片/视频软预算分别为 `256 MiB` 与 `512 MiB`，按显式更新时间维护 LRU。运行期刚交付的路径保留 1 分钟淘汰保护，并发突发可暂时超预算，启动时会无保护地收敛。
- 下载使用同目录唯一临时文件并原子替换。空响应、明显错误的内容类型和超过单文件上限的响应不得提交。
- 过期媒体应立即回退旧文件并后台合并刷新；清理缓存会推进并取消旧缓存代次，清理前启动的任务不得继续传输或在清理完成后重新提交。
- 视频首次未命中时优先在线播放并后台完整缓存。缓存完成后只记录本地路径，在 `MediaEnded` 循环边界切换，不能在播放中途替换导致画面跳回开头。
- 设置页统计并清理接口响应、媒体与游戏下载暂存；主按钮菜单的“清理下载缓存”保持只清游戏下载暂存。

## 7. 拖动排序回弹

`HyperLauncher/Controls/GameRail.axaml.cs` 中的 `ReorderGesture` 同时服务全部游戏页的横向排序和左侧栏的纵向排序。

回弹使用 `TransformOperationsTransition` 将释放位置留下的位移和 `1.04` 倍缩放过渡到 `TransformOperations.Identity`。启动时先保存控件原有的 `Transitions`、`RenderTransform` 和 `ZIndex`，结束后按顺序移除临时过渡并恢复原值。

不要改回普通 `Animation` 对 `Visual.RenderTransformProperty` 写 `TransformOperations` 关键帧。Avalonia 12.1 没有为该路径注册 animator，会抛出 `No animator registered for the property RenderTransform`。

回弹结束由 `DispatcherTimer.RunOnce` 调度，不创建无人观察的异步任务。每次新按下和控件卸载都会先停止旧回弹；回调还会核对状态对象，避免快速连续拖动时旧回调清理新动画。

修改拖动逻辑后至少验证：原位释放、相邻交换、跨行排序、左侧栏纵向排序、动画未结束时再次拖动，以及调试器 first-chance 输出中不再出现上述异常。

## 8. 高风险区域

- `ReorderGesture` 同时服务两个视图，任何修改都必须验证横向和纵向布局。
- `Popup` 是独立顶层窗口，媒体弹层不能只依赖主按钮的 `PointerExited`。
- 视频播放器、透明窗口、半透明叠层和截图捕获之间存在平台差异。
- 下载和安装代码会操作大文件及真实游戏目录，验证前先使用隔离目录。
- 账号安全验证可能出现额外挑战，不要记录密码、验证码、Token 或完整响应到仓库。
- 远程内容 DTO 的字段可能缺失；保持空值容忍和缓存回退。

## 9. 文档维护规则

- 功能行为或架构发生变化时，同步更新根 `README.md` 和本文档。
- 研究官方启动器时，把所需程序、资源和数据复制到 `Temp/` 后再分析，官方安装目录保持只读。
- 新发现若只是逆向或接口证据，可放入 `Temp/findings/`，但要在根文档中说明它是否已经实现。
- 已过时文档保留原文，在 `Temp/README.md` 中标记状态，不继续修补旧叙述。
- 不使用主观完成度百分比。用“已接通、已实测、未验证、未实现”描述每项状态。
