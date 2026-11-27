using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Download;
using HyperSDK.Games;
using HyperSDK.Models;
using HyperSDK.Install;
using HyperSDK.Orchestration;

namespace HyperSDK.Content;

public sealed record GameBuild
{
    public required string AppCode { get; init; }

    public required GetLatestGameResponse Response { get; init; }

    internal string? OfficialCacheId { get; init; }

    public GameUpdateStatus UpdateStatus { get; init; }

    public required DateTimeOffset FetchedAt { get; init; }

    public DateTimeOffset? SignedUrlsIssuedAt { get; init; }

    public required DateTimeOffset StaleAt { get; init; }

    public bool IsStale(DateTimeOffset now) => now >= StaleAt;
}

/// <summary>
/// 解析官方 get_latest 响应、带时效的签名 URL 与游戏文件清单，为安装、更新、校验和渠道切换提供同一数据源。
/// </summary>
public sealed class LiveGameContentResolver : IGameContentResolver
{

    public const string BatchProxyPath = "/api/proxy/batch_proxy";

    public const string GetLatestGameKind = "get_latest_game";

    public const string GameFilesName = "game_files";

    private static readonly TimeSpan MaxBuildLifetime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan MinBuildLifetime = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan AssumedSignatureLifetime = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan SignatureSafetyMargin = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(90);

    private static readonly MediaTypeHeaderValue JsonContentType = new("application/json");

    private readonly HttpClient _http;
    private readonly IGameCatalogService? _catalog;
    private readonly IGameRegistry? _registry;
    private readonly LauncherApiOptions _options;
    private readonly BootstrapContext? _bootstrap;
    private readonly ITelemetry? _telemetry;
    private readonly ISettingsService? _settings;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _appCodes = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, GameBuild> _builds = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, TaskCompletionSource<GameBuild?>> _inFlight = [with(StringComparer.Ordinal)];

    private readonly Dictionary<string, GameManifest> _manifests = [with(StringComparer.Ordinal)];

    private long _seq;

    public LiveGameContentResolver(
        HttpClient httpClient,
        IGameCatalogService? catalog = null,
        IGameRegistry? registry = null,
        LauncherApiOptions? options = null,
        BootstrapContext? bootstrap = null,
        ITelemetry? telemetry = null,
        ISettingsService? settings = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        _http = httpClient;
        _catalog = catalog;
        _registry = registry;
        _options = options ?? LauncherApiOptions.Default;
        _bootstrap = bootstrap;
        _telemetry = telemetry;
        _settings = settings;
    }

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public void MapAppCode(string identifier, string appCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(appCode);

        var key = CanonicalAppCode(identifier);
        lock (_gate) _appCodes[key] = appCode.Trim();
    }

    public void Invalidate(string appCode)
    {
        appCode = CanonicalAppCode(appCode);
        lock (_gate)
        {
            var prefix = appCode + '\0';
            foreach (var key in _builds.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _builds.Remove(key);
            foreach (var key in _inFlight.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
                _inFlight.Remove(key);
            _manifests.Clear();
        }
    }

    public async Task<GameVersionInfo?> GetLatestAsync(string appCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appCode)) return null;

        appCode = CanonicalAppCode(appCode);

        var build = await GetBuildAsync(appCode, forceRefresh: false, cancellationToken).ConfigureAwait(false);
        return build is null ? null : ToVersionInfo(build);
    }

    public async Task<GameUpdateStatus> CheckUpdateAsync(
        string appCode, string installedVersion, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installedVersion)) return GameUpdateStatus.Unknown;
        var build = await GetBuildAsync(appCode, forceRefresh: false, cancellationToken, installedVersion.Trim())
            .ConfigureAwait(false);
        return build?.UpdateStatus ?? GameUpdateStatus.Unknown;
    }

    public async Task<GameVersionInfo?> GetInstallAsync(
        string appCode, string destination, CancellationToken cancellationToken = default)
    {
        var build = await GetBuildAsync(appCode, forceRefresh: false, cancellationToken, "", destination)
            .ConfigureAwait(false);
        return build is null ? null : ToVersionInfo(build);
    }

    internal Task<GameBuild?> GetUpdateBuildAsync(
        string appCode, string destination, GameConfigIni source, CancellationToken cancellationToken) =>
        GetBuildAsync(appCode, forceRefresh: false, cancellationToken, source.Version, destination, source);

    public async Task<GameVersionInfo?> GetPreDownloadAsync(
        string appCode,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default) =>
        await ReadPreDownloadPlanAsync(appCode, forceRefresh, cancellationToken).ConfigureAwait(false)
            is PreDownloadPlan.Available(var version) ? version : null;

    public Task<PreDownloadPlan> CheckPreDownloadAsync(string appCode, CancellationToken cancellationToken = default) =>
        ReadPreDownloadPlanAsync(appCode, forceRefresh: true, cancellationToken);

    private async Task<PreDownloadPlan> ReadPreDownloadPlanAsync(
        string appCode, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appCode)) return new PreDownloadPlan.Unavailable();

        appCode = CanonicalAppCode(appCode);

        var build = await GetBuildAsync(appCode, forceRefresh, cancellationToken).ConfigureAwait(false);
        if (build is null) return new PreDownloadPlan.Unavailable();

        var pre = build.Response.PrePatch;
        var version = Trimmed(pre?.Version);
        if (version is null && pre?.Patches is null or { Count: 0 } &&
            build.UpdateStatus is GameUpdateStatus.Current or GameUpdateStatus.UpdateAvailable)
            return new PreDownloadPlan.Expired();

        var sourceVersion = Trimmed(build.Response.RequestVersion);
        if (pre is null || version is null || sourceVersion is null) return new PreDownloadPlan.Unavailable();

        if (!TryArchiveParts(pre.Patches, out var parts)) return new PreDownloadPlan.Unavailable();

        if (!TryFileUrlPrefix(pre.FilePath, out var prefix) &&
            !TryFileUrlPrefix(build.Response.Package?.FilePath, out prefix))
        {
            // v2 预下载只消费分卷；FileUrlPrefix 在该分支不会用于逐文件下载。
            prefix = new Uri(parts[0].Url, ".");
        }

        return new PreDownloadPlan.Available(new GameVersionInfo
        {
            AppCode = appCode,
            Version = version,
            OfficialCacheId = build.OfficialCacheId,
            FileUrlPrefix = prefix,
            TotalBytes = parts.Sum(static part => part.Size),
            OfficialPreDownload = new OfficialPreDownloadPackage
            {
                SourceVersion = sourceVersion,
                TargetVersion = version,
                Parts = parts,
            },
            IsPreDownload = true,
        });
    }

    public async Task<GameManifest?> GetManifestAsync(
        GameVersionInfo version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(version);

        var url = CdnUrlBuilder.Combine(version.FileUrlPrefix, GameFilesName);
        // 不同渠道可能复用同一路径；活动安装路径必须参与身份，避免沿用另一渠道的清单。
        var installPath = _registry?.Find(version.AppCode)?.InstallPath ?? "";
        var cacheKey = version.AppCode + '\0' + installPath + '\0' + version.GameFilesMd5 + '\0' + url.AbsoluteUri;

        lock (_gate)
        {
            if (_manifests.TryGetValue(cacheKey, out var remembered)) return remembered;
        }

        var expectedMd5 = version.GameFilesMd5;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var payload = await GetCdnBytesAsync(url, cancellationToken).ConfigureAwait(false);
            if (payload is null) return null;

            if (!ManifestCrypto.Md5Matches(payload.Value.Span, expectedMd5))
            {
                _telemetry?.Log(
                    TelemetryLevel.Warning,
                    $"[{version.AppCode}] {GameFilesName} hashed to {ManifestCrypto.Md5Hex(payload.Value.Span)}, " +
                    $"expected {expectedMd5} ({payload.Value.Length} B from {url})");
                continue;
            }

            var manifest = ManifestCrypto.TryReadManifest(payload.Value);
            if (manifest is null)
            {
                _telemetry?.Log(
                    TelemetryLevel.Error,
                    $"[{version.AppCode}] {GameFilesName} decrypted to something that is not a manifest.");
                return null;
            }

            if (manifest.Rejected.Count > 0)
            {
                _telemetry?.Log(
                    TelemetryLevel.Warning,
                    $"[{version.AppCode}] {manifest.Rejected.Count} manifest entries were refused as unsafe paths.");
            }

            // 清单里的 game_files 条目可能仍指向打包时的副本。官方以响应中的 game_files_md5 校验清单本身。
            manifest = new GameManifest(manifest.Files, manifest.Rejected, new ManifestFile
            {
                Path = GameFilesName,
                Size = payload.Value.Length,
                Md5 = expectedMd5 ?? ManifestCrypto.Md5Hex(payload.Value.Span),
                Section = ManifestSection.Move,
            })
            {
                OfficialBytes = payload.Value,
            };

            Remember(cacheKey, manifest);
            return manifest;
        }

        return null;
    }

    public Task<GameBuild?> GetBuildAsync(string appCode, CancellationToken cancellationToken = default) =>
        GetBuildAsync(appCode, forceRefresh: false, cancellationToken);

    public Task<GameBuild?> RefreshBuildAsync(string appCode, CancellationToken cancellationToken = default) =>
        GetBuildAsync(appCode, forceRefresh: true, cancellationToken);

    public async Task<GameVersionInfo?> RefreshAsync(
        GameVersionInfo stale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stale);

        var build = await GetBuildAsync(stale.AppCode, forceRefresh: true, cancellationToken).ConfigureAwait(false);
        if (build is null) return null;

        var fresh = ToVersionInfo(build);
        if (fresh is null) return null;

        return string.Equals(fresh.Version, stale.Version, StringComparison.Ordinal) ? fresh : null;
    }

    public string? AppCodeFor(string appCode)
    {
        appCode = CanonicalAppCode(appCode);
        lock (_gate)
        {
            if (_appCodes.TryGetValue(appCode, out var pinned)) return pinned;
        }

        return _catalog is null ? Trimmed(appCode) : Trimmed(_catalog.Find(appCode)?.AppCode);
    }

    private Task<GameBuild?> GetBuildAsync(
        string appCode, bool forceRefresh, CancellationToken cancellationToken, string? requestedVersion = null,
        string? installDestination = null, GameConfigIni? source = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var canonical = CanonicalAppCode(appCode);
        var installed = installDestination is null ? _registry?.Find(canonical) ?? _registry?.Find(appCode) : null;
        var installedVersion = requestedVersion ?? Trimmed(installed?.Version) ?? "";
        var destination = installDestination ?? installed?.InstallPath ?? (_settings is null ? null :
            InstallLocations.Resolve(_catalog?.Find(canonical) ?? new Game { AppCode = canonical }, settings: _settings));
        // 同一 appcode 的不同渠道安装必须拥有独立缓存身份，否则切换活动路径后会复用旧渠道响应。
        var channel = source?.Channel ?? installed?.Channel;
        var subChannel = source?.SubChannel ?? installed?.SubChannel;
        var publisher = installed is null && source is null ? _settings?.Launcher.Publisher : null;
        if (publisher == LauncherRegion.Global && KnownGames.ByAppCode(canonical) is { GlobalAppCode: null })
            return Task.FromResult<GameBuild?>(null);
        var cacheKey = $"{canonical}\0{installedVersion}\0{destination}\0{channel}\0{subChannel}\0{publisher}";
        TaskCompletionSource<GameBuild?> pending;

        lock (_gate)
        {
            if (!forceRefresh &&
                _builds.TryGetValue(cacheKey, out var cached) &&
                !cached.IsStale(Clock()))
            {
                return Task.FromResult<GameBuild?>(cached);
            }

            if (_inFlight.TryGetValue(cacheKey, out var running)) return running.Task.WaitAsync(cancellationToken);

            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlight.Add(cacheKey, pending);
        }

        _ = CompleteBuildAsync(canonical, installedVersion, destination, installed, source, publisher, cacheKey, pending);
        return pending.Task.WaitAsync(cancellationToken);
    }

    private async Task CompleteBuildAsync(
        string appCode, string version, string? destination, InstalledGame? installed, GameConfigIni? source,
        LauncherRegion? publisher, string cacheKey,
        TaskCompletionSource<GameBuild?> pending)
    {
        try
        {
            // 每个调用方只取消自己的等待。共享请求由 HTTP 超时和重试上限约束。
            var build = await FetchBuildAsync(appCode, version, destination, installed, source, publisher, CancellationToken.None)
                .ConfigureAwait(false);
            lock (_gate)
            {
                if (_inFlight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, pending) && build is not null)
                    _builds[cacheKey] = build;
            }
            pending.SetResult(build);
        }
        catch (OperationCanceledException)
        {
            pending.SetResult(null);
        }
        catch (Exception ex)
        {
            pending.SetException(ex);
        }
        finally
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, pending))
                {
                    _inFlight.Remove(cacheKey);
                }
            }
        }
    }

    private async Task<GameBuild?> FetchBuildAsync(
        string appCode,
        string installedVersion,
        string? destination,
        InstalledGame? installed,
        GameConfigIni? source,
        LauncherRegion? publisher,
        CancellationToken cancellationToken)
    {
        var resolvedAppCode = AppCodeFor(appCode);
        if (resolvedAppCode is null)
        {
            _telemetry?.Log(
                TelemetryLevel.Warning,
                $"[{appCode}] no app code: the catalogue has no Game.AppCode for it and nothing was pinned.");
            return null;
        }

        var requestContext = await ResolveRequestContextAsync(destination, installed, source, publisher, cancellationToken)
            .ConfigureAwait(false);
        if (requestContext.Options.Region == LauncherRegion.Global)
            resolvedAppCode = KnownGames.PublisherAppCode(resolvedAppCode, LauncherRegion.Global) ?? resolvedAppCode;
        var response = await AskAsync(resolvedAppCode, installedVersion, requestContext, cancellationToken).ConfigureAwait(false);
        // 空版本补查只用于补齐文件清单，不能替代已安装版本的更新判定。
        var updateStatus = installedVersion.Length > 0 &&
            (Trimmed(response?.RequestVersion) is not { } echoedVersion || echoedVersion == installedVersion)
            ? response?.Action switch
            {
                0 => GameUpdateStatus.Current,
                > 0 => GameUpdateStatus.UpdateAvailable,
                _ => GameUpdateStatus.Unknown,
            }
            : GameUpdateStatus.Unknown;

        if (response is not null && installedVersion.Length > 0 && !HasFileTree(response))
        {
            _telemetry?.Log(
                TelemetryLevel.Info,
                $"[{appCode}] the answer for installed version {installedVersion} carried no file tree; re-asking as uninstalled.");
            var full = await AskAsync(resolvedAppCode, "", requestContext, cancellationToken).ConfigureAwait(false);
            var targetVersion = Trimmed(response.Version) ?? Trimmed(response.ClientVersion) ??
                                (updateStatus == GameUpdateStatus.Current ? installedVersion : null);
            var fullVersion = Trimmed(full?.Version) ?? Trimmed(full?.ClientVersion);
            if (HasFileTree(full) && fullVersion is not null && (targetVersion is null || targetVersion == fullVersion))
            {
                // 空版本响应只补全量文件树。源版本专用的分卷、密码以及开放状态始终来自原请求。
                response = response with { Package = full!.Package, Version = fullVersion };
            }
        }

        if (response is null) return null;

        var now = Clock();
        var issuedAt = OldestSignature(response);
        return new GameBuild
        {
            AppCode = resolvedAppCode,
            Response = response,
            OfficialCacheId = GameConfigReader.DeriveUuid(resolvedAppCode, requestContext.Options.EffectiveChannel,
                requestContext.Options.Region == LauncherRegion.Global ? "sg" : "cn"),
            UpdateStatus = updateStatus,
            FetchedAt = now,
            SignedUrlsIssuedAt = issuedAt,
            StaleAt = StaleAtFor(now, issuedAt),
        };

    }

    private async Task<GetLatestGameResponse?> AskAsync(
        string appCode,
        string installedVersion,
        RequestContext requestContext,
        CancellationToken cancellationToken)
    {
        var envelope = new NativeProxyEnvelope
        {
            Seq = Interlocked.Increment(ref _seq).ToString(CultureInfo.InvariantCulture),
            ProxyRequests =
            [
                new NativeProxyRequest
                {
                    Kind = GetLatestGameKind,
                    GetLatestGame = new GetLatestGameRequest
                    {
                        AppCode = appCode,
                        Channel = requestContext.Options.EffectiveChannel,
                        SubChannel = requestContext.Options.EffectiveSubChannel,
                        Version = installedVersion,
                        DiskType = requestContext.DiskType,

                        LauncherAppCode = requestContext.Bootstrap?.AppCode ?? "",
                        LauncherSubChannel = requestContext.Bootstrap?.SubChannel ??
                                             requestContext.Options.EffectiveSubChannel,
                    },
                },
            ],
        };

        var body = JsonSerializer.Serialize(envelope, GameContentJsonContext.Default.NativeProxyEnvelope);
        var json = await PostAsync(BatchProxyPath, body, requestContext.Options, cancellationToken).ConfigureAwait(false);
        if (json is null) return null;

        try
        {
            var parsed = JsonSerializer.Deserialize(json, GameContentJsonContext.Default.NativeProxyResponseEnvelope);
            return parsed?.LatestGame;
        }
        catch (JsonException ex)
        {
            _telemetry?.Log(TelemetryLevel.Error, $"{BatchProxyPath} returned a body that is not JSON.", ex);
            return null;
        }
    }

    private async Task<RequestContext> ResolveRequestContextAsync(
        string? destination,
        InstalledGame? install,
        GameConfigIni? source,
        LauncherRegion? publisher,
        CancellationToken cancellationToken)
    {
        var options = _options;
        var bootstrap = _bootstrap;
        if (publisher is { } selected && options.Region != selected)
        {
            var publisherChannel = selected == LauncherRegion.Global ? GameChannel.Gryphline : GameChannel.Official;
            var regionOptions = LauncherApiOptions.ForRegion(selected);
            options = options with
            {
                Region = selected,
                BaseAddress = regionOptions.BaseAddress,
                Language = regionOptions.Language,
                Channel = publisherChannel.Channel,
                SubChannel = publisherChannel.SubChannel,
            };
            bootstrap = (bootstrap ?? new BootstrapContext()) with
            {
                AppCode = publisherChannel.LauncherAppCode,
                SubChannel = publisherChannel.LauncherSubChannel,
                Region = selected,
            };
        }
        if (string.IsNullOrWhiteSpace(destination)) return new RequestContext(options, bootstrap);

        // 官方的 0 是 SSD，1 是机械盘及无法识别的卷。
        var diskType = StorageMedia.IsSolidState(destination) ? 0 : 1;
        var config = source ?? (install is null ? null :
            await GameConfigReader.TryReadAsync(destination, cancellationToken).ConfigureAwait(false));
        var channelId = config?.Channel ?? install?.Channel;
        var subChannel = config?.SubChannel ?? install?.SubChannel;
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(subChannel))
            return new RequestContext(options, bootstrap, diskType);

        var channel = GameChannel.Find(channelId, subChannel);
        if (channel is not null && channel.Region != options.Region)
        {
            var regionOptions = LauncherApiOptions.ForRegion(channel.Region);
            options = options with
            {
                Region = regionOptions.Region,
                BaseAddress = regionOptions.BaseAddress,
                Language = regionOptions.Language,
            };
        }

        options = options with
        {
            Channel = channelId,
            SubChannel = subChannel,
        };
        bootstrap = (bootstrap ?? new BootstrapContext()) with
        {
            AppCode = channel?.LauncherAppCode ?? bootstrap?.AppCode ?? "",
            SubChannel = channel?.LauncherSubChannel ?? subChannel,
            Region = options.Region,
        };
        return new RequestContext(options, bootstrap, diskType);
    }

    public GameVersionInfo? ToVersionInfo(GameBuild build)
    {
        ArgumentNullException.ThrowIfNull(build);
        var response = build.Response;
        var version = Trimmed(response.Version) ?? Trimmed(response.ClientVersion);
        if (version is null) return null;

        if (!TryFileUrlPrefix(response.Package?.FilePath, out var prefix))
        {
            _telemetry?.Log(
                TelemetryLevel.Warning,
                $"[{build.AppCode}] version {version} is offered with no usable pkg.file_path.");
            return null;
        }

        IReadOnlyList<PackageEntry>? packages = null;
        if (TryFullInstallParts(response.Package, out var packageParts))
        {
            packages = [.. packageParts
                .Select(static part => new PackageEntry
                {
                    Path = part.FileName,
                    Url = part.Url,
                    Md5 = part.Md5,
                    Size = part.Size,
                })];
        }

        return new GameVersionInfo
        {
            AppCode = build.AppCode,
            Version = version,
            OfficialCacheId = build.OfficialCacheId,
            GameFilesMd5 = NormalisedMd5(response.Package?.GameFilesMd5),

            Packages = packages,
            Patches = null,
            PatchUrlPrefix = null,
            OfficialPatch = TryOfficialPatch(response, version),
            Branch = null,

            FileUrlPrefix = prefix,

            TotalBytes = response.Package?.TotalSize ?? 0,

            IsPreDownload = false,
        };
    }

    private static bool TryFullInstallParts(
        GamePackageInfo? package,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyList<OfficialArchivePart>? parts)
    {
        if (package is null)
        {
            parts = null;
            return false;
        }

        if (TryArchiveParts(package.Packs, out parts)) return true;

        parts = null;
        if (!TryHttpUri(package.Url, out var url) ||
            package.PackageSize <= 0 ||
            NormalisedMd5(package.Md5) is not { } md5)
        {
            return false;
        }

        var fileName = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        parts =
        [
            new OfficialArchivePart
            {
                Url = url,
                FileName = fileName,
                Size = package.PackageSize,
                Md5 = md5,
            },
        ];
        return true;
    }

    private static bool HasFileTree(GetLatestGameResponse? response) =>
        TryFileUrlPrefix(response?.Package?.FilePath, out _);

    private static bool TryFileUrlPrefix(
        string? filePath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? prefix)
    {
        prefix = null;

        var trimmed = Trimmed(filePath);
        if (trimmed is null) return false;

        var normalised = trimmed.TrimEnd('/') + "/";
        if (!Uri.TryCreate(normalised, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;

        prefix = uri;
        return true;
    }

    private static OfficialPatchPackage? TryOfficialPatch(GetLatestGameResponse response, string targetVersion)
    {
        var patch = response.Patch;
        var sourceVersion = Trimmed(response.RequestVersion);
        if (patch is null || sourceVersion is null) return null;

        IReadOnlyList<OfficialArchivePart> parts = [];
        OfficialRemoteFile? regularPackage = null;
        if (patch.Patches is { } volumes)
        {
            if (!TryArchiveParts(volumes, out var parsedParts)) return null;
            parts = parsedParts;
        }
        else if (!TryRegularPatchPackage(patch, out regularPackage)) return null;

        if (!TryRemoteFile(patch.PatchInfoUrl, patch.PatchInfoSize, patch.PatchInfoMd5, out var patchInfo) ||
            !TryRemoteFile(patch.VerifyFilesUrl, patch.VerifyFilesSize, patch.VerifyFilesMd5, out var verifyFiles))
        {
            return null;
        }

        return new OfficialPatchPackage
        {
            SourceVersion = sourceVersion,
            TargetVersion = targetVersion,
            Parts = parts,
            RegularPackage = regularPackage,
            ExpandedSize = patch.TotalSize,
            Password = Trimmed(patch.CdKey),
            PatchInfo = patchInfo,
            VerifyFiles = verifyFiles,
            VerifyCategories = patch.VerifyCategories ?? [],
        };
    }

    private static bool TryRegularPatchPackage(
        GamePatchInfo patch,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OfficialRemoteFile? file)
    {
        file = null;
        if (!TryHttpUri(patch.Url, out var url) ||
            !OfficialStaging.IsLeaf(Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath))) ||
            NormalisedMd5(patch.Md5) is not { } md5)
        {
            return false;
        }

        // 正式响应没有 patches 字段时，package_size 才对应 patch.url。
        file = new OfficialRemoteFile
        {
            Url = url,
            Size = patch.PackageSize > 0 ? patch.PackageSize : -1,
            IsSizeAuthoritative = patch.PackageSize > 0,
            Md5 = md5,
        };
        return true;
    }

    private static bool TryArchiveParts(
        IReadOnlyList<PackInfo>? source,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyList<OfficialArchivePart>? parts)
    {
        parts = null;
        if (source is not { Count: > 0 }) return false;

        var result = new List<OfficialArchivePart>(source.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
        {
            var md5 = NormalisedMd5(item.Md5);
            if (!TryHttpUri(item.Url, out var url) || item.PackageSize <= 0 || md5 is null) return false;

            var fileName = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
            if (!OfficialStaging.IsLeaf(fileName) || !names.Add(fileName))
                return false;

            result.Add(new OfficialArchivePart
            {
                Url = url,
                FileName = fileName,
                Size = item.PackageSize,
                Md5 = md5,
            });
        }

        parts = result;
        return true;
    }

    private static bool TryRemoteFile(
        string? rawUrl,
        long size,
        string? md5,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OfficialRemoteFile? file)
    {
        file = null;
        var normalisedMd5 = NormalisedMd5(md5);
        if (!TryHttpUri(rawUrl, out var url) || size <= 0 || normalisedMd5 is null) return false;

        file = new OfficialRemoteFile
        {
            Url = url,
            Size = size,
            Md5 = normalisedMd5,
        };
        return true;
    }

    private static string? NormalisedMd5(string? value)
    {
        var candidate = Trimmed(value);
        if (candidate is not { Length: 32 }) return null;
        foreach (var c in candidate)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) return null;
        }

        return candidate.ToLowerInvariant();
    }

    private static string CanonicalAppCode(string value) =>
        KnownGames.ByIdentifier(value)?.AppCode ?? value.Trim();

    private static bool TryHttpUri(
        string? value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        var trimmed = Trimmed(value);
        return trimmed is not null &&
               Uri.TryCreate(trimmed, UriKind.Absolute, out uri) &&
               uri.Scheme is "https" or "http";
    }

    private static DateTimeOffset? OldestSignature(GetLatestGameResponse response)
    {
        DateTimeOffset? oldest = null;

        Consider(response.Package?.Packs);
        Consider(response.Patch?.Patches);
        Consider(response.PrePatch?.Patches);
        ConsiderUrl(response.Patch?.Url);

        return oldest;

        void Consider(IReadOnlyList<PackInfo>? parts)
        {
            foreach (var part in parts ?? []) ConsiderUrl(part.Url);
        }

        void ConsiderUrl(string? url)
        {
            if (TryReadAuthKeyIssuedAt(url) is not { } issued) return;
            if (oldest is null || issued < oldest) oldest = issued;
        }
    }

    internal static DateTimeOffset? TryReadAuthKeyIssuedAt(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;

        var start = url.IndexOf("auth_key=", StringComparison.Ordinal);
        if (start < 0) return null;

        var value = url.AsSpan(start + "auth_key=".Length);
        var dash = value.IndexOf('-');
        if (dash <= 0) return null;

        return long.TryParse(value[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    private static DateTimeOffset StaleAtFor(DateTimeOffset now, DateTimeOffset? signedAt)
    {
        var ceiling = now + MaxBuildLifetime;
        if (signedAt is { } issued)
        {
            var safe = issued + AssumedSignatureLifetime - SignatureSafetyMargin;
            if (safe < ceiling) ceiling = safe;
        }

        var floor = now + MinBuildLifetime;
        return ceiling < floor ? floor : ceiling;
    }

    private sealed record RequestContext(LauncherApiOptions Options, BootstrapContext? Bootstrap, int DiskType = 1);

    private void Remember(string cacheKey, GameManifest manifest)
    {
        lock (_gate)
        {

            if (_manifests.Count >= 4) _manifests.Clear();
            _manifests[cacheKey] = manifest;
        }
    }

    private async Task<string?> PostAsync(string path, string body, LauncherApiOptions options, CancellationToken cancellationToken)
    {
        var uri = new Uri(options.BaseAddress, path);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool retryable;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(_options.RequestTimeout);
                try
                {
                    using var request = BuildRequest(HttpMethod.Post, uri);
                    var payload = new StringContent(body, Encoding.UTF8);
                    payload.Headers.ContentType = JsonContentType;
                    request.Content = payload;

                    using var response = await _http
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                        .ConfigureAwait(false);

                    var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode) return text;

                    _telemetry?.Log(
                        TelemetryLevel.Warning,
                        $"POST {path} -> {(int)response.StatusCode} {Excerpt(text)}");

                    retryable = IsTransient(response.StatusCode);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _telemetry?.Log(TelemetryLevel.Warning, $"POST {path} timed out after {_options.RequestTimeout}.");
                    retryable = true;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    _telemetry?.Log(TelemetryLevel.Warning, $"POST {path} failed: {ex.Message}");
                    retryable = true;
                }
            }

            if (!retryable || attempt >= _options.MaxRetryAttempts) return null;

            await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ReadOnlyMemory<byte>?> GetCdnBytesAsync(Uri url, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool retryable;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ManifestTimeout);
                try
                {

                    using var request = new HttpRequestMessage(HttpMethod.Get, url)
                    {
                        Version = HttpVersion.Version20,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    };

                    using var response = await _http
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                        .ConfigureAwait(false);

                    if (!response.IsSuccessStatusCode)
                    {
                        _telemetry?.Log(TelemetryLevel.Warning, $"GET {url} -> {(int)response.StatusCode}");
                        retryable = IsTransient(response.StatusCode);
                    }
                    else if (response.Content.Headers.ContentLength > ManifestCrypto.MaxManifestBytes)
                    {
                        _telemetry?.Log(
                            TelemetryLevel.Error,
                            $"GET {url} declared {response.Content.Headers.ContentLength} B, " +
                            $"past the {ManifestCrypto.MaxManifestBytes} B manifest ceiling.");
                        return null;
                    }
                    else
                    {
                        var bytes = await ReadCappedAsync(response, timeout.Token).ConfigureAwait(false);
                        if (bytes is null)
                        {
                            _telemetry?.Log(TelemetryLevel.Error, $"GET {url} exceeded the manifest ceiling mid-stream.");
                            return null;
                        }

                        return bytes;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _telemetry?.Log(TelemetryLevel.Warning, $"GET {url} timed out after {ManifestTimeout}.");
                    retryable = true;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    _telemetry?.Log(TelemetryLevel.Warning, $"GET {url} failed: {ex.Message}");
                    retryable = true;
                }
            }

            if (!retryable || attempt >= _options.MaxRetryAttempts) return null;

            await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream(capacity: 256 * 1024);

        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > ManifestCrypto.MaxManifestBytes) return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (_options.DeviceId is { Length: > 0 } deviceId)
        {
            request.Headers.TryAddWithoutValidation("x-hg-launcher-device-id", deviceId);
        }

        return request;
    }

    private static bool IsTransient(HttpStatusCode status) =>
        (int)status >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;

    private TimeSpan BackoffDelay(int attempt)
    {
        var scale = Math.Pow(2, Math.Min(attempt, 8));
        var delay = _options.RetryBaseDelay * scale;
        if (delay > _options.RetryMaxDelay) delay = _options.RetryMaxDelay;

        return delay * (0.5 + Random.Shared.NextDouble());
    }

    private static string Excerpt(string? body) =>
        string.IsNullOrWhiteSpace(body) ? "(empty)" :
        body.Length <= 240 ? body : body[..240] + "…";

    private static string? Trimmed(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
