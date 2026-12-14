# AGENTS.md - HyperLauncher 接手说明

本文档是后续 AI 和开发者的工作入口。功能状态以当前代码和实测为准。

## 0. 官方还原工作流

**项目以还原官方启动器为先。** 用户要求还原或指出差异时，先确认对应官方版本的实现，再改 HyperLauncher。官方的布局、素材、动效和状态行为是验收目标，原有 HyperLauncher 界面用于定位差异。截图用来标出问题和比对结果。官方已有的功能无需另起一套视觉方案。

1. **先定位已有证据。** 查 [Temp 研究索引](Temp/README.md)，核对官方启动器版本、地区、对应游戏和页面状态。界面优先查对应版本的 Web JS/CSS、内联 SVG 和静态资源，同时打开官方窗口走一遍实际交互。早期归档和当前版本不一致时，用对应版本的程序或资源复核。
2. **在 `Temp/` 内分析官方副本。** 官方安装目录和游戏目录只读。缺少证据时，将所需的程序集、`res/web` 文件或资源复制到 `Temp/` 下，再格式化脚本、提取资源或建立 IDA 数据库。布局与动效先查 Web；账号、窗口、更新及 Web 桥接查原生层。涉及原生分支时优先用 IDA MCP 查看函数、调用者、字符串和交叉引用，沿实际调用路径核对触发条件、状态码和后续通知。不要凭函数名、单个字符串或单次请求判断行为，也不要记录真实凭据。
3. **按官方素材和参数实现。** 有官方 PNG、WebP、SVG 或内联路径就复用，保留原始路径、`viewBox`、画布留白、裁剪、填充规则和对齐。Avalonia 需要转换资源时，转换后对照原资产。只有官方本身用样式或程序绘制时，才按查到的几何与样式绘制。还原尺寸、色值、层级、时长、延时和缓动曲线；明确状态按游戏、页面还是会话保存。遇到未取得的关键素材或未确认的行为，先记录缺口，避免用猜测补齐并宣称已还原。
4. **在实际窗口比较并记录。** 用相同游戏和对应状态对照官方与本项目，至少检查任务涉及的正常态、悬停、开关、切换顺序、快速反复操作和动画中间帧。涉及异步数据时覆盖加载、空状态和失败分支，必要时用隔离数据复现。业务改动同时核对正常路径、失败响应和状态清理。记录官方版本、来源文件或函数地址、验证结果和未验证项。编译和测试是工程验证，视觉与交互结论来自实际运行。

### 对照范例

- **国服 1.7.3 更新**查 [R43](Temp/findings/R43-launcher-1.7.3.md)。终末地分发 `1.7.3.1704` 与通用官服 `1.7.3.1711` 都用 Web `0.2.16`。HyperLauncher 已接入页面展示开关、窗口播放门禁、新版公告和轮播、左栏远程图标、云游戏和 WhatsApp 入口。手柄首轮支持 Windows XInput。GamesPerf 自动降级与配置文件专项处理仍在研究范围。
- **明日方舟和终末地角色看板**查 `Temp/scratch/dashboard-160-source/` 的 1.6.0 官方 JS、CSS、图案和定位记录。弧形凸起、进度条、分隔线、游戏标志和图案要核对原始坐标和裁剪；开关状态要验证 A 游戏展开 → B 游戏收起或保持它自己上次的状态 → A 游戏保持展开，并检查入场、退场和进度条动效。
- **右侧媒体栏**从官方 SVG 查画布和图形本身的尺寸。官方 `30×30` 画布常含留白，按裁紧的图形边界缩放会让部分图标忽大忽小。
- **左栏与全部游戏页**查 `Temp/findings/R27-catalogue-artwork.md`。全部游戏页保留本项目的横向网格、快捷操作和排序，专用背景按官方 `get_game_image` 批量接口获取。
- **账号凭据**查 `Temp/findings/R20-account-login.md`、`Temp/findings/R26-account-session-expiry.md`、
  `Temp/findings/R29-account-interactive.md` 和 `Temp/findings/R30-account-links-and-restrictions.md`。记录覆盖基础登录、会话过期、极验、扫码、浏览器换码及账号限制。
- **少见状态与硬件通知**查 `Temp/findings/R41-rare-windows.md` 和 `Temp/findings/R42-hardware-alerts.md`。
  用 `Temp/` 内的隔离程序替换硬件读数、规则响应或游戏启动接收端，在真实窗口走完操作并检查设置与结果。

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
`HDIFFSF20` 和官方暂存续作。UI 和真实大文件下载须另行实测。涉及 AOT、裁剪、JSON 源生成、COM 或原生视频依赖时还要运行：

```powershell
dotnet publish HyperLauncher\HyperLauncher.csproj -c Release -r win-x64 /p:PublishAot=true
```

对 UI 的判断必须来自实际窗口截图和交互，不要只读 XAML。至少检查 `1312 x 754` 窗口中的正常态、悬停态、动态背景和弹层边界。

### Gemini 协作

- 优先续用同一 Antigravity CLI 会话。开启交互会话时传入 `--remote-control`，已打开的会话用 `/remote-control`。确认远程查看入口可用后，发给用户跟踪进度。
- 功能开发由 Gemini 主开发。优先把能独立验收的完整功能交给它，允许沿调用链修改功能所需的各层代码。派发时交代用户目标、项目约束、验收条件和双方分工，由 Gemini 自行读代码、选方案和确定改动范围。
- Codex 主审核并负责验收，小范围修正由 Codex 直接处理。可以并行处理边界清楚的独立任务，再核对 Gemini 的实现是否覆盖正常路径、失败分支和用户实际操作。按改动风险做针对性验证，复用现有测试和验证环境。
- 等 Gemini 明确完成或停止后，再审查和接手其负责的文件。CLI 等待超时只代表本地等待结束。

## 3. 架构与主要入口

### CLI

`HyperLauncher.Cli/` 是只引用 `HyperSDK` 的无界面命令行项目，不得引用 Avalonia 或 GUI ViewModel。命令、生命周期、退出码和当前
安装/更新路径限制见 `Temp/handoff/CLI-DESIGN.md` 与根目录 README；CLI 的 Debug 构建和 AOT publish 已验证，真实大文件 CLI 流程仍属未验证范围。

### 启动和依赖注入

- `HyperLauncher/Program.cs`：FFmpeg 初始化、单实例门禁和 Avalonia 启动。
- `HyperLauncher/App.axaml.cs`：构建服务、加载设置、创建主窗口、初始化托盘并触发账号/游戏刷新。
- `HyperLauncher/Services/Shell/TrayLifecycleService.cs`：关闭到托盘、托盘菜单、双击恢复和第二实例唤醒。
- `HyperLauncher/Composition/LauncherBootstrap.cs`：数据目录、设备 ID、渠道和启动器身份。
- `HyperLauncher/Composition/AppHost.cs`：服务和 ViewModel 的 DI 注册（`AddServices` 与 `AddViewModels` 分开）。

`AppHost` 注册实际运行服务。测试专用替身放在 `HyperSDK.Tests` 中，生产项目不包含这些替身。

### 界面

- `HyperLauncher/Views/MainWindow.axaml`：固定窗口、外框、左右分栏和顶栏按钮。
- `HyperLauncher/Controls/Games/GameRail.*`：左侧游戏栏以及共享的 `ReorderGesture`。
- `HyperLauncher/Views/Pages/GameHomeView.*`：游戏主页。
- `HyperLauncher/Views/Pages/AllGamesView.*`：全部游戏页和卡片网格。
- `HyperLauncher/ViewModels/Home/GameHomeViewModel.cs`：远程主页内容、背景、公告和侧栏状态。
- `HyperLauncher/ViewModels/Games/GameRailViewModel.cs`：游戏列表、顺序、选择和快捷操作。
- `HyperLauncher/Controls/Home/SidebarFlyout.*`、`MediaRail.*`：右侧媒体栏及跨窗口弹层。
- `HyperLauncher/Views/Dialogs/` 和 `HyperLauncher/ViewModels/Dialogs/` 按账号、设置、通知和确认提示分组。
- `HyperLauncher/Integrations/Mcp/`：GUI 的 MCP 监听器、窗口交互和 UI 调度。共享协议、游戏状态及暂停下载、账号与角色查询、
  主页内容、公告和通用设置工具在 `HyperSDK.Mcp/`。GUI 使用现有 SDK 服务实例的通知更新界面，宿主专用设置和普通设置应在同一次写入中发布。

### 业务层

- `HyperSDK/Api/`：启动器生产 HTTP API、DTO、源生成 JSON 和缓存键。
- `HyperSDK/Content/`：接口响应缓存、媒体文件缓存及主页内容解析。
- `HyperSDK/Session/`：国服密码、短信、扫码、浏览器会话换码和 DPAPI 存储。极验网页宿主位于 `HyperLauncher/Views/Dialogs/Accounts/AccountVerificationWindow.cs`。
- `HyperSDK/Games/`：官方安装探测、游戏注册、进程启动和 Windows DLL 注入。
- `HyperSDK/Download/`：分块下载、恢复、限速及任务状态。
- `HyperSDK/Install/`：清单解析、安装、更新、校验和文件提交。
- `HyperSDK/Orchestration/`：主按钮、预下载、校验及 UI 状态编排。
- `HyperSDK/Selection/`：当前游戏与游戏顺序持久化。
- `HyperSDK/Storage/`：启动器和游戏设置。
- `HyperSDK/Models/`：GUI、CLI 和独立 SDK 调用方共用的业务模型。MVVM 的模型层也包括 SDK 的业务服务与状态，页面专用展示状态放在各功能的 ViewModel 旁。
- `HyperSDK.Tests/`：HyperSDK 单元测试，覆盖三款游戏的启动参数、能力门禁、缓存/设置边界，以及官方更新格式和中断状态。

`HyperSDK` 不得引用 Avalonia。UI 通过 `HyperSDK/Abstractions/` 中的接口访问业务服务。

## 4. 当前界面基线

- 主窗口固定 `1312 x 754`，`CanResize=False`。
- 官方 1.6.0 原生外框为 `1280 × 720`，四周留出 `16,16,16,18` 的完全透明边距。外框圆角 `24px`，底色为
  `rgba(189,189,189,88)`（Alpha 范围 0–255），边线为 `1px rgba(24,23,26,26)`。
- 主内容网格为 `88,8,*`，中间 `8px` 的窄缝透出半透明外框。左栏和右侧页面各自按 `18px` 圆角裁剪内容，
  两块面板的投影分别画在外框上。对话框遮罩与外框共用边距和圆角。
- 终末地、明日方舟、泡姆泡姆使用各自主题强调色；选中线、按钮和焦点态不能写死黄色。
- 启动器设置与游戏设置共用 `DialogFrame`、`HlSettingsTabs`、`HlSettingsPage` 与 `HlSettingsCard`。设置名称使用 `dialog-label`，补充说明使用灰色小字。保留会影响选择的说明，例如沉浸模式会隐藏哪些内容。
- 主按钮上方只保留业务状态提示，不再用 `InstalledVersion` 补充副标题；游戏版本仍在设置页显示并参与更新判断。
- 页面级变换动画必须用静态名称限定目标，例如 `Path#PreDownloadArrow` 与 `Panel#PreDownloadSpinner`。
  Avalonia 会在动态类条件生效前准备动画；只用 `Panel.xxx`/`Path.xxx` 可能触及其他模板控件并报变换类型不匹配。
- 预下载圆形按钮通过 `PreDownloadButtonPresentation` 的主题普通类选择各游戏正常、悬停和按下画刷；不能只绑定全局
  `HlAccentBrush`，否则切换到明日方舟或泡姆泡姆仍会显示终末地黄色。
- 角色看板以官方 1.6.0 Web 布局为基准。主页底部 `80px` 是主体，有角色数据时右上方的 `20px` 弧形凸起承载数据延迟说明。装饰层使用统一的 `1160×100` 坐标系，终末地图纹与罗德岛标志按原始 SVG 画布定位和裁剪。终末地用斜纹刻度分隔理智和任务，任务条为 `2px` 白色填充，数字和操作按钮按主题取色。明日方舟主要读数之间用斜线分隔，右侧复用官方 `pattern3` PNG。已登录时，加载和无角色状态使用平底板。
- 看板入口和面板均要求有效登录。未登录时隐藏入口与看板，注销或会话失效时同步收起。官方 Web `Dv` 在无令牌时同时停用 `get_kanban` 和 `showDashboard`。
- 角色看板按 `appcode` 保存当前会话中的展开状态，切换游戏后恢复对应状态。底板上下滑动 `300ms`，有角色数据时分层和读数错峰入场，终末地进度延迟 `500ms` 后在 `600ms` 内填充。减少动态效果时直接显示目标状态，旧帧回调不得影响新一次展开。
- 看板查询随账号和游戏变化更新，晚到的旧查询不得覆盖当前角色。成功返回空看板时显示无角色提示，查询失败时保留同一角色已有数据和更新时间，首次查询失败时允许重试。国内版使用默认角色。
- 密码框通过停用 IME 候选避免中文输入干扰。
- 游戏背景来自生产接口。设置的「页面展示 → 启动动态背景」独立于主页的壁纸偏好，默认开启并跨重启保存。关闭全局开关时立即停掉解码，隐藏主页壁纸切换胶囊并激活静态热点。主窗最小化或隐藏至托盘时停止解码和轮播，恢复显示时按保存的壁纸偏好重新播放。
- 静态壁纸按官方 Web `object-cover` 居中裁剪，最终缩放为 `1.027`，按原始尺寸解码后在绘制时采样。主页壁纸默认无渐变遮罩。
- 有动态壁纸时，顶部 `180 × 80` 热区触发壁纸切换胶囊和 `90px` 渐暗层，按官方 Web 0.2.15 同步执行 `300ms` 淡入及
  `20px` 位移，离开时反向收起。选中滑块平移 `56px`，胶囊内的 `4px` 模糊读取 Skia 已绘制的当前壁纸帧。
- 右侧媒体栏按官方 Web 0.2.15 用 `6px` 背景模糊、30% 黑底、`1px` 半透明白边及左侧 `16px` 圆角。模糊在 Skia
  已绘制的当前壁纸帧上采样，输入限制在控件矩形内并沿边界镜像，输出再按圆角裁剪。图标和弹层在模糊层上方。
  投影由独立圆角层绘制，避免被描边的几何路径或栏宽裁剪。
  所有入口共用一个 `30px` 圆形悬停高亮。高亮及问卷红点动画刷新整块玻璃和模糊核的取样边缘，避免只重画一行时混入上一帧。
  没有可用的 Skia 绘制上下文时保留半透明暗层。
- 用户在同一游戏内切换静态/动态壁纸时，视频按官方 `800ms` 标准 ease-in-out 淡入或淡出，与热点交叉淡化同步；
  切到静态时 `FfmpegVideoSurface.CloseDelay` 同步延长到 `800ms`，淡出结束后才撤帧停解码。
- `FfmpegVideoSurface` 优先 D3D11VA 硬件解码（回读 NV12 后转换），设备创建、解码器打开或表面回读失败时本进程改用
  软件解码（最多 4 线程）。输出按控件实际像素和拉伸方式缩小到显示尺寸，不放大；帧节拍使用高精度可等待计时器，
  不得改回 `Sleep(1)`/`Yield` 空转。终末地 `2324x1392` 视频实测：动态壁纸额外开销由约 65% 单核、+240 MB
  降到约 27% 单核、+35 MB 工作集；强制软件解码约 44% 单核。
- `FfmpegVideoSurface` 自绘必须应用 Skia lease 的 `CurrentOpacity`。Avalonia Skia 默认不为 `PushOpacity` 建图层，
  直接 `DrawImage` 会让控件 `Opacity` 和所有视频淡入淡出失效，表现为背景硬切。
- 官方动态壁纸源码只有单个 `<video loop>`，没有 `ended` 淡出逻辑；已缓存的终末地视频首尾素材本身交叉淡化，循环边界只需让播放器从 `Ended` 状态继续 `Play()`。
- 右侧媒体栏宽 `56px`。工具弹层宽度按 `20 + 列数 * 列宽` 计算，国服列宽 `68px`，GRYPHLINE 列宽 `104px` 并允许两行标签，另有 `10px` 透明连接区。高度按二维码、说明和链接实际测量。缩略图为 `36px`。主栏图标使用官方 `30×30` SVG 画布，保留各自留白和填充规则。
- 公告面板上下部分直角连接，只有外边框圆角；文章列表比上方图片区域略亮，滚到底部后隐藏下方渐暗遮罩。
- 游戏切换时不得先清空背景。旧静态图保留到目标图准备完成，再按官方参数执行 `400ms ease-in-out` 双层交叉淡化；旧视频在选择变化时立即开始 `300ms` 淡出，随后才撤帧并停止解码，新视频首帧用 `800ms` 淡入。
- 页脚和热点从下方 `20px`、右侧媒体栏从右侧 `20px` 配合透明度进行 `300ms` 入场。不得串行等待网络内容；选择变化时先设置隐藏起点、清除旧内容并切换目标身份，下一渲染拍开始入场，内容读取同时进行。快速连续切换时旧渲染回调不得覆盖新状态。
- 主页热点（logo 图和跳转按钮）分两层：`single_ent` 用于静态壁纸，`video_single_ent` 用于动态壁纸（官方 Web 0.2.15 起）。
  主窗显示、全局动态背景开启、内容带 `video_url` 且用户选择动态壁纸时只显示视频层，视频层为空则不显示热点，不得回退到静态层。主页手动切换按官方 `800ms`
  交叉淡化，曲线为 Tailwind `ease-in-out` 编译结果 `cubic-bezier(.4,0,.2,1)`（不是视频使用的标准 `.42,0,.58,1`），未激活层不可点击。层选择按内容和设置决定，不等待视频实际出帧。
- 轮播图预载接口前八张图，去掉无法加载的条目，使用水平滑动和 10 秒自动轮播。主窗恢复显示后重新计时完整间隔。轮播和公告分别宽 260 px 与 340 px。新版主页请求使用 `get_latest_banner/get_latest_announcement`，旧主页缓存仍可读。同一游戏内目标图片未加载时保留当前帧，切换游戏或内容语言时清除旧帧。后台更新中未变化的公告、轮播和侧栏保持原交互状态。
- 轮播图片直接显示。多图时箭头与位置指示条共用悬停层，按 Web 0.2.15 在轮播区域进入或离开时以 `300ms` 淡入淡出。离开时立即释放命中，减少动态效果时直接切换。
  箭头使用官方 `16×16` 白色 SVG 路径，左箭头旋转 `180°`。两侧各距图片边缘 `8px`，按钮为 `26×36` 胶囊，悬停底色在 `150ms` 内从 55% 加深至 78%。
- 公告页签使用一条随选中项平移并改变宽度的指示线，过渡时间 `300ms`。轮播与公告共享外层裁剪和边框，中间不得另加分隔条。
- 官方 Web 0.2.15 的列表行仅显示短日期，悬停只高亮行，无完整时间提示。MCP `list_announcements` 和 `open_announcement` 覆盖服务端提供的全部页签。`open_announcement` 的 `locate` 动作使用当前内容的条目 ID 切换页签、滚动并高亮该行。`open_version_info` 复用当前壁纸层的版本资讯入口。
- 游戏设置菜单按官方 Web 0.2.15 使用 `300ms` 透明度过渡和 `220px` 最小宽度。
  图标打开时先在 `100ms` 内汇聚三条线，再用 `100ms` 旋转成 X，关闭时反向执行。
  退场开始时释放菜单项命中，减少动态效果时直接切换。主按钮悬停与菜单按钮各用自己的命中区。
- 全部游戏页的 `200ms` 入场和 `100ms` 退场只作用于 `MotionContent`。主页壁纸保留在底层，目录背景加载后以 `400ms ease-in-out` 淡入并从 `1` 缩放至 `1.027`，返回时反向过渡。重复点击同一导航目标不得重启待定计时器。
- 左栏 Logo 使用 `54 × 48` 原画布。游戏图标内容为 `48 × 48`，磁贴间距 `8px`，选中磁贴使用 `2px rgba(255,255,255,0.75)` 中性描边。游戏列表垂直居中，打开全部游戏页时切换到目录入口高亮，返回主页恢复原游戏高亮。鼠标移过 `8px` 开始左栏拖动排序，磁贴沿纵轴移动并限制在滚动视口内。
- 全部游戏卡片使用官方 `474 × 474` 国服封面，卡宽上限为 `256px`，图像区与卡片等宽等高。等比显示完整画面，状态、进度和快捷操作置于封面下方。卡片的状态图标按图形边界与文字垂直居中。保留横向排序。
- 全部游戏页的背景与主题色边框共用卡片预览状态，进入时预览当前游戏，悬停后保留最后一张。实际游戏选择仍由点击触发。
- 全部游戏页从 `batch_proxy` 批量读取 `get_game_image_rsp.bg` 与 `cover`，按 `appcode` 与卡片关联，加载失败回退包内背景及当前语言封面。卡片悬停 `200ms` 后匿名预取主页的六项内容，并预热背景、首张轮播和静态热点。悬停不得切换主页或发起看板、问卷请求。
- `IContentService.Updates` 携带游戏、语言和内容。主页首载使用七天缓存，前台每五分钟、窗口重新激活及网络恢复时再验证，同一上下文至少间隔 `30s`。只有成功解析的批次可以写入缓存。旧语言、旧游戏及较早的媒体结果不得覆盖当前页面。
- 主页和全部游戏页按当前发行方和界面语言请求远程素材。接口缺少所选语言的内容时，只使用包内可用素材。下载安装、更新和预下载走独立的版本和清单接口，不依赖主页语言或素材。
- 主页空白区双击、顶栏按钮和设置使用同一沉浸过渡。按 Web 0.2.15 的 `300ms` 过渡隐藏资讯、热点和媒体栏，关闭数据面板，保留主按钮和左栏。切换游戏或页面后恢复沉浸设置值，右键只关闭面板。控件交互与空白区手势分开。
- 右栏问卷只在登录且 `survey_url` 有效时查询，成功收到较新 `updateTime` 就按游戏保存，打开时清除本次红点并沿用活动页登录态换码。左栏运行状态复用官方图标与圆环，预约开放提示依据 `BookedDownloadableMark`。官方证据和验证见 `Temp/findings/R34-content-interactions.md`。
- BIOS 微代码提醒只在受影响设备的终末地主页显示。按 Windows 处理器名称匹配 Intel 第 13/14 代规则，并检查远程开关及 `0x12B` 阈值。
  首次自动展开，之后可从铃铛重开。打开时隐藏铃铛悬停提示，点其他控件时同一次点击会收起弹层并执行原操作。

UI 改动按第 0 节执行。旧版 `Temp/render/site/` 与 `Temp/web-pretty/` 用于查实现线索，涉及 1.6.0 看板时优先使用该版本的 Web 副本。

## 5. 工程硬约束

- 目标平台只有 Windows x64，目标框架为 `net11.0`，C# 使用目标框架的默认版本。当前仓库未固定 SDK 版本。
- 新写和修改代码时持续优先采用当前 .NET/C# 提供的合适特性，已有逻辑遇到改善类型约束、取消语义、分配或可读性的机会时也一并迁移。有限状态和异构结果优先考虑 `closed`/`union`，嵌套循环需要跨层跳转时考虑标签循环，属性和集合优先考虑 `field`、集合表达式及适用的 BCL API。每次按代码场景取舍并验证 Native AOT。
- `Directory.Build.props` 开启 AOT、裁剪和单文件分析，项目自身的 `IL2xxx`/`IL3xxx` 诊断在普通构建中视为错误。
- JSON 必须使用 `JsonSerializerContext` 源生成元数据，不能依赖反射序列化。
- CLI 的成功结果用 C# 15 `union` 穷尽分支，每个分支继续按具体结果类型走源生成 JSON。个人中心的 `closed` 状态由成功分支携带角色数据。
- XAML 使用编译绑定。新增绑定时设置正确的 `x:DataType`，避免运行时反射路径。
- DI 中服务按需使用泛型 `AddSingleton<T>()`（AOT 下由源生成器生成构造代码）或显式工厂；ViewModel 统一注册到 `AddViewModels`，不再各自持有静态 `Resolve<T>()`。
- Win32 API 优先使用 CsWin32。GUI 和 SDK 的 `NativeMethods.json` 都使用 `"useSafeHandles": false`。
  调用者持有生成的句柄并在 `finally` 或 `Dispose` 中用对应的 Win32 API 释放。文件读取使用 BCL 流，原生 COM 保持可 Native AOT 的源生成绑定。
- 响应式代码使用 lean `ReactiveUI.Avalonia` 与 `ReactiveUI.Primitives`。不得重新引入 `System.Reactive`、
  `ReactiveUI.Avalonia.Reactive` 或其他 `.Reactive` 兼容包，也不得在同一管线混用两套类型。
- 修改响应式代码前先阅读当前 `ReactiveUI.Primitives` NuGet 包根目录的 `Skill.md`；包内
  `.agents/skills/reactiveui-primitives/SKILL.md` 是同一份规范。迁移边界统一使用 `RxVoid`、`ISequencer`、
  `Signal<T>`、`StateSignal<T>`、`ReplaySignal<T>` 与 `MultipleDisposable` 等 lean API。
- Avalonia UI 通知使用 `AvaloniaScheduler.Instance`，后台工作使用 Primitives 的 sequencer；`HyperSDK`
  只能引用不含 Avalonia 的 `ReactiveUI.Primitives`。完成相关改动后检查传递依赖中不得出现
  `System.Reactive`。
- 新增代码注释使用中文；注释应解释约束或原因，不重复代码字面含义。
- 新增用户可见文本应进入 `HyperSDK/Resources/i18n/` 的 JSON，远程内容原文除外。运行时按字符串键读取这些嵌入资源。
  日常修改直接维护仓库内的 JSON，`Temp/` 中的提取脚本仅用于追溯官方文案来源。
- 手工修改前先查看工作树。不得重置、覆盖或顺手格式化用户的无关改动。
- 官方启动器安装目录和游戏目录默认按只读证据源处理。除非任务明确要求安装、移动、修复或删除，否则不要写入。

## 6. 已接通能力与验证边界

### 已接通

- 三款游戏的已安装探测和游戏启动。
- 生产公告、轮播图、游戏图标、静态/动态背景、热点和媒体侧栏。
- 接口响应与实际显示媒体的分层磁盘缓存、容量淘汰和网络失败回退。
- 主按钮状态编排、下载/安装/校验/修复服务链。
- 官方 v2 游戏更新：`pre_patch.patches[]` 是预下载计划，`patch.patches[]` 是正式更新计划。官方解析器仅在缺少
  `patches` 字段时用 `patch.url`、`patch.md5` 和 `patch.package_size` 构造正式单包计划。两种计划都读取
  `patch.json` 和加密 `verify_files`，按正式响应的 `cd_key` 用 .NET 11 `ZipArchiveEntry.OpenAsync(password)`
  解压 AES。GUI 的 Native AOT 发布版统一通过 `hdiff.lib` 应用有压缩和无压缩的单文件 HDiff 差分。
  原生库包含 zlib/pzlib、bzip2、LZMA/LZMA2、Zstandard 和 LZ4 解码器。普通 Debug 运行和 CLI 使用托管实现。
  补丁输出至 `decompress/patch_tmp`。归档校验、解压、安装和复制后文件检查各发一次进度阶段。
  复制后按当次 `verify_files` 的 `move`/`patch` 子集查 MD5，缺失或不符的文件才从 CDN 补下载。
  归档路径和 `delete_files.txt` 都必须经过 `PathSafety`。终末地 `1.6.4 -> 1.7.2` 已验证 13 个真实差分、
  18 个最终文件和中断后复用 `patch_tmp`。实测在隔离目录完成。
- 明日方舟 `76.0.0 -> 77.0.0` 的生产 `pre_patch` 四卷已实测下载、校验和复用；`75.0.0 -> 76.0.0` 响应中的 AES
  `patch.patches[]` 已实测下载、解压和 patch/verify 元数据解析；因没有
  75.0.0 基础安装，也未执行最终文件替换。明日方舟正式包包含
  大量 `diffType=2`，不能用终末地的小样本结果替代验证。
- 终末地 `1.4.4 -> 1.5.3` 的生产 `pre_patch` 已在 2026-09-01 实测可发现；主页在主按钮左侧显示官方同布局的
  `60px` 圆形预下载按钮。预下载只缓存并校验加密分卷，不要求或推测 `cd_key`，不执行解压、HDiff 和替换；注册表
  发现安装版本后会强制刷新一次内容，避免启动早期的空版本响应缓存隐藏按钮，用户点击时还会刷新短时效签名 URL。
- 预下载完成状态按 `pre_patch` 检查 `preload` 中分卷的名称与长度。成品由下载引擎完成校验后发布。
  正式更新先在 `download` 和 `preload` 接管当次正式响应能识别的卷。完整时只取更新元数据并解密应用；缺失或损坏时
  只取正式响应列出的对应卷。成功后清理当前渠道的 `download`、`decompress` 和 `preload`。
- `get_latest_game` 使用实际安装或下载目标盘的 `disk_type`。SSD 为 `0`，其余为 `1`。国服终末地 `1.6.4 → 1.7.2`
  实测分别返回 7 卷和 10 卷，官方目录的 7 卷与 SSD 版本全部通过长度及 MD5 校验。
- GUI 的整包安装、正式分卷和预下载直接使用官方 SDK 的 `download_sdk_config` 与
  `<源版本>-<目标版本>_file/<文件名>_<task_id/1000>_<file_id>`，全新安装源版本为 `0.0.0`。
  接手续传时保留任务 ID 和已有文件路径，使用当前响应的签名 URL 和校验信息。完成时校验归档，按阶段发布 `.tmp`。
  官方 SDK `2.6.3.1` 已与 GUI 使用的安装器在隔离目录双向续传。真实两窗口交接和多 GB 游戏下载仍待实测。
  证据见 `Temp/scratch/official-staging-160/README.md`。
- 安装版本取自官方 `config.ini`，已安装清单使用根目录 `game_files`。正式更新使用
  `launcher_tmp/<UUID>/update_state.data` 记录目标版本和当前阶段，由官方 XXTEA + Base64 格式读写。
  应用中断保留该标记和解压输出供续作。安装目录互斥由命名管道提供，游戏目录没有项目私有状态或事务文件。
  通用文件传输缺少官方任务身份时使用系统临时目录。清理下载缓存会收掉本游戏的暂停或排队任务并清理暂存。
- 主按钮对照官方 Web 0.2.15：胶囊始终为主题色（悬停/按下变色），只有游戏中、已预约、服务停止、不可用显示禁用灰；
  进度只体现在 26px 图标外圈进度环（`ActionProgressRing`），按钮内不填充、不显示百分比。下载中箭头循环下潜，悬停换暂停图标；
  暂停/排队/异常悬停换下载箭头。主游戏显示下载进度时隐藏预下载按钮；预下载 tooltip 只在 下载/继续/已完成 悬停显示，
  异常态常驻显示。
- 主按钮处于 `UpdateGame` 时先调用 `IGameActionService.EstimateUpdateAsync`，非空才弹官方更新确认框（`ConfirmRequest` +
  `UpdateConfirmDetail`）。估算与安装器预检共用 `GameInstaller.OfficialPayloadBytes`/`DiskSpace.Plan`；确认框按
  分卷名称和大小估算是否已有完整预下载包，实际更新时校验 MD5。估算失败返回 null，不得挡住更新。
  通用文案依据官方 1.6.0 `GlobalTranslator`（`update.confirm.*`，`i18n_build.py` 的 `gt160:` 来源）。
  终末地能识别为机械盘、且正式补丁大小已知时，显示按实际计划计算的大小和 SSD 建议。生产 HDD 计划仍含差分操作。
  盘型未知仍请求 `disk_type=1`，但不显示机械盘提示。对照见 `Temp/findings/R40-update-confirmation.md`。
- `GamePrimaryActionFlow` 为主页和全部游戏页共用安装及更新确认。首次安装弹窗使用 `gamepath.*` 文案，目录由系统选择器返回，
  按新目标重新估算空间，校验官方的 160 字节路径限制。默认目录名取 `KnownGames.DefaultInstallFolderName`。
  快捷方式以游戏显示名和各自的 ICO 创建，通过 `--game=<ProductName> --reason=4` 打开启动器，有同名外部快捷方式时保留两个入口。
- 终末地启动前安装卷可用空间低于 512 MiB 时，提示「前往清理」或「稍后」，清理入口打开该卷。驱动提醒优先处理通用规则，
  缺省静默期为 7 天，升级操作打开对应厂商页面。NVIDIA 特殊版本在适用的 Vulkan 条件下提示，选 DirectX 11 后保存渲染模式并继续启动。
- 用户点击预下载后，服务端确认计划结束时提示「预下载任务已失效」并收起入口。查询失败保留重试入口。
  卸载按确认时的安装身份及各任务状态执行。文件占用导致删除失败时保留安装登记及清单，可解除占用后重试。
- 游戏主菜单包含设置、快捷方式、完整性检查、清理下载缓存。清缓存在主下载暂停、排队或异常，或预下载暂停或异常时可用。
  执行后直接提示结果并重新计算主按钮和预下载状态。目录卡片使用已知更新判定，快捷操作在分派前刷新目标游戏，预下载卡片操作对应预下载任务。
  暂停文案使用 `download.download_paused`，悬停使用 `mainBtn.hover.download_paused`。
- 进度文本规则在 `ProgressDisplay`：字节按 1024 进位、单位止于 GB、`toFixed(1)` 后去掉多余的 0、与系统区域无关；解压隐藏
  已处理量，复制按文件数计数；同一阶段内收到 0/0 进度时保留上一次有效值。浮窗进度条为官方斜纹轨道（`HatchedProgressBar`）。
- 主按钮和预下载按钮的活动进度使用官方 `320px` 悬浮下载卡，显示百分比、已处理量、速度和剩余时间；暂停、排队、
  错误态保留最后进度并把速度显示为 `0 MB/S`、剩余时间显示为 `--:--:--`。
- 国内支持密码、短信及 App 扫码登录，均通过 `/user/info/v1/basic` 初始化用户并写入 DPAPI 会话。扫码只在对应页签
  查询，手机确认后才兑换令牌。二维码过期可以刷新，切换页签或关闭对话框会取消旧轮询。
- 密码登录、短信发送及短信登录的极验 V3 挑战使用独立 WebView2 窗口。验证结果只返回触发挑战的原请求，续发一次，
  取消后终止该操作。GUI 和 CLI 的 `AccountService` 用 `FromKeyedServices` 注入禁用重定向的账号 HTTP 客户端。
- 通行证账号中心和已核对的国服充值路径使用服务端下发的 `x_session_code`。三秒超时、服务失败、会话退出或切换
  均回退到普通页面链接。顶栏充值入口使用当前游戏内容的 `payment_url`，页面切换后不复用旧游戏链接。
- MCP `open_top_up_center` 复用顶栏充值入口，只在当前游戏主页有可用的官方链接时打开浏览器，仅返回操作状态。
  主按钮的展开菜单只承载游戏操作和设置，充值入口由顶栏统一提供。
- 公告、轮播、静态及动态热点、媒体按钮和弹层条目保留各自的 `need_token`。只为已核对的官方 HTTPS 主机换码。
  对外部链接或无会话的请求回退普通打开。换码前丢弃旧凭据参数，跳转埋点只记录目标路径。
- 国服会话按官方 1.6.0 在启动恢复、窗口重新激活和登录后每 30 分钟调用 basic 接口。该接口确认 `status=3`
  后清除内存及本地会话并提示重新登录；在后台或托盘过期时，提示在窗口重新激活后显示。网络异常保留会话，
  迟到的过期响应只能清理发出请求时的会话。证据见 `Temp/findings/R26-account-session-expiry.md`。
- 国服 basic 状态 `8`、`9`、`10` 分别提示待删除、注销冷静期及封禁。受限账号的临时凭据只在本次恢复操作中使用，
  不进入持久会话。活动会话确认受限时退出，窗口激活后显示说明。状态 `9` 的撤销入口由用户主动打开。
- 全部游戏页、左侧游戏栏和游戏顺序持久化。
- 游戏可用性对照官方 1.6.0 原生批量响应。 `batch_get_latest_game_rsp.latest_games` 的键表示停服，空对象表示均未停服；`batch_get_launcher_action_rsp.games` 的 `launcher_action` 为 0 开放、1 预约、2 限制下载。缓存缺项时保留上次状态，预约按游戏保存在本地设置。已开始的任务保留进度，主按钮及预下载的新操作使用最新可用性。证据见 `Temp/findings/R31-game-availability-and-updates.md`。
- 正式更新检查使用活动安装的渠道、路径和版本。原请求的 `action=0` 确认无需更新，正值提示更新；空版本补查只补文件计划。网络或接口缺项保留同一路径、同一安装版本已知的判定。GUI 启动、激活及每 5 分钟刷新可用性和当前游戏，版本请求服从签名缓存时效；切换和安装变更仍触发对应的刷新。
- 安装探测优先使用当前 `config.ini` 的版本。更新中断时按官方标记和当前已安装版本确定待续作状态。官方启动器目录里的手动完整性检查使用已安装版本的生产清单，独立安装只复用版本匹配的本地清单。清单本身的 `game_files` 条目按服务端摘要验证。浮窗按文件数计进度，按实际读取字节计速度。用户确认一键修复后，仅从相同版本下载有差异的文件，并在提交前复核安装身份。证据见 `Temp/scratch/current-integrity-160/README.md`。
- GUI 在 `DownloadHost` 启用跨游戏任务调度。新的手动任务可让正在传输的不同游戏让位，校验、解压、提交阶段继续持有任务。自动接续项按后台队列处理，不得触发反向抢占；每游戏保留上次进度。排队对象绑定安装目录和源版本，启动前复核可用性与目标。
- 主按钮清缓存只清活动游戏的安装暂存。设置页清理覆盖所有受管安装。逐文件预取、预下载、正式安装和缓存清理共用安装目录互斥。主动清缓存时清理官方更新标记和对应暂存。替换下载签名时只有权威长度和 MD5 都命中才跨 URL 续传，并强制校验结果。
- GUI 启动时恢复进程记录和扫描安装目录，激活及定时扫描补充外部启动的进程。更新、校验、修复和卸载入口使用运行中检查。当前确认后的关闭操作通过窗口消息请求游戏退出，等待超时会保留运行中状态。官方调用链和边界见 `Temp/findings/R32-background-download-and-process.md`。
- 设置、消息、个人中心、角色看板及多种操作对话框；个人中心按当前游戏查询默认角色，不展示账号资料；下载并发、限速、沉浸模式、动态效果、动态壁纸、开机启动和关闭到托盘均已有实际消费者。
- 个人中心仅在角色请求成功且结果为空时显示无角色。请求失败提供重试，任一接口已提供可用角色时仍显示角色。看板与角色列表通过查询参数提交凭据，SDK 异常和日志只保留安全诊断字段。
- 发行方位于启动器设置，控制主页、全部游戏页素材请求、账号及游戏设置里的可选渠道。Hypergryph 使用国服官方 `1/1` 和哔哩哔哩 `2/2`，GRYPHLINE 接通终末地国际服官方 `6/6`。启动、下载和更新以实际安装渠道为准，必须确认渠道切换才换安装。终末地两边的官方 appcode 在本地归为同一游戏，出网时按发行方映射。已有独立安装时确认后切换启动路径，同目录跨发行方转换以当前发行版最新清单为源基线，复用共有文件并替换差异。证据和验证见 `Temp/findings/R35-gryphline-regions.md`。
- 国服与 GRYPHLINE 各持有独立账号客户端和 DPAPI 会话文件。国服继续使用 `session.bin`，国际服使用 `session.gryphline.bin` 并接入邮箱密码。切回时恢复对应会话，过期处理只清理对应文件。国际服内容使用自己的会话，国服浏览器短时码不会发送给国际服页面。
- 终末地专属渲染模式，以及三款游戏通用的自定义启动命令行。
- 每个游戏独立保存 DLL 注入配置；启动时可按顺序使用 `RemoteThread` 或 `ThreadContext` 加载绝对 `.dll` 路径。两种方式均由 CsWin32 生成 Windows API，ThreadContext 的 x64 远程调用桩使用 Iced 生成；注入失败时不登记运行进程并终止刚创建的进程。已在管理员启动器下对明日方舟 `EndfieldToolkit.Runtime.dll` 分别完成两种方式的真实注入测试；其他游戏、其他用户 DLL、反向权限场景仍未完整验证。

### 仍需谨慎声明

- 扫码申请和未扫描状态已用国服生产接口验证。极验桥接、扫码状态和浏览器换码已做隔离验证，真实账号授权完成后
  的生产登录及浏览器接收短时码仍待验证。WebView2 宿主已用普通用户权限的 Native AOT 隔离程序验证，管理员模式
  待实测。账号限制状态及撤销页面使用合成响应验证。账号协议更新与启动器协议更新仍属于独立待办。
- 国际服邮箱密码和双边会话恢复、过期隔离已用合成响应验证。真实国际服账号授权、第三方登录，以及终末地正式安装目录的跨发行方转换和启动仍待验证。双向转换已用隔离安装验证，生产国服清单已实测生成转换预览。
- 大文件安装、跨版本更新、修复、断点续传和异常恢复缺少系统化端到端测试。
- 官方 v2 更新已有真实终末地文件的隔离 patch 和续作验证。完整多 GB 更新、真实官方窗口阶段交接、
  暂停恢复、权限和磁盘不足仍待端到端验证。托管补丁器支持 `HDIFFSF20` 的无压缩和 zlib。官方更新仍通过
  `patch.json` 提供的单文件路径应用补丁，未能应用的目标进入完整文件下载。原生 HDiffPatch 的样本与静态链接评估见
  `Temp/findings/R19-hdiff-native-vs-managed.md`。
- 当前终末地生产预下载元数据和 UI 已实测，小型隔离分卷下载、MD5 校验及“不解压”有自动测试；真实约 `8.6 GB`
  分卷未下载，正式期获得 `cd_key` 后的缓存复用仍未端到端验证，见 `Temp/findings/R21-live-predownload.md`。
- 终末地正式 `patch.url` 已用 Range 确认是普通 ZIP，且 CDN 实际长度可与 `patch.package_size` 不同；约 48 GB 的
  普通包尚未完整下载或安装。当前无缓存正式更新使用小型隔离普通 ZIP 做自动测试。
- `1.2.4` 和 `1.3.3` 的生产响应都以各自专用 patch 直接升级到 `1.4.4`，分卷计划不同；解析与源/目标版本门禁已有
  自动测试，真实多 GB 跨版本安装仍未执行，见 `Temp/findings/R22-cross-version-update.md`。
- 启动器自更新未实现；关于页不得在没有实际检查时声称“已是最新版本”。
- 显卡提示、BIOS 提醒、预下载失效及卸载反馈已通过隔离实窗和探针验证。受影响实体设备的适配器选择、真实游戏启动，以及大文件安装与双启动器交接仍需对应实机条件。
- 渠道配置、差异规划和本地 `config.ini` 识别已有单元测试；明日方舟授权安装目录已实测官服到哔哩哔哩服的大文件切换，反向切换、其他游戏、权限、回滚和渠道登录仍未端到端验证。只有目标清单成功获取后才允许删除，无法获取目标清单时禁止切换。
- 运行时清单使用 `asInvoker`，游戏通过普通进程创建继承当前用户权限。Inno 使用 `PrivilegesRequired=lowest` 按用户安装。首次安装对目标或最近的已存在父目录请求写入访问权来校验权限。

### 游戏设置约束

- 游戏设置在共享弹窗内使用左侧页签。终末地在游戏管理页配置 DirectX 11/Vulkan，在高级设置页开启异常排查模式，在游戏日志页打开当前安装的 `Endfield_Data/Persistent/Logs`。渲染模式和排查能力由 `HyperSDK/Games/KnownGames.cs` 定义。排查模式按游戏持久化，启动时添加 `-BeyondGameDeepProfiler`，十次成功启动后关闭。
- 游戏设置与安装确认共享 `DialogFrame` 的底色、边框、圆角及阴影。左侧导航类型使用紧凑标题，内容仅在右侧各页滚动。完整性检查和创建桌面快捷方式由主按钮菜单提供入口。
- 游戏设置弹窗拦截外侧点击，关闭按钮和 Escape 可退出。路径文字与修改操作共用悬停和点击范围，路径被截断时显示完整路径提示。渲染模式按整行高亮，启动命令行在悬停或编辑时只描整组字段的边框。
- `GameSettings.LaunchArguments` 对三款游戏都有效，实际启动时从当前设置读取。桌面快捷方式按官方 1.6.0 通过启动器定位游戏页，用户点击主按钮后才读取启动参数、渲染模式和注入设置。
- `GameSettings.AutoUpdate` 暂无生产消费者，字段仅用于设置兼容；在完整更新策略落地前不要重新暴露无效开关。

### 启动器设置约束

- 「启动器设置」与「关于」是同一模态弹窗的两页，各页只滚动右侧内容，外部点击被拦截，关闭按钮和 Escape 可退出。关于页提供已实现的版本、协议、设备信息、复制、本地日志和许可证入口。
- MCP 设置的「查看工具」从 GUI 监听器共用的注册入口读取工具名称，说明使用 `settings.mcp.tool.<工具名>` 界面资源，协议说明独立。服务关闭时也可查看，关闭清单后回到原设置位置。
- 退出启动器时，MCP 监听器及会话在线程池清理。退出路径最多等待 MCP 清理 5 秒，避免同步等待阻塞 Avalonia 调度器上的续作。
- MCP `list_games` 返回 `product_name` 与规范 `app_code`。`get_game_status` 支持可选 `refresh: true` 刷新远端更新与预下载状态。使用 `set_launcher_settings` 的 `dynamic_wallpaper` 字段更新壁纸偏好。通用游戏操作（含 `resume_game_download`、`uninstall_game`）、`GameMcpToolset`、`McpContentSnapshot` 及通用设置补丁在 `HyperSDK.Mcp/`，GUI 的 `dev_mode` 与 DLL 注入配置及双模式门禁留在 `GuiMcpSettingsTools`。
- MCP `get_game_versions` 用现有版本解析器获取当前发行方和活动安装（或未安装时的当前发行方）的官方响应。`search_game_files` 在已解密的正式 `game_files` 清单中按文件名、后缀或路径片段搜索并给出下一步提示。`get_game_file_download` 支持精确相对路径以及唯一的文件名/路径后缀直接定位并按 SDK 规则拼接直链，同名不唯一返回 `ambiguous_file` 候选路径，缺失返回 `file_not_found` 与相近建议。只返回正式补丁响应已下发的归档密码。
- MCP `get_game_home_content` 与 `list_announcements` 按当前发行方和界面语言查询主页媒体和公告。均可指定可选 `app_code`，通过共享 `McpContentSnapshot` 预取其他游戏，不切换界面选择。静态和动态版本热点独立返回，空层保持缺失。链接只提供服务端下发的公开地址及登录态提示。
- MCP `verify_game_integrity` 复用游戏菜单的一键修复确认、安装身份校验与进度。`create_game_desktop_shortcut` 复用菜单的快捷方式规则与结果提示。
- MCP `pre_download_game` 复用 GUI 协议确认与 SDK 预下载调度，`pause_game_pre_download` 按游戏暂停并保留暂存数据。
  `launch_game` 在预下载进行时仍按游戏主按钮状态判断是否可启动。正式更新通过 `update_game` 应用匹配的官方暂存分卷。
- MCP `set_game_order` 使用 `list_games` 的完整游戏 ID 列表，通过拖动排序所用的设置入口持久化，左栏和全部游戏页响应同一份设置通知。
- 默认游戏下载根目录统一由 `InstallLocations.DefaultParentRoot` 定义，为 `AppContext.BaseDirectory/games`。设置页显示、游戏下载、预下载、校验与缓存扫描不得各自定义其他回退目录。
- `DownloadHost.BindSettings` 把 `MaxParallelDownloads` 与 `DownloadSpeedLimit` 接入所有真实下载器共享的总预算；两项设置都会实时约束运行中和后续创建的传输。
- 「下载」分组包含同时下载数和下载限速。同时下载数使用中性色滑块。下载限速在回车或失焦时以 `100–20480 KB/s` 的整数提交，默认 `4096 KB/s`。不限速以 `DownloadSpeedLimit = 0` 停用限速，通过 `LastDownloadSpeedLimit` 记住上次的数值，已有正限速在用户提交新值前原样保留。
- `ReduceMotion` 与 `DynamicWallpaper` 相互独立。减少动态效果可取消背景和轮播过渡，但不得借此隐藏或停止视频背景。
- `launcher.audit_mode` 默认关闭，可在「启动器设置」页底部切换。开启时显示发行方选择和已安装游戏的渠道切换。
- `launcher.dev_mode` 默认不写入 `settings.json`，完全退出启动器后手动加入 `"dev_mode": true` 并重启。只有 `dev_mode` 与 `audit_mode` 同时为 `true` 时才显示 DLL 注入等开发设置。
- 根 `MainViewModel` 必须在应用生命周期中激活，否则沉浸模式和内容订阅不会响应设置变化。
- 开机启动使用 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，默认不得注册；设置或注册表写入失败时必须回滚两侧状态并提示。启动时以持久设置为准清理残留项，已启用时同步刷新移动后的可执行文件路径。
- GUI 启动参数由 `LauncherArguments` 使用 `System.CommandLine` 解析。`--game` 和深链接 `open?ta=...` 只选择已支持的游戏；第二实例只向主实例转交规范 appcode。空目标或未知目标只唤醒窗口。`--register-links` 显式注册项目自己的 `hyperlauncher` URI 协议。官方依据见 `Temp/findings/R33-launcher-activation.md`。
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

`HyperLauncher/Controls/Games/GameRail.axaml.cs` 中的 `ReorderGesture` 同时服务全部游戏页的横向排序和左侧栏的纵向排序。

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
