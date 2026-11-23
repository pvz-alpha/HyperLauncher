# 编排层

> 核对日期：2026-09-02。编排层只协调业务服务和 UI 快照，不直接实现 HTTP、文件替换或 Avalonia 控件模板。

## 概述

编排层协调下载、安装、校验、预下载等操作，通过主按钮和预下载服务向 UI 暴露统一状态。

## PrimaryActionViewModel

主按钮是游戏主页右下角的核心交互入口，状态由 PrimaryActionViewModel 管理：

```
未安装 → 下载
下载中 → 进度条 + 暂停
已安装 → 启动
更新中 → 更新进度
校验中 → 校验进度
渠道切换中 → 切换进度
```
**实现：**
- 监听 IGameActionService 的状态流
- 合成 Label、Readout、Ratio、IsIndeterminate、Menu 等 UI 属性
- 响应用户点击（下载/暂停/启动/取消）

## DownloadHost

管理所有下载任务的总预算：

```csharp
public class DownloadHost
{
    public void BindSettings(ISettingsService settings);
    public DownloadEngine CreateEngine(Action<string>? log = null);
    public EngineFileDownloader CreateFileDownloader(string sessionDirectory);
    public InstallerOptions CreateInstallerOptions();
}
```
- BindSettings 把 MaxParallelDownloads 和 DownloadSpeedLimit 接入所有下载器
- 实时约束运行中和后续创建的传输
- 使用 `DownloadTransferBudget` 和 TokenBucket 实现精确限速

## DownloadEngine

分块下载引擎 (IDownloadEngine)：

- 分块并发下载
- 断点续传（ResumeState）
- 限速（TokenBucket + DownloadTransferBudget）
- 进度报告（`IProgress<DownloadState>` → ViewModel 下载卡）

## 完整性校验

IntegrityService 实现游戏文件的完整性校验：

- 通过 IGameActionService 的共享进度流同步到主按钮
- 支持独立校验和渠道切换中的校验
- 校验结果通过 IIntegrityService 暴露

## 预下载

PreDownloadService 在游戏更新正式发布前提前下载没有密码的加密分卷：

- 只保存加密分卷，不解密
- 正式更新发布 `cd_key` 后，仅在全部分卷匹配时复用并解密；否则由正式 `patch.url` 普通 ZIP 完成更新
- 状态通过 IPreDownloadService 暴露

## 游戏更新

GameActionService 协调游戏安装和更新：

- 内容解析保留正式 patch 和 pre_patch 分卷元数据
- 支持 v2 更新格式：命中预下载缓存时用 .NET 11 `ZipArchiveEntry.Open(password)` 解压 WinZip AES-256；无缓存时用 `patch.url` 的普通 ZIP 解压
- 解析 patch.json 和加密 verify_files
- 托管应用无压缩/zlib HDIFFSF20 补丁
- 补丁不支持的格式或校验失败时回退到完整文件 CDN
- 事务日志（InstallJournal）先于文件位移持久化
- `config.ini`、`game_files`、`verify_files` 与游戏文件一同回滚

## 主按钮状态合成

`GameActionService` 负责安装、更新、修复、完整性检查和启动任务；`PreDownloadService` 负责独立的官方预下载任务。
`PrimaryActionViewModel` 订阅两者的状态和进度，按当前 appcode 过滤后计算按钮状态。任务状态为 `Running` 时主按钮不能启动
游戏，菜单仅提供暂停/恢复/取消等当前操作；切换游戏时旧任务仍可在后台继续，但不会污染新游戏的按钮或浮窗。

## 进度与浮窗

下载器以字节报告进度，安装器以下载、检查、解压和复制阶段报告进度。ViewModel 将它们转换成百分比、已处理量、速度和
ETA，`GameHomeView` 在按钮悬停时打开独立 Popup。Popup 不接收输入，避免遮挡按钮；更新通知使用 Render 优先级，避免
高频网络进度直接重建菜单或阻塞 UI。

## 错误边界

用户取消/暂停使用停止令牌，状态机将其转成可恢复的 Idle/Paused；HTTP 响应超时、停滞和哈希错误留在传输层重试，达到
上限后转换成 `DownloadException` 或 `InstallException`。安装事务捕获异常后按 journal 反向恢复，无法完整恢复时保留
pending、日志和备份，下一次操作先要求恢复。
