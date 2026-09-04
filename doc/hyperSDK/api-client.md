# API 客户端

> 核对日期：2026-09-02。生产游戏更新请求使用 `POST /api/proxy/batch_proxy`，不是直接拼接旧的 `get_latest` URL。

## 概述

LauncherApiClient 是启动器与生产 HTTP API 的通信层。所有 API 调用必须使用 JsonSerializerContext 源生成进行 JSON 序列化/反序列化。

## HttpClient

```csharp
public static class LauncherHttpClientFactory
{
    public static HttpClient Create(LauncherApiOptions? options = null)
    {
        return new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }
}
```
配置：
- SocketsHttpHandler（非 NativeHttpHandler，兼容托管 HTTP 栈）
- 自动解压缩（DecompressionMethods.All）
- 连接池：MaxConnectionsPerServer = 8，PooledConnectionLifetime = 2min
- 连接超时：10s
- Cookie 禁用（UseCookies = false）

## JSON 源生成

项目使用 System.Text.Json 的源生成器，所有 DTO 必须通过 JsonSerializerContext 序列化：

```csharp
[JsonSerializable(typeof(LauncherResponse))]
[JsonSerializable(typeof(GameContent))]
internal partial class LauncherJsonContext : JsonSerializerContext { }
```
禁止使用 JsonSerializer.Deserialize<T>() 反射路径。

## LauncherApiOptions

```csharp
public class LauncherApiOptions
{
    public Uri BaseAddress { get; }
    public string UserAgent { get; }
    public static LauncherApiOptions Default { get; }
}
```
## 响应缓存

DiskResponseCache 实现 IResponseCache，对 API 响应进行分层磁盘缓存：

- 缓存键基于请求 URL 和参数
- 支持新鲜期和容量管理
- 与 MediaFileCache 独立（媒体文件另有专门的缓存层）

## 内容服务

IContentService 加载游戏主页内容：

```csharp
public interface IContentService
{
    Task<MainContent?> LoadAsync(string appCode, CancellationToken ct);
    IObservable<MainContent> Updates { get; }
}
```
- LoadAsync 从 API 获取指定 AppCode 的主页内容（背景、公告、轮播、热点等）
- Updates 携带 AppCode 与内容，用于接收缓存命中后的后台刷新

## 游戏内容请求

`LiveGameContentResolver` 为每个游戏保存 UUID、AppCode、安装版本和请求上下文。请求体中的 `version` 必须是本地已安装
版本；为空时服务端通常只返回完整包，不返回正式 patch。渠道配置来自加密 `config.ini`，并覆盖默认的 `channel/sub_channel`。
响应中的 `pkg.file_path` 用于完整清单和完整文件 CDN，`patch.url` 是正式普通 ZIP，`patch.patches[]` 是可供预下载复用的
加密分卷，`cd_key` 只在正式期发布并用于解密这些缓存，patch/verify 元数据也在 `patch` 中；`pre_patch` 保存无密码预下载
分卷。签名 URL 只在短时缓存期限内有效，正式开始前会刷新响应，不把带 `auth_key` 的 URL 写入长期设置。

## 响应缓存边界

接口响应缓存与媒体文件缓存完全分离。缓存键必须包含 AppCode、渠道和请求版本，避免同一游戏不同渠道或不同历史版本
复用错误响应。主页后台刷新通过 `IContentService.Updates` 同时携带 AppCode 和内容，ViewModel 会再次核对当前选择后才应用。
