# GameRailViewModel

> 核对日期：2026-09-02。`GameRailViewModel` 和全部游戏页共享游戏列表与排序规则；服务实例由 DI 提供，不再使用静态 Resolve。

## 概述

GameRailViewModel 是左侧游戏栏的 ViewModel，管理三款游戏的列表展示、选中状态、进度/徽章和拖拽排序。它同时是 AllGamesViewModel 的基类（通过 GameListViewModel）。

## 继承链

```
ViewModelBase
├── GameListViewModel (GameRailViewModel 的基类，AllGamesViewModel 也继承它)
│   ├── GameRailViewModel (左侧游戏栏)
│   └── AllGamesViewModel (全部游戏页)
```
GameListViewModel 提供共享的排序逻辑；ViewModel 依赖通过组合根注入。

## 构造函数依赖

| 参数 | 类型 | 用途 |
|------|------|------|
| catalog | IGameCatalogService | 游戏目录（三款游戏列表） |
| egistry | IGameRegistry | 已安装游戏状态 |
| selection | IGameSelectionService | 当前选中游戏和顺序 |
| settings | ISettingsService | 启动器设置 |
| localization | ILocalizationService | 多语言 |
| 
avigation | INavigationService | 导航（切到全部游戏页） |
| Actions | IGameActionService | 游戏操作（快捷操作） |

## 属性

### 读/写属性（field 关键字半自动属性）

| 属性 | 类型 | 说明 |
|------|------|------|
| Games | IReadOnlyList<GameTileViewModel> | 游戏瓷砖列表 |
| HasGames | bool | 是否有游戏（field 半自动属性） |

### 派生属性（OAPH）

| 属性 | 类型 | 来源流 | 说明 |
|------|------|--------|------|
| IsAllGamesOpen | bool | 是否打开全部游戏页 |
avigation.Current | 是否在全部游戏页 |

### 命令

| 命令 | 类型 | 说明 |
|------|------|------|
| SelectGame | ReactiveCommand<GameTileViewModel, RxVoid> | 选中游戏 |
| QuickAction | ReactiveCommand<GameTileViewModel, RxVoid> | 快捷操作（启动/下载） |
| NavigateToAllGames | ReactiveCommand<RxVoid, RxVoid> | 导航到全部游戏页 |

## GameTileViewModel

游戏栏中的单个游戏瓷砖：

| 属性 | 类型 | 说明 |
|------|------|------|
| Game | Game | 游戏对象 |
| IsSelected | bool | 是否选中（field 半自动属性） |
| CanQuickAction | bool | 是否可快捷操作（field 半自动属性） |
| HasProgress | bool | 是否显示进度（field 半自动属性） |
| Progress | double | 进度百分比（field 半自动属性） |
| Badge | string? | 徽章图标（field 半自动属性） |
| BadgeIcon | string? | 徽章图标键（field 半自动属性） |
| BadgeFill | IBrush? | 徽章填充色（field 半自动属性） |
| BadgeStroke | IBrush? | 徽章描边色（field 半自动属性） |
| BadgeStrokeThickness | double | 徽章描边粗细（field 半自动属性） |
| BadgeLabel | string? | 徽章标签文字 |

## 游戏排序

ReorderGesture（在 GameRail.axaml.cs 中）支持左侧栏的纵向拖拽排序。排序结果持久化到 IGameSelectionService，同时影响全部游戏页的横向排序。

## AllGamesViewModel

AllGamesViewModel 继承 GameListViewModel，是全部游戏页的 ViewModel。构造函数依赖与 GameRailViewModel 相同，额外支持：

- 游戏卡片网格布局
- 横向拖拽排序（共享 ReorderGesture）
- ColumnCount（根据窗口宽度适应的列数）
