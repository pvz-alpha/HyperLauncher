# 下载引擎

## 概述

下载引擎 (IDownloadEngine) 是游戏下载/更新的核心传输层，支持分块并发下载、断点续传、限速和进度报告。

## 接口

`csharp
public interface IDownloadEngine
{
    Task DownloadAsync(DownloadTask task, CancellationToken ct);
    IObservable<DownloadProgress> Progress { get; }
}
`

## 实现

### DownloadEngine

- 分块并发下载（MaxParallelDownloads 控制并发数）
- 每个分块独立请求，支持 Range 请求
- ResumeState 持久化已下载分块，支持断点续传

### DownloadTransferBudget

全局传输预算，通过 TokenBucket 实现精确限速：

`csharp
public class DownloadTransferBudget
{
    public void SetLimit(int megabytesPerSecond);
    public void Consume(long bytes);
}
`

### TokenBucket

令牌桶算法实现限速：

- 每秒补充 speedLimit 个令牌
- 每个令牌代表 1 字节
- 下载前消费令牌，令牌不足时等待

### ProgressPump

进度泵，将分块完成的进度聚合成 IObservable<DownloadProgress>：

`csharp
public class ProgressPump
{
    public IObservable<DownloadProgress> Progress { get; }
    public void Report(long bytesDownloaded);
}
`

## 下载模型

`csharp
public class DownloadTask
{
    public string Url { get; }
    public string Destination { get; }
    public long TotalBytes { get; }
    public long DownloadedBytes { get; }
}

public class DownloadProgress
{
    public long TotalBytes { get; }
    public long DownloadedBytes { get; }
    public double Speed { get; }  // bytes per second
}
`

## 配置

- MaxParallelDownloads：最大并发下载数（由 DownloadHost.BindSettings 从 LauncherSettings 同步）
- DownloadSpeedLimit：速度限制（MB/s，0 表示不限速）
- 连接超时：内部超时转换为可重试传输失败

# 安装管线

## 概述

安装管线 (GameInstaller) 负责游戏的安装、更新、校验和文件提交。

## 接口

`csharp
public interface IIntegrityService
{
    Task VerifyAsync(Game game, CancellationToken ct);
    IObservable<VerificationProgress> Progress { get; }
}
`

## GameInstaller

- 清单解析：从 IGameContentResolver 获取目标文件清单
- 差异计算：比较当前文件与目标清单的 Size/Md5
- 下载差异文件：委托 IDownloadEngine
- 文件部署：InstallJournal 事务化替换和删除

## 更新格式

### v2 更新

- 内容解析保留正式 patch 和 pre_patch 分卷元数据
- SharpCompress 解压 WinZip AES-256 加密分卷
- 解析 patch.json 和加密 erify_files
- 托管应用无压缩/zlib HDIFFSF20 补丁
- 补丁不支持的格式或校验失败时回退到完整文件 CDN

### 事务日志

InstallJournal 在文件操作前持久化日志：

- 先写日志，再移动文件
- installed_files.json 与游戏文件一同回滚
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

`csharp
public interface ITokenStore
{
    Task<string?> GetAsync();
    Task SaveAsync(string token);
    Task ClearAsync();
}
`

## AccountService

实现账号密码/短信验证码登录、会话恢复：

`csharp
public class AccountService : IAccountService
{
    private readonly LauncherApiClient _api;
    private readonly HttpClient _http;
    private readonly ITokenStore _tokenStore;
    private readonly BootstrapContext _bootstrap;
    private readonly StateSignal<UserInfo?> _user;
}
`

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

`csharp
public class GameSelectionService : IGameSelectionService
{
    private readonly StateSignal<Game?> _current;
    private readonly StateSignal<IReadOnlyList<Game>> _order;
}
`

- 当前选中游戏持久化到 ISettingsService
- 游戏顺序通过 ReorderGesture 拖拽排序，持久化到 LauncherSettings.GameOrder
- Current 流驱动 GameHomeViewModel 的内容加载