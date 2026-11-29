# 界面动效与过渡规范

全项目共享 [HyperLauncher/Themes/Animations.axaml](../../HyperLauncher/Themes/Animations.axaml) 中的时长与缓动令牌，并全面尊重 `LauncherSettings.ReduceMotion`（开启减少动态效果时跳过位移/延迟入场并保留或直接切换目标态，不隐式关闭动态壁纸）。

---

## 1. 背景与壁纸切换

| 场景 | 时长与曲线 | 实现要点 |
| :--- | :--- | :--- |
| 静态壁纸切换游戏 | `400ms` `cubic-bezier(0.42,0,0.58,1)` | `BackgroundArt` 双层交叉淡化，保留旧图至目标图就绪；`Overscan = 1.027` |
| 视频壁纸切换游戏 | 旧视频 `300ms` 淡出，新视频首帧 `800ms` 淡入 | `FfmpegVideoSurface.CloseDelay = 300ms`，淡出结束再停止解码 |
| 同游戏静态/动态切换 | `800ms` `cubic-bezier(0.42,0,0.58,1)` | 切静态时 `CloseDelay` 延长至 `800ms`，与热点淡化同步 |
| 壁纸切换胶囊与顶暗层 | `300ms` `cubic-bezier(0.42,0,0.58,1)` | `180×80` `WallpaperHotZone` 或键盘焦点触发：`Opacity 0↔1` + `translateY(-20px)↔0`；选中滑块 `WallpaperIndicator` 平移 `56px`（`300ms` `0.4,0,0.2,1`） |

---

## 2. 主页元素、双层热点与沉浸态

- **主页元素入场（`GameHomeView`）**：切游戏时 `FooterArea`、`HomeFeed`、`HotspotArea`（从下方 `20px`）与 `MediaRailArea`（从右侧 `20px`）按 `300ms` `cubic-bezier(0.25,0.1,0.25,1)` 淡入；先设隐藏起点、下一渲染拍启动入场，并与网络加载并行，代次校验防止快速切换时旧回调覆写新状态。
- **双层热点（`HotspotPanel`）**：`StaticHotspot`（`single_ent`）与 `VideoHotspot`（`video_single_ent`）按 `800ms` `cubic-bezier(0.4,0,0.2,1)` 交叉淡化，未激活层禁止命中；按钮常态/悬停图 `200ms` 淡化。
- **沉浸模式过渡（`GameHomeView.axaml.cs`）**：双击空白处、顶栏按钮或设置触发统一 `300ms`（`0.25,0.1,0.25,1`）过渡：`HomeFeed` 下移 `20px`（恢复时从 `40px` 回到 `0`）、`HotspotArea` 左移 `20px`、`MediaRailArea` 右移 `20px` 并淡出，同步收起看板与弹层，保留左栏与主操作区。

---

## 3. 角色看板（`DashboardPanel` 1.6.0）

- `Surface` 垂直滑动 `translateY(102px) ↔ Identity`（`300ms` `0.4,0,0.2,1`），与主页 `FooterMargin` 的 `300ms` `ThicknessTransition` 同步。
- 有角色数据时通过 `RequestAnimationFrame` 驱动 `EntranceTrack`：底板装饰、标志与读数分批执行透明度、位移与模糊半径 `20 → 0` 入场；终末地任务条 `ProgressReveal` 延迟 `500ms` 后在 `600ms`（`0.42,0,0.58,1`）内填充。

---

## 4. 轮播、公告、菜单、进度与侧栏

- **`BannerCarousel`**：`PageSlide` `360ms` 水平滑动（5 秒自动轮播）；多图时箭头与指示条共用悬停层按 `300ms` 淡入淡出（离开立即释放命中）；箭头底色 `150ms` 加深；点位指示器颜色 `300ms` 过渡。
- **`NoticePanel`**：页签底部单条指示线随选中项 `300ms` 平移并调整宽度。
- **`ActionMenuButton` & `FadingMenuFlyout`**：菜单打开时三横线先 `100ms` 汇聚再 `100ms` 旋转成 X，关闭反向；弹层本身 `300ms`（`0.42,0,0.58,1`）透明度过渡，退场开始即释放菜单项命中。
- **`MediaRail` & `MediaRailHighlight`**：共用 `30px` 圆形高亮跟随指针平滑移动（媒体区 `200ms` / 工具区 `300ms`，`0.4,0,0.2,1`）；问卷红点 `SurveyRipple` `1s` 循环扩散（缩放 `1→3.333`，透明度 `1→0`）；`HoverPopup` 弹层 `300ms` 淡入淡出（关闭防抖 `180ms`）。
- **`GameRail` & 拖拽排序（`ReorderGesture`）**：
  - 磁贴悬停缩放 `1→1.08`（`300ms`），下载叠加层 `500ms` 延迟 `800ms` 显隐，下载箭头 `2s` 循环，`BookingGlow` `3s` 旋转，`CatalogGlyph` `0°↔45°`（`300ms`）。
  - 拖拽触发：`GameRail` 使用鼠标欧氏距离 `8px` 启动；`AllGamesView` / 触摸使用 `10px` 曼哈顿阈值或 `200ms` 长按；落位动画 `200ms`（`0.4,0,0.2,1`）。
- **进度控件（`ProgressVisuals`）**：`ActionProgressRing` `300ms` cubic easeOut；`HatchedProgressBar` `200ms` cubic easeOut；页面级关键帧动画均按静态名称限定目标（如 `Path#PreDownloadArrow`、`Panel#PreDownloadSpinner`）。

---

## 5. 全部游戏页、对话框与窗口过渡

- **`AllGamesView`**：透明根容器，保留底层主页壁纸；`CatalogueBackdrop` 按 `400ms`（`0.42,0,0.58,1`）淡入并将 `BackgroundArt.Overscan` 从 `1` 缩放至 `1.027`，返回时反向；`MotionContent` `200ms` 从 `translateX(-20px)` 入场、`100ms` 向 `translateX(-10px)` 退场。
- **`DialogHost`**：模态对话框 `250ms` 透明度与 `0.95→1` 缩放入场。
- **`WindowVisibilityTransition`**：最小化、缩进托盘与恢复窗口时执行 `260ms` `OpacityMask` 渐隐/渐显。
