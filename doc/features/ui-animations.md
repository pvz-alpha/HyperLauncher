# UI 动画与过渡

> 核对日期：2026-09-02。动画参数以 `AGENTS.md` 和当前 XAML 为准，减少动态效果只跳过过渡，不改变视频和下载功能。

## 概述

项目实现了丰富的 UI 动画效果，模拟官方启动器的视觉体验。所有动画基于 Avalonia 的 Transition 和 KeyFrameAnimation 体系。

## 背景壁纸

### 静态背景切换

游戏切换时，旧静态背景保留到目标图片就绪，然后执行双层交叉淡化：

- 过渡时长：400ms
- 缓动：ease-in-out
- 旧图淡出同时新图淡入

### 动态背景切换

- 旧视频：300ms 淡出 → 撤帧并停止解码
- 新视频：首帧就绪后 800ms 淡入

### 壁纸切换按钮

顶部的"动态/静态"切换按钮：
- 默认不可见（Opacity=0）
- 悬停时 200ms 淡入（Opacity=1）

## 页面入场

### 页脚和热点

- 从下方 20px 偏移配合透明度入场
- 过渡时长：300ms
- 缓动：0.25, 0.1, 0.35, 1

### 媒体侧栏

- 从右侧 20px 偏移配合透明度入场
- 过渡时长：300ms

### 全部游戏页

- MotionContent 控件：200ms 入场 / 100ms 退场
- 根 Border 深色背景始终不透明，避免退场时透出窗口后方
- 重复点击同一导航目标不重启待定计时器

## 轮播

- 水平滑动切换，而非交叉淡化
- 自动切换间隔：5 秒
- 同一游戏内目标图片未加载时保留当前帧
- 内容服务切换游戏时立即清除旧帧

## 公告面板

- 页签指示线随选中项平移并改变宽度
- 过渡时间：300ms
- 轮播与公告共享外层裁剪和边框，中间无分隔条

## 设置按钮

游戏设置按钮的状态切换动画：

- 打开：100ms 三条线汇聚（隐藏中线）→ 100ms 旋转成 X
- 关闭：反向执行
- ReduceMotion 或系统减少动画时直接切换最终状态

## 拖动排序回弹

ReorderGesture 使用 TransformOperationsTransition 实现释放后的回弹效果：

- 将释放位置留下的位移和 1.04 倍缩放过渡到 TransformOperations.Identity
- 启动时保存控件原有 Transitions、RenderTransform 和 ZIndex
- 结束后恢复原值
- 回弹结束由 DispatcherTimer.RunOnce 调度
- 每次新按下和控件卸载都会先停止旧回弹

## ReduceMotion

当 ReduceMotion 开启时：

- 取消背景和轮播的过渡动画
- 不隐藏或停止视频背景
- 按钮动画直接切换最终状态
- 与 DynamicWallpaper 独立控制

## 下载按钮与浮窗

预下载圆形按钮的箭头、校验弧线和状态图标使用独立图层。按钮的主题普通类由 ViewModel 快照提供，颜色动画只改变
`Background` 画刷，不把完成图标或状态图标误当成全局固定黄色。主按钮和预下载按钮的 Popup 在 Render 优先级同步，
避免下载进度更新时反复开关造成闪烁。

箭头使用 `Path#PreDownloadArrow.downloading:not(.motion-reduced)`，校验弧线使用
`Panel#PreDownloadSpinner:not(.motion-reduced)`，分别持有 `TranslateTransform` 和 `RotateTransform`。
名称是静态匹配条件，会在样式附加阶段排除其他控件；下载状态和减少动画仍由动态类控制。

不能把目标改回只有类型与类名的页面级选择器。Avalonia 12.1 的 `StyleInstance.ApplyAnimations` 在类条件尚未成立时
就会准备动画，`TransformAnimator.Apply` 随即查找目标变换。页面中的其他 Panel、模板 Path 或新打开的弹层如果已有
不同类型的变换，就会输出 `Cannot find the appropriate transform`。仅给预期目标补一个变换不能约束错误目标，
额外的无效变换还可能使另一条动画报错。当前以静态名称缩小作用范围，保留原动画及减少动画行为。

主按钮副标题只接收业务状态提示，不再回退显示 `InstalledVersion`；版本存储、更新判断及游戏设置页的版本信息不变。
