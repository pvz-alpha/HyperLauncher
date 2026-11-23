# 游戏系统

> 核对日期：2026-09-05。实际模型是 `InstalledGame`，业务唯一键为官方 `appcode`；同 appcode 的多个安装保存在
> `InstalledGame.Installations`，安装路径和版本来自注册表探测、加密 `config.ini` 或 HyperLauncher
> 状态文件；下文的旧接口片段只表达职责，不应直接复制到生产代码。

## 概述

游戏系统管理三款游戏（终末地、明日方舟、泡姆泡姆）的安装探测、注册、启动和选择。

## GameRegistry

```csharp
public interface IGameRegistry
{
    IObservable<IReadOnlyList<InstalledGame>> Installed { get; }
    IReadOnlyList<InstalledGame> Current { get; }
    InstalledGame? Find(string appCode);
    IReadOnlyList<InstalledGame> FindAll(string appCode);
    Task<bool> SelectInstallationAsync(string appCode, string channelId,
        CancellationToken cancellationToken = default);
    Task RefreshAsync(CancellationToken cancellationToken = default);
    Task RegisterAsync(InstalledGame game, CancellationToken cancellationToken = default);
    Task UnregisterAsync(string appCode, CancellationToken cancellationToken = default);
}
```
**实现：**
- 从官方启动器安装目录探测已安装游戏
- 支持多游戏并发探测
- 游戏目录按只读证据源处理，不主动写入
- `GameProbe` 读取加密的 `config.ini`、`launcher_tmp/HyperLauncher/install.state`、可执行文件和 Unity `_Data` 目录；尺寸扫描在后台执行，
  不阻塞首帧。

## KnownGames

KnownGames.cs 统一定义游戏能力和配置：

- 三款游戏的 AppCode、默认安装目录、官方 CDN
- **渲染模式能力**：SupportsRenderMode 仅终末地为真
- 设置页、主按钮菜单和 GameLaunchProfile 都使用这份能力定义

身份字段约定：业务层统一使用 `AppCode`；服务端返回的渠道实例 UUID 映射到 `Game.ChannelUuid`；安装目录加密
`config.ini` 中的 `GameConfigIni.Uuid` 是按 `appcode + channel + region` 派生的真实渠道 UUID，不参与游戏条目聚合。

## GameProcessLauncher

```csharp
public interface IGameProcessLauncher
{
    Task<GameLaunchResult> LaunchAsync(InstalledGame game, GameSettings settings,
        CancellationToken cancellationToken = default);
}
```
**启动命令行构造：**
- AppCode（游戏标识）
- 渠道（官服/哔哩哔哩服）
- 渲染模式（仅终末地）
- 自定义启动参数（LaunchArguments，三款游戏通用）
- 桌面快捷方式携带相同参数

## GameSelectionService

```csharp
public interface IGameSelectionService
{
    IObservable<Game?> Current { get; }
    Game? CurrentGame { get; }
    Task SelectAsync(string appCode, CancellationToken cancellationToken = default);
    Task ReorderAsync(IReadOnlyList<string> appCodesInOrder, CancellationToken cancellationToken = default);
}
```
**实现：**
- 当前选中游戏持久化到 ISettingsService
- 游戏顺序可通过拖拽排序（ReorderGesture）
- Current 流驱动 GameHomeViewModel 的内容加载
- 游戏切换时不清空背景，执行交叉淡化过渡

## 渠道切换

三款游戏均已接入渠道切换（官服 ↔ 哔哩哔哩服），游戏条目按 appcode 聚合：

- 先读取加密 config.ini 识别当前渠道
- 目标只使用代码内置的官方服（1/1）和哔哩哔哩服（2/2）
- 设置页显示差异文件清单
- 切换执行：比较 API 清单的 Size/Md5 → 下载差异文件 → 校验 → 事务替换
- 主按钮显示进度和阶段文字
- 切换进行时禁止启动游戏

注册表会为同一 appcode 保留多个绝对安装路径及其 `channel/sub_channel`。设置页选择已安装渠道时只更新活动安装路径，
不会执行文件差异替换；目标渠道没有独立安装时，才调用 `ChannelSwitchService` 原地修改当前目录。

渠道切换不会修改注册表。它只读取安装目录 `config.ini` 识别 `channel/sub_channel`，用代码内置的 `1/1` 与 `2/2`
请求上下文，比较目标清单的 `Size/Md5` 并通过安装事务替换差异。成功后才写入新的游戏配置；目标清单获取失败时不生成
删除计划。

## 更新与版本身份

普通游戏更新请求必须带当前安装版本，官方服务可能直接返回跨多个版本的专用 patch，例如 `75.0.0 -> 76.0.0`；
不能假设必须逐版本升级。`LiveGameContentResolver` 使用 native `batch_proxy` 响应，避免把直连接口返回的另一套分卷
计划与正式元数据混用。正式普通 `patch.url`、预下载缓存分卷和 `cd_key` 都以同一次响应为身份边界；只有完整匹配的
预下载缓存才使用 `cd_key` 解密，未命中时不下载或解密 `patch.patches[]`。
