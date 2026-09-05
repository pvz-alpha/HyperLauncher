# GameHomeViewModel

> 核对日期：2026-09-02。主页 ViewModel 只编排内容和子 ViewModel，视图负责 Popup、指针和动画，不执行下载。

## 概述

GameHomeViewModel 是游戏主页的 ViewModel，管理动态/静态壁纸背景、公告、轮播、热点、主按钮和角色看板。它通过 IGameSelectionService 监听当前选中游戏，动态加载对应内容。

## 构造函数依赖

| 参数 | 类型 | 用途 |
|------|------|------|
| content | IContentService | 加载主页内容（背景、公告、轮播） |
| mediaCache | MediaFileCache | 媒体文件缓存（视频/图片） |
| selection | IGameSelectionService | 当前选中游戏 |
| egistry | IGameRegistry | 游戏注册信息 |
| settings | ISettingsService | 启动器设置（动态壁纸、动态效果） |
| localization | ILocalizationService | 多语言字符串 |
| Account | IAccountService | 账号信息（角色看板） |
| dialogs | IDialogService | 打开对话框 |
| toasts | IToastService | 消息提示 |
| 	elemetry | ITelemetry | 遥测 |
| Action | PrimaryActionViewModel | 主按钮 ViewModel（由 DI 注入） |

## 属性

### 读/写属性（field 关键字半自动属性）

| 属性 | 类型 | 说明 |
|------|------|------|
| Strings | HomeStrings | 本地化字符串（动态/静态壁纸切换标签等） |
| Background | IImage? | 当前静态背景图 |
| Hotspot | HotspotContent | 当前热点内容 |
| HasVideo | bool | 是否有视频源。变更时联动通知 ShowDynamicWallpaper 和 BackgroundVideoSource |
| IsDynamicWallpaper | bool | 是否使用动态壁纸。变更时联动通知 ShowDynamicWallpaper 和 BackgroundVideoSource |
| IsMotionReduced | bool | 是否减少动态效果（通过 settings.LauncherChanged 同步） |
| HasBanners | bool | 是否有轮播图。变更时联动通知页脚 |
| HasNotices | bool | 是否有公告。变更时联动通知页脚 |
| HasMediaLinks | bool | 是否有媒体链接。变更时联动通知侧栏 |
| IsCompact | bool | 是否紧凑模式（窗口较窄时压缩轮播） |
| DisplayWidth | double | 显示宽度（由 View 设置，带动 IsCompact 和 ArtworkWidth） |
| ArtworkWidth | double | 背景图请求宽度（根据 DisplayWidth 和渲染缩放计算） |
| IsDashboardOpen | bool | 角色看板是否展开。联动通知 IsDashboardPanelVisible、DashboardToggleLabel、FooterMargin |

### 计算属性

| 属性 | 类型 | 说明 |
|------|------|------|
| ShowDynamicWallpaper | bool | HasVideo && IsDynamicWallpaper |
| BackgroundVideoSource | string? | ShowDynamicWallpaper ? _availableVideoSource : null |
| ShowBanners | bool | HasBanners && !IsCompact |
| HasFooterContent | bool | HasBanners \|\| HasNotices |
| ShowEmptyFooterNote | bool | !HasFooterContent |
| IsMediaRailVisible | bool | HasMediaLinks \|\| Dashboard.IsAvailable |
| IsDashboardPanelVisible | bool | Dashboard.IsAvailable && IsDashboardOpen |
| DashboardToggleLabel | string | IsDashboardOpen ? Strings.CloseDashboard : Strings.OpenDashboard |
| FooterMargin | Thickness | 根据 Dashboard 是否展开调整页脚边距 |

看板 ViewModel 在主页激活阶段会先读取当前账号和游戏快照；看板能力按 appcode 兜底识别明日方舟和终末地，目录缺少 `Theme` 字段时仍能显示入口并选择正确主题。

### 子 ViewModel

| 属性 | 类型 | 说明 |
|------|------|------|
| Dashboard | DashboardViewModel | 角色看板 ViewModel。由 GameHomeViewModel 内部创建（传入 DI 依赖），主页激活时显式激活，避免入口可见性造成激活循环 |
| Action | PrimaryActionViewModel | 主按钮 ViewModel。由 DI 注入 |

## 命令

| 命令 | 类型 | 说明 |
|------|------|------|
| UseDynamicWallpaper | ReactiveCommand<RxVoid, RxVoid> | 切换到动态壁纸 |
| UseStaticWallpaper | ReactiveCommand<RxVoid, RxVoid> | 切换到静态壁纸 |
| OpenLink | ReactiveCommand<string?, RxVoid> | 打开媒体链接 |
| OpenHotspot | ReactiveCommand<RxVoid, RxVoid> | 打开热点跳转 |
| ToggleDashboard | ReactiveCommand<RxVoid, RxVoid> | 切换角色看板展开/收起 |

## WhenActivated 订阅

```csharp
this.WhenActivated(disposables =>
{
    // 1. 语言变化 → 更新 Strings
    _localization.LanguageChanged
        .ObserveOn(AvaloniaScheduler.Instance)
        .Subscribe(_ => Strings = HomeStrings.From(_localization));

    // 2. 设置变化 → 同步 DynamicWallpaper / ReduceMotion
    _settings.LauncherChanged
        .ObserveOn(AvaloniaScheduler.Instance)
        .Subscribe(launcher =>
        {
            IsDynamicWallpaper = launcher.DynamicWallpaper;
            IsMotionReduced = launcher.ReduceMotion;
        });

    // 3. 游戏选择变化 → 加载内容
    selection.Current
        .Select(game => string.IsNullOrWhiteSpace(game?.AppCode)
            ? Signal.Emit<MainContent?>(null)
            : Signal.FromAsync(token => _content.LoadAsync(game.AppCode, token)))
        .Switch()
        .Subscribe(
            static _ => { },
            static ex => Trace.WriteLine($"[home] content: {ex}"));

    // 4. 游戏选择 + 内容 + 宽度 → 应用内容 + 加载 artwork
    selection.Current
        .CombineLatest(_content.Content, _decodeWidth.DistinctUntilChanged(),
            static (game, content, width) => (game, content, width))
        .ObserveOn(AvaloniaScheduler.Instance)
        .Do(context => ApplyContent(context.game, context.content))
        .Select(context => Signal.FromAsync(async token =>
        {
            await LoadArtworkAsync(context.game, context.content, context.width, token);
            return RxVoid.Default;
        }))
        .Switch()
        .Subscribe(...);
});
```
## 内容加载流程

### ApplyContent

收到新游戏或新内容时：

1. 更新 AppCode
2. 更新视频源（SetAvailableVideoSource → HasVideo）
3. 更新轮播、公告、媒体链接
4. 触发背景图加载（LoadArtworkAsync）

### 视频源管理

- _videoRemoteSource：远程视频 URL
- _videoCachedSource：本地缓存文件路径
- _availableVideoSource：当前使用的视频源（远程或缓存）

**切换逻辑：**
- 首次加载时，ResolveInitialVideoSource 优先使用本地缓存
- 后台 LoadVideoAsync 下载远程视频到缓存
- TryUseCachedVideoAtLoopBoundary 在循环边界检查缓存是否就绪，就绪则切到缓存源
- 清除缓存时，ResetCachedVideoSource 下载远程视频到内存，注册到 FfmpegVideoSurface 内存源

### 背景图加载

LoadArtworkAsync 加载游戏的静态背景图：

1. 优先加载远程 URL（ArtworkCache.GetRemoteAsync）
2. 远程超时时使用嵌入式默认背景（ArtworkCache.GetEmbedded）
3. 远程加载完成后替换背景

## 更新和预下载状态

主页同时消费 `Action` 的主按钮状态和 `PreDownloadButton` 快照。正式更新中的下载、解压、校验、复制阶段显示在主按钮；
有 `pre_patch` 时，预下载按钮显示在主按钮左侧。预下载只缓存加密分卷，正式期取得密码后由安装器复用，ViewModel 不接触
压缩包密码或文件系统替换。

## 相关类型

### HomeStrings

```csharp
public sealed record HomeStrings(
    string DynamicWallpaper, string StaticWallpaper,
    string Install, string Update, string Start,
    string OpenDashboard, string CloseDashboard, ...);
```
### HotspotContent

热点内容，包含 JumpUrl、SingleEnt 等字段。
