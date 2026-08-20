# 编排层

## 概述

编排层协调下载、安装、校验、预下载等操作，通过主按钮和预下载服务向 UI 暴露统一状态。

## PrimaryActionViewModel

主按钮是游戏主页右下角的核心交互入口，状态由 PrimaryActionViewModel 管理：

`
未安装 → 下载
下载中 → 进度条 + 暂停
已安装 → 启动
更新中 → 更新进度
校验中 → 校验进度
渠道切换中 → 切换进度
`

**实现：**
- 监听 IGameActionService 的状态流
- 合成 Label、Readout、Ratio、IsIndeterminate、Menu 等 UI 属性
- 响应用户点击（下载/暂停/启动/取消）

## DownloadHost

管理所有下载任务的总预算：

`csharp
public class DownloadHost
{
    public void BindSettings(ISettingsService settings);
    public void Add(IDownloadTask task);
    public void Remove(IDownloadTask task);
}
`

- BindSettings 把 MaxParallelDownloads 和 DownloadSpeedLimit 接入所有下载器
- 实时约束运行中和后续创建的传输
- 使用 TokenBucket 实现精确限速

## DownloadEngine

分块下载引擎 (IDownloadEngine)：

- 分块并发下载
- 断点续传（ResumeState）
- 限速（TokenBucket + DownloadTransferBudget）
- 进度报告（ProgressPump → IObservable<DownloadProgress>）

## 完整性校验

IntegrityService 实现游戏文件的完整性校验：

- 通过 IGameActionService 的共享进度流同步到主按钮
- 支持独立校验和渠道切换中的校验
- 校验结果通过 IIntegrityService 暴露

## 预下载

PreDownloadService 在游戏更新正式发布前提前下载加密分卷：

- 只保存加密分卷，不解密
- 正式更新时复用已下载的分卷
- 状态通过 IPreDownloadService 暴露

## 游戏更新

GameActionService 协调游戏安装和更新：

- 内容解析保留正式 patch 和 pre_patch 分卷元数据
- 支持 v2 更新格式：SharpCompress 解压 WinZip AES-256 加密分卷
- 解析 patch.json 和加密 erify_files
- 托管应用无压缩/zlib HDIFFSF20 补丁
- 补丁不支持的格式或校验失败时回退到完整文件 CDN
- 事务日志（InstallJournal）先于文件位移持久化
- installed_files.json 与游戏文件一同回滚