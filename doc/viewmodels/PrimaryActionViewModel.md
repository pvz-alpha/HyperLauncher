# PrimaryActionViewModel

> 核对日期：2026-09-02。实际类型和属性以 `HyperLauncher/ViewModels/PrimaryActionViewModel.cs` 为准；本页不再把主题枚举
> 误写成画刷类型。

## 概述

PrimaryActionViewModel 是游戏主页右下角主按钮的 ViewModel，管理下载/安装/启动/更新/校验等操作的状态和 UI 展示。

## 构造函数依赖

| 参数 | 类型 | 用途 |
|------|------|------|
| Action | IGameActionService | 游戏操作（下载、更新、校验） |
| selection | IGameSelectionService | 当前选中游戏 |
| localization | ILocalizationService | 多语言字符串 |
| settings | ISettingsService | 启动器设置 |
| egistry | IGameRegistry | 游戏注册信息 |
| cache | IDownloadCacheService | 下载缓存清理 |
| shortcuts | IShortcutService | 桌面快捷方式 |
| dialogs | IDialogService | 打开对话框 |
| toasts | IToastService | 消息提示 |

## 属性

### 读/写属性（field 关键字半自动属性）

| 属性 | 类型 | 说明 |
|------|------|------|
| Tooltip | string? | 主按钮提示文字 |
| SubLine | string? | 主按钮副文字（如速度、剩余时间） |
| Readout | string? | 主按钮读数（如百分比） |
| Ratio | double | 进度比率（0.0-1.0） |
| IsIndeterminate | bool | 是否不确定进度（旋转动画） |

### 计算属性

| 属性 | 类型 | 说明 |
|------|------|------|
| State | ActionState | 按钮状态（Idle/Downloading/Installing/Ready/Updating/Verifying） |
| Label | string | 按钮文字（下载/暂停/启动/更新） |
| Accent | GameTheme | 主按钮主题枚举；ControlTheme 根据伪类选择画刷 |
| Menu | IReadOnlyList<ActionMenuEntry> | 按钮菜单项（清理缓存、创建快捷方式等） |
| IsMenuVisible | bool | 菜单是否可见 |
| MenuTooltip | string? | 菜单按钮提示 |

## WhenActivated 订阅

```csharp
this.WhenActivated(disposables =>
{
    // 1. 监听游戏操作状态变化
    action.State
        .ObserveOn(AvaloniaScheduler.Instance)
        .Subscribe(OnStateChanged);

    // 2. 监听游戏选择变化
    selection.Current
        .ObserveOn(AvaloniaScheduler.Instance)
        .Subscribe(OnGameChanged);

    // 3. 监听设置变化（语言等）
    ...
});
```
## 状态机

```
Idle → Downloading → Installing → Ready → (Launch)
                ↓
              Paused
Ready → Updating → Installing → Ready
Ready → Verifying → Ready
```
## 菜单项

主按钮的上下文菜单包含：

- 清理下载缓存（IDownloadCacheService）
- 创建桌面快捷方式（IShortcutService）
- 游戏设置（IDialogService → GameSettingsViewModel）
- 自定义启动参数

## 预下载快照

预下载不是主按钮的一个特殊文案，而是独立的 `PreDownloadButtonPresentation`。快照包含状态、可见性、提示、可访问名称、
下载卡以及当前 `GameTheme`。主页将主题映射为 `endfield`、`arknights`、`popucom` 普通类，圆形按钮的 ControlTheme 直接
选择对应的正常/悬停/按下动态画刷，因此切换游戏后不会继续显示终末地默认黄色。

预下载浮窗和主按钮浮窗各自使用悬停标志；`ProgressCardChanged` 在 UI Render 调度阶段刷新 Popup，任务结束时清除活动卡片。
