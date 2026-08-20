# API 客户端

## 概述

LauncherApiClient 是启动器与生产 HTTP API 的通信层。所有 API 调用必须使用 JsonSerializerContext 源生成进行 JSON 序列化/反序列化。

## HttpClient

`csharp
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
`

配置：
- SocketsHttpHandler（非 NativeHttpHandler，兼容托管 HTTP 栈）
- 自动解压缩（DecompressionMethods.All）
- 连接池：MaxConnectionsPerServer = 8，PooledConnectionLifetime = 2min
- 连接超时：10s
- Cookie 禁用（UseCookies = false）

## JSON 源生成

项目使用 System.Text.Json 的源生成器，所有 DTO 必须通过 JsonSerializerContext 序列化：

`csharp
[JsonSerializable(typeof(LauncherResponse))]
[JsonSerializable(typeof(GameContent))]
internal partial class LauncherJsonContext : JsonSerializerContext { }
`

禁止使用 JsonSerializer.Deserialize<T>() 反射路径。

## LauncherApiOptions

`csharp
public class LauncherApiOptions
{
    public Uri BaseAddress { get; }
    public string UserAgent { get; }
    public static LauncherApiOptions Default { get; }
}
`

## 响应缓存

DiskResponseCache 实现 IResponseCache，对 API 响应进行分层磁盘缓存：

- 缓存键基于请求 URL 和参数
- 支持新鲜期和容量管理
- 与 MediaFileCache 独立（媒体文件另有专门的缓存层）

## 内容服务

IContentService 加载游戏主页内容：

`csharp
public interface IContentService
{
    Task<MainContent?> LoadAsync(string appCode, CancellationToken ct);
    IObservable<MainContent> Updates { get; }
}
`

- LoadAsync 从 API 获取指定 AppCode 的主页内容（背景、公告、轮播、热点等）
- Updates 携带 AppCode 与内容，用于接收缓存命中后的后台刷新