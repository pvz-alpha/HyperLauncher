# 游戏系统

## 概述

游戏系统管理三款游戏（终末地、明日方舟、泡姆泡姆）的安装探测、注册、启动和选择。

## GameRegistry

`csharp
public interface IGameRegistry
{
    IObservable<IReadOnlyList<Game>> Current { get; }
    Task RefreshAsync();
    InstallLocation? FindInstall(Game game);
}
`

**实现：**
- 从官方启动器安装目录探测已安装游戏
- 支持多游戏并发探测
- 游戏目录按只读证据源处理，不主动写入

## KnownGames

KnownGames.cs 统一定义游戏能力和配置：

- 三款游戏的 AppCode、默认安装目录、官方 CDN
- **渲染模式能力**：SupportsRenderMode 仅终末地为真
- 设置页、主按钮菜单和 GameLaunchProfile 都使用这份能力定义

## GameProcessLauncher

`csharp
public interface IGameProcessLauncher
{
    Task LaunchAsync(Game game, GameLaunchProfile profile);
}
`

**启动命令行构造：**
- AppCode（游戏标识）
- 渠道（官服/哔哩哔哩服）
- 渲染模式（仅终末地）
- 自定义启动参数（LaunchArguments，三款游戏通用）
- 桌面快捷方式携带相同参数

## GameSelectionService

`csharp
public interface IGameSelectionService
{
    IObservable<Game?> Current { get; }
    IObservable<IReadOnlyList<Game>> Order { get; }
    Game? CurrentGame { get; }
    Task SelectAsync(Game game);
}
`

**实现：**
- 当前选中游戏持久化到 ISettingsService
- 游戏顺序可通过拖拽排序（ReorderGesture）
- Current 流驱动 GameHomeViewModel 的内容加载
- 游戏切换时不清空背景，执行交叉淡化过渡

## 渠道切换

三款游戏均已接入渠道切换（官服 ↔ 哔哩哔哩服）：

- 先读取加密 config.ini 识别当前渠道
- 目标只使用代码内置的官方服（1/1）和哔哩哔哩服（2/2）
- 设置页显示差异文件清单
- 切换执行：比较 API 清单的 Size/Md5 → 下载差异文件 → 校验 → 事务替换
- 主按钮显示进度和阶段文字
- 切换进行时禁止启动游戏