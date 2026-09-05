# NoticePanelViewModel

> 核对日期：2026-09-02。公告面板和弹窗 ViewModel 使用本地化资源与服务接口，运行时参数由 `DialogHost` 创建时注入。

## 概述

管理公告面板的页签和文章列表。

## 构造函数依赖

- IContentService content - 公告数据
- ILocalizationService localization - 多语言

## 属性

- Strings (NoticeStrings) - 本地化字符串
- IsSelected (bool) - 是否选中（field 半自动属性）
- SelectedTab (NoticeTab?) - 当前选中页签
- Tabs (IReadOnlyList) - 公告页签列表
- Items (IReadOnlyList) - 当前页签的文章列表

## 命令

- SelectTab - 选择页签
- OpenItem - 打开公告文章

# BannerCarouselViewModel

## 概述

管理轮播图片和自动切换。

## 构造函数依赖

- IContentService content - 游戏内容
- MediaFileCache mediaCache - 媒体缓存
- ISettingsService settings - 设置
- ILocalizationService localization - 多语言

## 属性

- Banners (IReadOnlyList) - 轮播列表
- CurrentFrame (int) - 当前帧索引
- IsPointerOver (bool) - 鼠标悬停暂停自动切换
- IsWindowActive (bool) - 窗口激活状态
- ReduceMotion (bool) - 减少动态效果
- AutoplayInterval (TimeSpan) - 自动切换间隔（5 秒）
- Image (IImage?) - 当前轮播图片
- Strings (BannerStrings) - 本地化字符串

## 自动切换

- 间隔 5 秒，水平滑动切换
- 鼠标悬停或窗口失焦时暂停
- ReduceMotion 时跳过过渡动画
- 图片未加载时保留当前帧

# Dialog ViewModels

## 概述

位于 ViewModels/Dialogs/，继承 DialogViewModelBase : ReactiveObject, IActivatableViewModel。

## 对话框列表

**AboutViewModel** - 关于页面
- 依赖: IDialogService, ILocalizationService, BootstrapContext, IDialogPlatform

**ConfirmViewModel** - 确认对话框
- 依赖: IDialogService, ILocalizationService + 运行时参数（title, message, confirmLabel, cancelLabel, answer）

**GameSettingsViewModel** - 游戏设置
- 依赖: IDialogService, ILocalizationService, ISettingsService, IGameSelectionService, IGameCatalogService, IGameRegistry, IGameActionService, IShortcutService, IToastService, IDialogPlatform, appcode?（可选）

**IntegrityCheckViewModel** - 完整性校验进度
- 依赖: IDialogService, ILocalizationService, IIntegrityService, IGameSelectionService, IGameRegistry, IToastService, request?（可选）

**LauncherSettingsViewModel** - 启动器设置
- 依赖: IDialogService, ILocalizationService, ISettingsService, IDownloadCacheService, MediaFileCache, DiskResponseCache, BootstrapContext, IDialogPlatform, IRunAtLoginService, IToastService

**LoginViewModel** - 登录
- 依赖: IDialogService, ILocalizationService, IAccountService, IToastService, IDialogPlatform

**MessageCenterViewModel** - 消息中心
- 依赖: IDialogService, ILocalizationService, IContentService, IGameSelectionService, IDialogPlatform

**MicrocodeNoticeViewModel** - 微码通知
- 依赖: IDialogService, ILocalizationService, IMicrocodeService, IHardwareInfo, ISettingsService, IDialogPlatform

**PersonalCenterViewModel** - 个人中心
- 依赖: IDialogService, ILocalizationService, IAccountService, IContentService, IGameSelectionService, IToastService, IDialogPlatform

**SingleEntViewModel** - 单人入口
- 依赖: IDialogService, ILocalizationService, IContentService, IAccountService, IDialogPlatform, entry?（可选）

## 创建方式

由 DialogHost 按需创建，通过 AppDialog 枚举和 switch 分发。运行时参数 ViewModel 未注册到 DI，直接使用 `new` 构建。

设置页中的渠道选择先从游戏目录加密 `config.ini` 读取当前 `channel/sub_channel`，清单规划完成后才显示差异列表；它不通过
网络请求判断当前服务器，因此打开设置页不会等待完整性扫描。含标题、确认回调或游戏 appcode 等运行时参数的 ViewModel 不注册
为全局 singleton，而是在打开时构造并在关闭时释放。
