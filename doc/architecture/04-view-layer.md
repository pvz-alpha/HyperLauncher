# View 层

> 核对日期：2026-09-02。视图不创建业务服务，也不在事件处理器中执行下载或网络请求；通过注入的 ViewModel 消费状态快照。

## 概述

项目使用 Avalonia 12.1 作为 UI 框架。窗口固定 1312 x 754，CanResize=False，使用 XAML 编译绑定和 ControlTheme 风格体系。

## 主窗口布局

```
MainWindow
├── Border (Margin=16, 圆角, 阴影)
│   ├── GameRail (Grid.Column=0, Width=88)     # 左侧游戏栏
│   ├── 透明细缝 (Grid.Column=1, Width=8)        # 视觉分隔
│   └── 右侧页面 (Grid.Column=2, *)              # 主内容区
│       ├── GameHomeView (IsVisible 切换)       # 游戏主页
│       └── AllGamesView (IsVisible 切换)       # 全部游戏页
│       ├── 顶栏按钮（账号、消息、设置、沉浸）   # 右上角
│       └── 底栏（公告、轮播、主按钮）           # 底部
├── HotspotPanel (热点面板)
├── MediaRail (右侧媒体栏, Width=56)
└── DialogHost (对话框层)
```
## 编译绑定

所有 XAML 使用编译绑定（x:CompileBindings="True"），避免运行时反射：

```xml
<Panel x:DataType="vm:GameHomeViewModel"
       x:CompileBindings="True">
    <Border IsVisible="{Binding ShowDynamicWallpaper}" />
</Panel>
```
## 页面架构

### GameHomeView

游戏主页，包含：
- **动态/静态壁纸背景**：BackgroundArt（静态图）+ FfmpegVideoSurface（视频）
- **壁纸切换按钮**：悬停时显示，切动态/静态
- **顶栏渐变遮罩**：HlTopScrimGradient（96px）
- **底栏渐变遮罩**：HlBottomScrimGradient（300px）
- **页脚区域**：BannerCarousel（轮播）+ NoticePanel（公告）+ PrimaryActionButton（主按钮）
- **预下载按钮**：位于主按钮左侧的 60px 圆形按钮。它单独使用 `PreDownloadButtonTheme`，通过
  `PreDownloadButtonPresentation` 的 `endfield`、`arknights`、`popucom` 类选择正常、悬停和按下强调色；完成图为独立位图。
- **Dashboard 面板**：角色看板
- **热点面板**：HotspotPanel
- **媒体侧栏**：MediaRail

### AllGamesView

全部游戏页，使用 ReorderGesture 支持横向拖拽排序游戏卡片。

### GameRail

左侧游戏栏，显示三款游戏（终末地、明日方舟、泡姆泡姆），支持：
- 选中/未选中状态
- 游戏图标、进度、徽章
- 纵向拖拽排序（共享 ReorderGesture）

## 动画与过渡

### 背景切换

- **静态背景**：400ms ease-in-out 双层交叉淡化
- **动态背景**：旧视频 300ms 淡出 → 撤帧停止解码 → 新视频首帧 800ms 淡入
- **游戏切换时**：旧图保留到目标图就绪，旧视频立即开始淡出

### 页面入场

- 页脚和热点：从下方 20px 配合透明度 300ms 入场
- 媒体侧栏：从右侧 20px 配合透明度 300ms 入场
- 全部游戏页：MotionContent 200ms 入场 / 100ms 退场

### 轮播

- 水平滑动切换，自动切换间隔 5 秒
- 目标图片未加载时保留当前帧

### 设置按钮

- 打开：100ms 汇聚三条线 → 100ms 旋转成 X
- 关闭：反向执行
- ReduceMotion 时直接切换最终状态

## 自定义控件

| 控件 | 位置 | 说明 |
|------|------|------|
| FfmpegVideoSurface | Controls/ | FFmpeg 视频解码，Skia 渲染 |
| BackgroundArt | Controls/ | 静态背景图，支持交叉淡化 |
| GameRail | Controls/ | 左侧游戏栏 + 拖拽排序 |
| BannerCarousel | Controls/ | 轮播图 |
| NoticePanel | Controls/ | 公告面板 |
| PrimaryActionButton | Controls/ | 主按钮（下载/启动/更新） |
| MediaRail | Controls/ | 右侧媒体栏 |
| HotspotPanel | Controls/ | 热点面板 |
| SidebarFlyout | Controls/ | 右侧媒体弹层 |
| DashboardPanel | Views/Panels/ | 角色看板 |
| ToastHost | Controls/ | 消息提示 |
| DialogHost | Controls/ | 对话框容器 |

## 控件主题

项目使用 ControlTheme 风格体系，定义在 Themes/ 目录下。颜色、圆角、阴影等通过 DynamicResource 引用，支持三款游戏各自的主题强调色：

- 终末地：黄色系
- 明日方舟：青蓝色系
- 泡姆泡姆：蓝色系

各游戏通过 GameTheme 枚举映射到对应的 DynamicResource 键。

`DynamicResource` 用于可能随主题切换的画刷，`StaticResource` 用于尺寸、几何和不可变图像。预下载按钮使用自有的
`ControlTheme`，因为默认 Fluent Button 模板会额外叠加悬停层，造成圆形按钮在指针进入时亮度和透明度不受控。
