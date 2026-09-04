# 媒体缓存

> 核对日期：2026-09-02。媒体缓存只服务实际渲染字段，不是游戏下载缓存，也不保存账号或更新签名。

## 概述

MediaFileCache 是媒体文件的磁盘缓存层，管理图片和视频的下载、存储、淘汰和生命周期。

## 架构

```csharp
public class MediaFileCache : IDisposable
{
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<CacheKey, Lazy<Task<string?>>> _downloads;
    private readonly SemaphoreSlim _imageEviction;
    private readonly SemaphoreSlim _videoEviction;
    private readonly Lock _commitGate;
    private readonly Lock _stateGate;
}
```
## 缓存策略

| 参数 | 图片 | 视频 |
|------|------|------|
| 存储路径 | Cache/Media/Images | Cache/Media/Videos |
| 软预算 | 256 MiB | 512 MiB |
| 新鲜期 | 30 天 | 30 天 |
| 文件身份 | URL SHA-256 | URL SHA-256 |

## 下载流程

```csharp
public async Task<string?> GetAsync(string url, MediaCacheKind kind, CancellationToken ct)
{
    // 1. 校验 URL（仅 HTTP/HTTPS 绝对 URL）
    var canonicalUrl = ValidateAndCanonicalizeUrl(url);

    // 2. 检查已有缓存
    if (IsFresh(path)) { Touch(path); return path; }

    // 3. 启动下载（去重：同一 URL 不重复下载）
    var shared = StartDownload(key, path);

    // 4. 等待下载完成
    return await shared.WaitAsync(ct);
}
```
下载流程：
1. SendAsync 发送 HTTP GET 请求
2. ValidateResponse 检查 Content-Length（空响应、超限拒绝）
3. 流式写入临时文件（81_920 字节缓冲）
4. 原子替换：File.Move(temporary, final)
5. 触发 EvictFiles 按 LRU 淘汰超预算文件

## 内存下载

GetBytesAsync 直接将媒体下载到内存（不落盘），用于清除缓存后本次会话内循环播放：

```csharp
public async Task<byte[]?> GetBytesAsync(string url, MediaCacheKind kind, CancellationToken ct)
{
    // 与 GetAsync 相同的校验和响应检查
    // 使用 MemoryStream 替代 FileStream
    // 返回 byte[] 而非文件路径
}
```
## 并发控制

- **下载去重**：ConcurrentDictionary<CacheKey, Lazy<Task<string?>>> 确保同一 URL 不重复下载
- **淘汰锁**：SemaphoreSlim 保护图片/视频淘汰操作
- **提交锁**：Lock 保护文件提交的原子性

## 生命周期

- Clearing 事件：清除缓存前通知（ResetCachedVideoSource 监听到此事件）
- Dispose：取消所有进行中的下载，释放 HttpClient

## 容量管理

- 启动时无保护收敛（EvictFiles 直接淘汰）
- 运行期刚交付的路径保留 1 分钟淘汰保护
- 并发突发可暂时超预算

## 响应缓存

DiskResponseCache 对 API 响应进行缓存，与 MediaFileCache 独立：

- 缓存键：基于请求 URL 和参数
- 容量管理：基于新鲜期和文件大小
- 与 MediaFileCache 共享 BootstrapContext 数据目录

## 代次与提交

每个媒体下载使用 URL SHA-256 作为身份，并在同目录生成唯一临时文件。清理或新一轮刷新会推进缓存代次并取消旧任务；
旧任务即使稍后完成，也不能越过代次检查重新提交。文件提交采用同卷原子替换，空响应、错误内容类型和超过单文件上限的
响应直接丢弃。

## UI 使用边界

主背景、轮播、热点、公告侧栏和动态视频按需读取缓存。视频首次未命中时先在线播放并后台缓存，只有在 `MediaEnded` 循环
边界才切换到本地文件或内存源，避免播放中途跳回开头。清理下载缓存不会清理媒体缓存；设置页的全量清理才会同时处理接口、
媒体和游戏下载暂存。
