# HyperLauncher 当前架构设计

本文描述 `2026-09-05` 代码中的实际结构。项目是一个只面向 Windows x64 的 .NET 11 Preview/Avalonia 启动器，运行时同时承担三个游戏的安装探测、内容展示、账号会话、下载更新、完整性校验、预下载、渠道切换和按游戏配置的 DLL 注入。

## 1. 启动与组合根

### 1.1 进程启动顺序

入口是 `HyperLauncher/Program.cs`。它负责 FFmpeg 原生库初始化、单实例门禁和 Avalonia 桌面生命周期。Avalonia 建立应用后进入 `App.OnFrameworkInitializationCompleted`，调用顺序如下：

1. `AppHost.Build` 创建唯一的 `IServiceProvider`。
2. `ISettingsService.LoadAsync` 读取启动器设置；设置加载完成后才创建主窗口，避免窗口先显示错误的默认值。
3. `ReconcileRunAtLoginRegistration` 以持久设置为准同步 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`。
4. 创建 `MainWindow`，激活根 `MainViewModel`，初始化托盘生命周期。
5. 并行触发账号恢复、游戏注册表刷新、游戏目录刷新和预下载状态刷新。它们不互相等待，首帧不会被网络请求阻塞。

窗口关闭时反向释放托盘、根 ViewModel 激活句柄和 `AppHost` 服务容器。普通窗口关闭可能被托盘服务拦截，系统关机或显式退出不会被拦截。

### 1.2 DI 注册原则

`Composition/AppHost.cs` 是组合根，`AddServices` 和 `AddViewModels` 分开。普通构造函数使用 `AddSingleton<TService, TImplementation>()`；只有需要配置参数、共享同一具体实例或进行初始化副作用的对象才使用工厂注册，例如：

- `SettingsService` 需要 `BootstrapContext` 和首次导入开关。
- `DownloadHost` 创建共享 HTTP 与传输预算，并立即绑定设置流。
- `GameCatalogService` 既作为 `IGameCatalogService`，又作为 `IGameStateSink` 被多个服务共享。
- `GameActionService` 和 `PreDownloadService` 需要先注册具体类型，再把同一实例暴露为接口。

这样做的目的不是隐藏构造函数，而是明确实例所有权。AOT 构建可以审计所有服务的构造路径，业务层也不会偷偷依赖 Avalonia 的服务定位器。设计器若需要实例，才走 `GetForDesign` 的一次性组合路径；运行时视图不自行创建业务服务。

## 2. 项目分层

```text
HyperLauncher.slnx
├─ HyperLauncher   Avalonia 视图、控件、ViewModel、组合根和桌面服务
├─ HyperSDK        不引用 Avalonia 的业务服务、领域模型和安装/下载实现
└─ HyperSDK.Tests  纯逻辑、协议解析和隔离安装事务测试
```

`HyperSDK/Abstractions` 是 UI 与业务层之间的合同。HTTP、文件、注册表、DPAPI、游戏进程、清单和安装日志都在 HyperSDK 内部实现；UI 只消费接口上的快照、`IObservable<T>` 和异步命令。

HyperSDK 的关键子域如下：

| 子域 | 责任 |
| --- | --- |
| `Api`、`Content` | 官方接口、响应缓存、主页内容、签名 URL、游戏清单和媒体文件缓存 |
| `Games` | 已安装探测、`config.ini` 渠道识别、游戏启动参数和运行中游戏记录 |
| `Download` | 分块/续传、并发和限速总预算、进度、传输错误转换 |
| `Install` | 清单规划、正式更新、HDIFF 托管补丁、完整文件回退、事务日志和回滚 |
| `Orchestration` | 主按钮、预下载、完整性检查、渠道切换和游戏目录状态编排 |
| `Session`、`Storage` | 账号流程、DPAPI 会话、设置 JSON、防抖写入和原子替换 |
| `Selection` | 当前游戏和游戏顺序持久化 |

## 3. 状态与生命周期

### 3.1 ReactiveUI.Primitives

项目使用 lean `ReactiveUI.Primitives`，不引入 `System.Reactive`。常用映射是：

| 传统 Rx 概念 | 当前类型 |
| --- | --- |
| `Unit` | `RxVoid` |
| `Subject<T>` | `Signal<T>` |
| `BehaviorSubject<T>` | `StateSignal<T>` |
| `CompositeDisposable` | `MultipleDisposable` |
| `IScheduler` | `ISequencer`；Avalonia UI 更新使用 `AvaloniaScheduler.Instance` |

服务用 `StateSignal` 保存当前快照，用普通 `Signal` 发布事件，用 `ThrottledPublisher<T>` 限制高频下载进度。所有长任务都接收 `CancellationToken`，服务内部把“用户暂停/取消”和“请求超时”区分开，避免内部超时被错误显示为用户取消。

### 3.2 ViewModel 激活

`ViewModelBase` 实现 `IActivatableViewModel`。视图附着到视觉树时调用 `Activator.Activate()`，脱离时释放激活句柄；通过 `DisposeWith(disposables)` 加入的订阅会随页面停用自动清理。这样主页切换后，旧游戏的内容请求、媒体监听和按钮状态不会继续更新新页面。

`MainViewModel` 是窗口状态入口；`GameHomeViewModel` 负责当前游戏的内容和媒体；`GameRailViewModel` 与 `AllGamesViewModel` 共享 `GameListViewModel` 的游戏集合和排序规则；`PrimaryActionViewModel` 把主操作、预下载和渠道进度转换成 UI 快照；对话框 ViewModel 继承 `DialogViewModelBase`，由 `DialogHost` 创建和激活。

### 3.3 主页异步切换

游戏选择变化时，`GameHomeViewModel` 先递增请求代次，发布 `PresentationChanging`，立即清空旧的媒体链接并提交目标游戏身份，然后并行读取网络内容。每个异步加载完成后都会再次检查代次和取消令牌；`Switch()` 只保留最新选择。内容服务的后台刷新必须携带 `AppCode`，主页不会用可变的当前游戏变量去配对无身份的旧事件。

## 4. 主题系统

### 4.1 资源层次

`App.axaml` 合并以下资源字典：

1. `Palette.axaml`：颜色和画刷，包括表面、文字、边框、状态色以及三款游戏各自的强调色。
2. `Typography.axaml`：字号、字重和文本主题。
3. `Animations.axaml`、`Geometry.axaml`：统一动画时长、缓动、圆角、间距、控件尺寸。
4. `Icons.axaml`、`MediaIcons.axaml`、`Assets.axaml`：路径几何、`DrawingImage` 和应用位图资源。

控件不要写死游戏颜色，而是引用稳定的 `HlAccentBrush`、`HlAccentHoverBrush`、`HlAccentPressedBrush` 等动态资源。`DialogHost` 监听当前游戏选择，把 `HlAccentArknights*`、`HlAccentEndfield*` 或 `HlAccentPopucom*` 复制到**对话框覆盖层**自己的稳定键中，因此弹窗内部无需判断游戏类型。主页主按钮和公告面板通过 `GameTheme` 伪类选择对应的 `HlAccent{Theme}Brush`，角色看板则以资源键和转换器取得同一组画刷。三种路径都复用同一调色板，只是作用域不同。

### 4.2 `ControlTheme` 的实现原理

Avalonia 默认 Fluent `Button` 模板包含自己的 `ContentPresenter`、覆盖层和禁用态。若只在普通 `Style` 中设置 `Background`，模板内部的覆盖层仍可能在悬停时叠加灰色或透明度，导致按钮视觉偏离设计稿。需要完全控制形状的控件应定义独立 `ControlTheme`：

```xml
<ControlTheme x:Key="PreDownloadButtonTheme" TargetType="Button">
  <Setter Property="Background" Value="{DynamicResource HlAccentBrush}" />
  <Setter Property="Template">
    <ControlTemplate TargetType="Button">
      <Border Background="{TemplateBinding Background}"
              CornerRadius="{TemplateBinding CornerRadius}">
        <ContentPresenter Content="{TemplateBinding Content}"
                          Foreground="{TemplateBinding Foreground}" />
      </Border>
    </ControlTemplate>
  </Setter>
  <Style Selector="^:pointerover:not(:disabled)">
    <Setter Property="Background" Value="{DynamicResource HlAccentHoverBrush}" />
  </Style>
</ControlTheme>
```

预下载按钮就是这个模式：模板只包含圆形 `Border` 和内容呈现器，悬停/按下状态直接替换背景，不再让 Fluent 覆盖层参与。官方下载图标的云轮廓、箭头、暂停、排队、校验环和完成勾也分别作为独立图层；不能把多个闭合路径拼成一个 `F1` 偶奇填充几何，否则云内部会被错误挖空。

### 4.3 绑定和 AOT

所有主要 XAML 设置 `x:CompileBindings="True"` 并在根面板声明正确的 `x:DataType`。这让绑定路径在编译期检查，也避免运行时反射。动态资源使用 `DynamicResource`，尺寸和静态图形使用 `StaticResource`；运行时换色依赖前者，避免重新创建视图。

## 5. 主页渲染

### 5.1 窗口与页面布局

`MainWindow` 是固定 `1312 x 754`、不可调整大小、无系统标题栏的透明窗口。外层 `Margin=16` 留出阴影，内部网格为 `88,8,*`：左侧游戏栏、透明细缝、右侧独立页面表面。主页底层顺序是静态背景、FFmpeg 视频、上下遮罩、公告/轮播、看板、热点和媒体栏。

`MainWindow.OnPointerPressed` 只在非按钮区域调用 `BeginMoveDrag`，因此拖动窗口不会吞掉游戏卡片、菜单或对话框按钮点击。

### 5.2 背景和视频

静态背景由 `BackgroundArt` 绘制。游戏切换时旧图保留到目标图准备好，再做 `400ms ease-in-out` 交叉淡化。动态背景由 `FfmpegVideoSurface` 解码：旧视频先 `300ms` 淡出并停止解码，新视频收到首帧后 `800ms` 淡入。已缓存视频在循环边界切换，不能在播放中途替换，否则会跳回开头。

FFmpeg 解码线程只负责读取和转换帧，控件使用双缓冲和 UI 线程失效通知；视频源可来自文件、远程缓存或会话内内存数据。清理磁盘媒体缓存不会破坏当前已打开的视频，失败时会回退远程源并让缓存代次失效。

### 5.3 主页底部操作

`PrimaryActionButton` 是宽型主按钮，显示开始游戏、更新、校验、修复、暂停、恢复、取消或渠道切换阶段。预下载按钮是旁边的独立圆形按钮：

- `PrimaryActionViewModel` 将业务状态转换为 `PreDownloadButtonPresentation`，同一个不可变快照包含状态、提示、可访问名称和下载浮窗数据。
- `GameHomeView.axaml` 只绑定快照属性，负责图标图层、动画、主题类和按钮模板。预下载按钮的 `endfield`、`arknights`、
  `popucom` 普通类由 `PreDownloadButtonPresentation` 的主题属性驱动，ControlTheme 再选择对应的正常、悬停和按下画刷。
- `GameHomeView.axaml.cs` 仅监听指针和进度卡片事件，在悬停时打开对应 `Popup`；它不执行下载。

主页页脚、热点和媒体栏的入场动画从隐藏起点开始。视图在目标身份提交后下一渲染拍才设置最终值，避免内容加载速度影响动画是否出现；快速连续切换时用代次阻止旧回调覆盖新内容。

## 6. 弹层系统

### 6.1 对话框和确认框

`DialogHost` 常驻 `MainWindow` 最上层。收到 `IDialogService.Requests` 后：

1. 根据 `AppDialog` 枚举创建对应 ViewModel。
2. 根据 ViewModel 类型创建对应视图，并设置 `DataContext`。
3. 将根面板提升到 Avalonia `OverlayLayer`，使弹层覆盖整个窗口而不受页面裁剪。
4. 显示半透明遮罩，限制焦点到模态层，记录打开前焦点。
5. 以 `ScaleTransform` 和透明度播放入场；减少动态效果时直接显示最终状态。

确认框使用第二层遮罩和第二个内容宿主，可覆盖普通对话框但不会覆盖另一个确认框。Escape、允许轻触关闭和遮罩点击都会进入同一个 ViewModel 关闭协议。对话框关闭时先释放内容 View 的激活句柄，再恢复打开前焦点。

透明覆盖层中的 `ComboBox` 首次点击有时只取得焦点，`DialogHost` 在隧道路由中显式设置 `IsDropDownOpen=true`，因此设置弹窗下拉菜单保持单击打开语义。

### 6.2 下载进度浮窗

`DownloadProgressCard` 是主按钮和预下载按钮共用的只读控件。它显示标题、游戏名、百分比、已下载/总量、速度和预计剩余时间；数据来自 `DownloadCardModel`，并使用当前主题动态画刷。`Popup` 的 `PlacementTarget` 指向具体按钮，主按钮和预下载按钮各有独立的悬停标志，因此一个浮窗的关闭不会影响另一个。

浮窗不接收输入，避免覆盖按钮点击。视图收到进度变化时通过 `DispatcherPriority.Render` 刷新打开状态；任务结束后卡片变为隐藏快照，悬停的旧浮窗会立即关闭。

### 6.3 右侧媒体弹层与 Toast

媒体栏使用独立顶层弹层，不能只依赖主窗口 `PointerExited`，因为 `Popup` 是独立窗口。`ToastHost` 挂在 `DialogHost` 的常驻 overlay 根面板中，位于模态内容之后并用高 `ZIndex` 显示；它仍是非模态通知队列，不进入对话框焦点链，也不阻止用户继续操作。

## 7. 安装与下载

### 7.1 共享下载预算

`DownloadHost` 持有共享 HTTP 客户端和 `DownloadTransferBudget`。启动器设置中的最大并发数和速度上限会实时写入预算；所有游戏更新、完整文件修复、渠道切换和预下载都通过同一个宿主创建传输，不会每个服务各自突破限速。

下载引擎支持 Range 分块、断点续传、暂停、取消、重试和 MD5 校验。内部请求超时会转换为可重试的传输错误；只有明确的用户取消才保留取消语义。

### 7.2 官方正式更新

`LiveGameContentResolver` 解析官方 `get_latest` 响应，保留正式 `patch`、`pre_patch`、分卷、`patch.json`、`verify_files` 和完整文件 CDN 元数据。`GameInstaller.OfficialUpdate` 的流程是：

1. 校验源版本、目标版本和远程元数据。
2. 写入 pending 安装状态和事务日志。
3. 优先复用同一源/目标版本且逐卷校验通过的预下载分卷；正式期用 `cd_key` 解密。若未命中则下载 `patch.url` 的普通 ZIP，
   不把 `cd_key` 用于正式普通包。
4. 按归档来源分别使用 .NET 11 `ZipArchiveEntry.Open(password)` AES 解压或无密码 `ZipArchive` 解压，随后解析 patch/verify 清单。
5. 托管应用 `HDIFFSF20` 无压缩或 zlib 补丁；不支持的格式回退完整文件下载。
6. 复制完成后按加密 `verify_files` 的 `move`/`patch` 子集逐项校验；通过后才写入安装日志并原子提交位移和删除列表。
7. 中断或校验失败时按日志恢复；若无法完整回滚，保留 pending、日志和备份供下次重试。

### 7.3 预下载

预下载没有解压密码，因此 `PreDownloadService` 只下载并缓存加密分卷、写入源/目标版本身份标记和完成标记。正式更新接口公布 `cd_key` 后，安装器按照身份和文件大小确认缓存可以复用；版本不一致的暂存不会被误用。预下载按钮的 `None`、可下载、下载中、暂停、异常、校验、排队和完成状态由服务发布，ViewModel 再转换为主题图标和悬停行为。

### 7.4 渠道切换与完整性检查

渠道配置目前代码内置为官方服 `1/1` 和哔哩哔哩服 `2/2`。服务先读取安装目录加密 `config.ini` 识别当前渠道，再用当前/目标渠道的 API 文件清单比较 `Size/Md5`，不做全游戏本地 hash 扫描。只有目标清单成功获取后才允许删除多余文件；执行阶段仍通过 `GameInstaller` 下载、校验、事务化替换和删除。

完整性检查是独立操作，会逐项读取清单并把共享进度流显示到主按钮；结果报告在检查完成后才打开对话框。渠道切换规划阶段在线程池运行，避免大清单路径处理阻塞 UI。

## 8. 业务服务与数据安全

### 8.1 内容和媒体缓存

`ContentService` 负责接口响应缓存和主页内容流，`MediaFileCache` 只接受绝对 HTTP(S) URL，图片和视频分目录、分预算按 URL SHA-256 命名。下载使用同目录唯一临时文件并原子替换；过期内容先回退旧文件，再后台刷新。清理缓存会推进缓存代次并取消旧请求，旧请求不能在清理完成后重新提交。

### 8.2 账号和设置

密码登录、短信登录和会话恢复由 `AccountService`/`AccountApiClient` 完成；令牌由 `TokenStore` 使用 Windows DPAPI 保护，仓库和普通日志不记录密码、验证码、令牌或完整账号响应。真实安全验证挑战仍依赖服务端策略。

`SettingsService` 将启动器设置和游戏设置保存在本地 JSON。更新先在内存中发布，通过约 `500ms` 防抖和最长约 `2s` 延迟批量写盘，临时文件完成后原子替换；读取损坏时隔离原文件并回退默认值。修改游戏下载根目录、游戏目录或渠道设置只写设置文件和游戏配置，不会自动修改注册表；注册表唯一业务是可选的开机启动项。

### 8.3 游戏发现和启动

`GameRegistry` 合并内置三款游戏目录、官方启动器安装探测和运行状态。`GameConfigIni` 只承担识别已安装渠道；`GameProcessLauncher` 按 `KnownGames` 的能力构造启动参数。渲染模式能力只有终末地开启，但三款游戏都支持自定义 `LaunchArguments`。

启动器还可以在进程启动后执行用户配置的 DLL 注入。`GameSettings.Injection` 随游戏 appcode 保存在 `settings.json`，设置页只允许选择绝对 `.dll` 文件并去重，桌面快捷方式不复制这项行为。`WindowsGameInjectionService` 使用 CsWin32 生成的 `OpenProcess`、远程内存、线程和上下文 API：RemoteThread 将路径写入目标进程后调用 `LoadLibraryW`；ThreadContext 枚举目标线程，保存 `CONTEXT_FULL_AMD64`，把 Iced 生成的 x64 桩设置为新的 `RIP`，桩调用 `LoadLibraryExW` 并写回完成标志，随后暂停线程、恢复原始上下文并释放远程内存。两种方法均按配置顺序逐项执行，任一项失败都会返回索引和 Win32 错误码。`GameProcessLauncher` 只有在全部注入成功后才把进程加入运行记录，失败时终止刚创建的进程。实现只支持 Windows x64；权限不足、受保护进程和目标进程架构不匹配会被报告为启动失败。

## 9. 测试与剩余风险

当前单元测试覆盖：三款游戏启动能力、清单和更新响应解析、预下载身份/状态、下载显示、媒体缓存、设置边界、开机注册、注入配置以及小型隔离安装事务。常规基线是 Debug 构建、104 项测试和 Native AOT 发布均通过；AOT 仍可能报告现有 ReactiveUI 表达式重写器的 IL2046/IL3051 依赖警告。

仍需谨慎声明：完整多 GB 更新和预下载复用、跨版本更新、暂停恢复、权限/磁盘不足、真实渠道双向切换、账号安全挑战、UI 自动化和原生视频在不同 GPU/驱动上的表现没有形成系统化端到端测试。修改这些区域后，必须用隔离目录和实际 `1312 x 754` 窗口重新验证，不能仅凭编译通过宣布完成。
