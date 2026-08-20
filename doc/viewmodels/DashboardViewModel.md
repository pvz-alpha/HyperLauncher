# DashboardViewModel

## 概述

DashboardViewModel 是角色看板的 ViewModel，管理游戏角色数据、统计数据、角色选择和筛选。

## 构造函数依赖

| 参数 | 类型 | 用途 |
|------|------|------|
| ccount | IAccountService | 账号信息 |
| content | IContentService | 游戏内容 |
| selection | IGameSelectionService | 当前游戏 |
| localization | ILocalizationService | 多语言 |
| 	oasts | IToastService? | 消息提示（可选） |
| dialogs | IDialogService? | 对话框（可选） |

## 属性

### 读/写属性（field 关键字半自动属性）

| 属性 | 类型 | 说明 |
|------|------|------|
| Strings | DashboardStrings | 本地化字符串 |
| Snapshot | DashboardStatViewModel? | 统计数据快照 |
| IsAvailable | ool | 是否可用（有数据） |
| IsPickerOpen | ool | 角色选择器是否展开 |
| IsPickerBusy | ool | 角色选择器是否忙碌 |
| SelectedCharacter | CharacterOptionViewModel? | 当前选中角色 |
| ServerFilter | string | 服务器筛选 |

### 派生属性（OAPH）

| 属性 | 类型 | 来源流 |
|------|------|--------|
| Characters | IReadOnlyList<CharacterOptionViewModel> | 角色列表 |
| Servers | IReadOnlyList<string> | 服务器列表 |
| Sanity | string | 理智值 |
| State | DashboardState | 看板状态 |

### 命令

| 命令 | 类型 | 说明 |
|------|------|------|
| Confirm | ReactiveCommand<RxVoid, RxVoid> | 确认选择角色 |
| TogglePicker | ReactiveCommand<RxVoid, RxVoid> | 切换角色选择器 |
| SelectCharacter | ReactiveCommand<CharacterOptionViewModel, RxVoid> | 选择角色 |

## 子 ViewModel

### DashboardStatViewModel

统计数据展示（角色等级、经验值等）。

### CharacterOptionViewModel

角色选项（头像、名称、等级）。

## 创建方式

DashboardViewModel 由 GameHomeViewModel 内部创建（传入 ccount、content、selection、localization、	oasts、dialogs），未注册到 DI。