# API 客户端与响应缓存

## 1. HTTP 客户端与区域配置

- **`LauncherHttpClientFactory`**（[HyperSDK/Api/LauncherHttpClientFactory.cs](../../HyperSDK/Api/LauncherHttpClientFactory.cs)）：
  - `Create(LauncherApiOptions? options = null, bool allowAutoRedirect = true)` 与 `CreateHandler(bool allowAutoRedirect = true)`。
  - 统一配置 `BaseAddress`、`User-Agent`、连接池空闲超时（1 分钟）、多路 HTTP/2 连接（`EnableMultipleHttp2Connections = true`）与重定向策略；账号登录与换码客户端显式传 `allowAutoRedirect: false`。
- **`LauncherApiOptions`**（`public sealed record`）：
  - 预设国服基址 `ChinaBaseAddress`（`https://launcher.hypergryph.com`）与国际服基址 `GlobalBaseAddress`（`https://launcher.gryphline.com`）。
  - 包含 `Region`（`LauncherRegion`）、`Language`、`Channel`、`SubChannel`、`DeviceId`、`RequestTimeout`（30s）、`MaxRetryAttempts`（2）、`RetryBaseDelay`（500ms）、`RetryMaxDelay`（8s）、`CacheTimeToLive`（7 天），并提供 `ForRegion(LauncherRegion)` 与 `CommonRequest(string appCode)`。

---

## 2. 源生成 JSON 上下文（零反射）

项目禁用反射序列化（`JsonSerializerIsReflectionEnabledByDefault=false`），各模块维护独立的 `JsonSerializerContext`：

| 上下文 | 位置 | 覆盖范围 |
| :--- | :--- | :--- |
| `ApiJsonContext` | `HyperSDK/Api/ApiJsonContext.cs` | `BatchProxyRequest/Response`、`ApiErrorEnvelope`、`GetKanbanResponse`、`GetGameAccountListResponse`、`GamePurchaseStatus`、`GetSurveyPotResponse` |
| `HardwareRulesJsonContext` | `HyperSDK/Api/LauncherHardwareRulesClient.cs` | 远端显卡驱动与 Intel 微代码检测规则 |
| `GameContentJsonContext` | `HyperSDK/Content/GameContentJsonContext.cs` | 原生 `batch_proxy` 请求/响应与清单条目 `ManifestEntry` |
| `ContentJsonContext` | `HyperSDK/Content/ContentJsonContext.cs` | `DiskResponseCache` 磁盘缓存包络 `CacheFile` |
| `HyperSdkJsonContext` | `HyperSDK/Models/HyperSdkJsonContext.cs` | SDK 公共模型 |
| `StorageJsonContext` | `HyperSDK/Storage/StorageJsonContext.cs` | `SettingsDocument`、`LauncherSettings`、`GameSettings`、`GameInjectionSettings` |
| `InstallJsonContext` / `OfficialSdkJsonContext` / `GameUninstallJsonContext` | `HyperSDK/Install/` | 安装、官方 `download_sdk_config` 与卸载组件配置 |
| `EndfieldMetadataJsonContext` | `HyperSDK/Games/EndfieldLauncherMetadata.cs` | `U8Data/config/Launcher.meta` |
| `McpToolJsonContext` | `HyperSDK.Mcp/McpToolJsonContext.cs` | MCP 共享工具结果 |

---

## 3. 核心接口客户端

- **`LauncherApiClient`**（[HyperSDK/Api/LauncherApiClient.cs](../../HyperSDK/Api/LauncherApiClient.cs)）：
  - Web 内容批量代理：`POST /api/proxy/web/batch_proxy`（主页 6 项内容与 `GetGameImagesAsync` 批量 `game_image`；支持 `includeIdentity: false` 匿名预取）。
  - 原生批量代理：`SendNativeBatchAsync`（`POST /api/proxy/batch_proxy`，如 `uninstall_config`、`get_protocol`）。
  - 账号/游戏专用接口：`/api/game/get_kanban`（角色看板）、`/api/game/get_game_account_list`（角色列表）、`/api/game/get_survey_pot`（问卷红点）、`/api/game/get_paid_info`（买断资格）。
- **`LauncherHardwareRulesClient`**（[HyperSDK/Api/LauncherHardwareRulesClient.cs](../../HyperSDK/Api/LauncherHardwareRulesClient.cs)）：
  - 匿名拉取 `https://game-config.hypergryph.com/api/remote_config/103/prod/default/Windows/` 下的显卡驱动与 Intel 微代码检测开关（2 秒超时截止）。
- **`LiveGameContentResolver`**（[HyperSDK/Content/LiveGameContentResolver.cs](../../HyperSDK/Content/LiveGameContentResolver.cs)）：
  - 调用原生 `POST /api/proxy/batch_proxy`，支持国服与国际服（`KnownGames.PublisherAppCode`），解析 `GetInstallAsync`、`CheckUpdateAsync`、`CheckPreDownloadAsync`（返回 `closed record PreDownloadPlan`：`Available` / `Expired` / `Unavailable`）与 `GetManifestAsync`（按 `AppCode + InstallPath + GameFilesMd5 + Url` 缓存解密后的 `GameManifest`）；内存 `_builds` 缓存键包含规范 `appcode`、当前版本、目标路径、渠道、子渠道与发行方。

---

## 4. `IResponseCache`、`DiskResponseCache` 与 `ContentService`

- **语义缓存键（`ResponseCacheKeys`，`HyperSDK/Api/ResponseCache.cs`）**：
  - 主页缓存键形如 `main_{AppCode}+{Language}+{SubChannel}`（非标准 6 项集合时附加 kind 列表）；批量封面/背景键形如 `game_image_list+{appCodes}+{Language}+{SubChannel}`。
  - `ResponseCache`（纯内存）与 `DiskResponseCache` 均使用原子 `TryRemove(KeyValuePair.Create(key, entry))` 避免并发淘汰误删新值。
- **`DiskResponseCache`**（[HyperSDK/Content/DiskResponseCache.cs](../../HyperSDK/Content/DiskResponseCache.cs)）：
  - 内存 + 磁盘两级缓存，磁盘位于 `<DataDirectory>\cache\api`，文件名格式 `<sanitized-stem>.<sha256-8byte-hex>.json`。
  - 按 TTL 过期（默认 `DefaultTimeToLive = 7 天`，边界时间戳做安全范围校验），无固定容量上限；通过唯一 `.tmp` 原子替换落盘，读盘命中后经 `GetOrAdd` 回填内存，并通过 `DirectorySize.MeasureAsync` 统计占用。
- **`ContentService`**（[HyperSDK/Content/ContentService.cs](../../HyperSDK/Content/ContentService.cs)）：
  - 实现 `IContentService`，支持国服 + 可选国际服双 `LauncherApiClient` 路由。
  - `Updates` 发布 `ContentUpdate(AppCode, Language, Content, Publisher)`，首载优先读 7 天缓存，前台再验证带 30 秒节流，预取具备 5 分钟新鲜期；仅成功解析的批次写入缓存，旧游戏/旧语言结果不会覆盖当前页面。
