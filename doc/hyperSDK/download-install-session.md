# 下载引擎

> 核对日期：2026-09-02。代码入口为 `HyperSDK/Download/DownloadEngine.cs`、`HyperSDK/Orchestration/EngineFileDownloader.cs`
> 和 `HyperSDK/Install/GameInstaller*.cs`；本文旧的伪接口仅作概念示意，实际调用以项目接口为准。

## 概述

下载引擎 (IDownloadEngine) 是游戏下载/更新的核心传输层，支持分块并发下载、断点续传、限速和进度报告。

## 接口

```csharp
public interface IDownloadEngine
{
    Task<DownloadResult> RunAsync(
        DownloadSession session,
        IProgress<DownloadState>? progress = null,
        CancellationToken cancellationToken = default);
}
```
## 实现

### DownloadEngine

- 分块并发下载（MaxParallelDownloads 控制并发数）
- 每个分块独立请求，支持 Range 请求
- ResumeState 持久化已下载分块，支持断点续传

### DownloadTransferBudget

全局传输预算，通过 TokenBucket 实现精确限速：

```csharp
public class DownloadTransferBudget
{
    public void SetLimit(int megabytesPerSecond);
    public void Consume(long bytes);
}
```
### TokenBucket

令牌桶算法实现限速：

- 每秒补充 speedLimit 个令牌
- 每个令牌代表 1 字节
- 下载前消费令牌，令牌不足时等待

### ProgressPump

进度泵是 `DownloadEngine` 和 `GameInstaller` 的内部聚合器。下载引擎通过 `IProgress<DownloadState>` 报告阶段、字节、
速度和剩余时间；安装器通过 `IProgress<InstallProgress>` 报告下载、检查、解压和复制阶段。编排层再把进度节流后推送到
主按钮和预下载浮窗，不把内部进度泵作为公共服务接口。
## 下载模型

```csharp
public sealed record DownloadItem
{
    public required string RelativePath { get; init; }
    public required Uri Url { get; init; }
    public long Size { get; init; }
    public string? Md5 { get; init; }
}

public sealed class DownloadSession
{
    public required string SessionId { get; init; }
    public required string InstallRoot { get; init; }
    public required IReadOnlyList<DownloadItem> Items { get; init; }
}
```
## 配置

- MaxParallelDownloads：最大并发下载数（由 DownloadHost.BindSettings 从 LauncherSettings 同步）
- DownloadSpeedLimit：速度限制（MB/s，0 表示不限速）
- 连接超时：内部超时转换为可重试传输失败

## 实际传输模型

`DownloadEngine` 接收 `DownloadSession`，其 `Items` 是带相对路径、URL、大小和可选 MD5 的不可变下载计划。每个文件先
检查已存在文件和 `.hlpart` 断点。二进制断点状态保存 URL、大小、MD5 和 HTTP validator。服务端返回 `206` 时校验
`Content-Range`，返回 `200` 时从零重启，`416` 会清除失效断点。传输完成后按 MD5 校验并原子放置文件，哈希不匹配会从零重试。

`DownloadHost` 持有共享 `DownloadTransferBudget`。普通预下载和完整文件下载通过 `CreateEngine`/`CreateFileDownloader`
接入同一并发和限速预算；设置页面修改并发数或速度限制时，运行中的任务也能看到新预算。取消和暂停由独立停止令牌
区分，HTTP 响应/停滞超时不会伪装成用户取消。

## 官方 v2 更新

## 全新安装

未安装游戏时，官方 `get_latest` 请求使用空的 `version`。响应中的 `pkg.packs[]` 是完整安装归档的普通 ZIP 分卷，
文件名通常为 `.zip.001` 到 `.zip.NNN`；每卷都带有独立的签名 URL、`package_size` 和 MD5。当前实现将这些字段保留为
`GameVersionInfo.Packages`，安装阶段先并发下载到 staging 的 `packages` 目录并逐卷校验，再以 `MultiVolumeReadStream`
拼接读取并解压到 staging 的 `payload`。全新安装包在已检查的终末地、明日方舟和泡姆泡姆样本中均为普通 Deflate ZIP，
不需要 `cd_key`；这与正式热更新的两种归档来源是独立链路。

解压后按 `game_files` 清单验证每一个目标文件。归档没有覆盖或内容哈希不匹配的目标才通过 `pkg.file_path/<path>`
单文件 CDN 补偿下载；归档中的 `game_files` 等运行时元数据会复制到安装根，而 `package_files`、`delete_files.txt`、
`patch.json` 和 `vfs_files/vfs_patch` 等控制内容不会作为普通游戏文件提交。所有最终替换仍经 `InstallJournal`，
失败时可回滚。`pkg.total_size` 用于磁盘空间预检，下载进度只按各分卷 `package_size` 累加。

正式更新按 `patch.patches[]` 建立计划，缺少该字段时按 `patch.url`、`patch.md5` 和 `patch.package_size` 构造单包计划。
官方用当前计划识别 `download` 和 `preload` 的文件，整套通过校验时直接打开本地分卷，只下载更新元数据。
缺失或损坏的分卷只用当次正式响应提供的 URL。
归档按正式响应的 `cd_key` 用 .NET 11 `ZipArchiveEntry.OpenAsync(password)` 解压，随后校验
`patch.json`/`verify_files`，其中 `local_path` 文件从归档复制，带 `patch` 的文件由托管 `HDIFFSF20` 应用；格式或基础
文件不匹配时回退完整文件 CDN。复制完成后按加密 `verify_files` 的 `move`/`patch` 子集校验，成功后处理
`delete_files.txt`，最后由 `InstallJournal` 提交状态。

生产响应同时带两种描述时，`patch.package_size` 可能只代表正式分卷总量。单包计划有权威大小时直接用于预检；
缺少大小时用 Range 探测，探测不到则以未知长度下载，结束后仍按 `patch.md5` 校验。

## 预下载

预下载按 `pre_patch.patches[]` 校验原始加密分卷，再以官方 `.tmp` 命名发布到 `launcher_tmp/<UUID>/preload`。
下载引擎完成校验后直接发布；正式更新成功提交后清理实际使用的预下载分卷。

# 安装管线

## 概述

安装管线 (GameInstaller) 负责游戏的安装、更新、校验和文件提交。

## 接口

`GameInstaller.VerifyAsync` 接收 `VerifyRequest`，返回 `VerificationReport`，可通过 `IProgress<InstallProgress>` 报告
`GameCompleteCheck` 阶段。编排层的 `IIntegrityService` 再将它包装成面向 appcode 的 `IntegrityReport`，供主按钮和结果对话框使用。
## GameInstaller

- 清单解析：从 IGameContentResolver 获取目标文件清单
- 差异计算：比较当前文件与目标清单的 Size/Md5
- 下载差异文件：委托 IDownloadEngine
- 文件部署：InstallJournal 事务化替换和删除

## 更新格式

### v2 更新

- 内容解析保留正式 patch 和 pre_patch 分卷元数据
- 优先使用完整预下载包。使用 .NET 11 `ZipArchiveEntry.OpenAsync(password)` 解压 WinZip AES-256 归档
- 解析 patch.json 和加密 verify_files
- 托管应用无压缩/zlib HDIFFSF20 补丁
- 补丁不支持的格式或校验失败时回退到完整文件 CDN

### 事务日志

InstallJournal 在文件操作前持久化日志：

- 先写日志，再移动文件
- `config.ini`、`game_files`、`verify_files` 与游戏文件一同回滚
- 二进制事务记录和回滚备份位于 `launcher_tmp/HyperLauncher`
- 回滚未能恢复全部文件时保留 pending、日志和备份

## 完整性校验

IntegrityVerifier 对所有目标文件进行校验：

- 比较本地文件 Size/Md5 与目标清单
- 进度通过 IObservable 报告
- 校验结果通过 IIntegrityService 暴露

## 路径安全

PathSafety 确保所有文件路径在游戏目录内，防止路径穿越攻击：

- 归档路径和 delete_files.txt 都必须经过 PathSafety
- 拒绝绝对路径和 .. 遍历

# 会话与账号

## ITokenStore

通过 DPAPI 加密存储会话 Token：

```csharp
public interface ITokenStore
{
    Task<string?> GetAsync();
    Task SaveAsync(string token);
    Task ClearAsync();
}
```
## AccountService

实现账号密码/短信验证码登录、会话恢复：

```csharp
public class AccountService : IAccountService
{
    private readonly LauncherApiClient _api;
    private readonly HttpClient _http;
    private readonly ITokenStore _tokenStore;
    private readonly BootstrapContext _bootstrap;
    private readonly StateSignal<UserInfo?> _user;
}
```
- LoginAsync(account, password)：密码登录
- LoginBySmsAsync(phone, code)：短信验证码登录
- RestoreAsync()：从 Token 恢复会话
- LogoutAsync()：清除 Token 和用户状态
- User：IObservable<UserInfo?> 流观察当前登录状态
- 生产接口有安全验证挑战（风控、验证码），可能有额外挑战

# 存储

## SettingsService

参见 doc/services/SettingsAndServices.md。

## GameSelectionService

```csharp
public class GameSelectionService : IGameSelectionService
{
    private readonly StateSignal<Game?> _current;
    private readonly StateSignal<IReadOnlyList<Game>> _order;
}
```
- 当前选中游戏持久化到 ISettingsService
- 游戏顺序通过 ReorderGesture 拖拽排序，持久化到 LauncherSettings.GameOrder
- Current 流驱动 GameHomeViewModel 的内容加载
