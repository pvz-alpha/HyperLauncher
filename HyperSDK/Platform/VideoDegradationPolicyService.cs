using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Storage;
using ReactiveUI.Primitives.Signals;

namespace HyperSDK.Platform;

/// <summary>
/// 单进程动态壁纸自动降级服务（对照官方 1.7.3 CVideoDegradationPolicyAssist + CPerfMgr + CLastestLauncherSetting + CMainWnd）。
/// 在启动时拉取并缓存远端 get_launcher_setting 策略，仅当动态背景启动状态仍为 Default(1) 且 open_auto=true 时，
/// 依据本机 CPU/GPU 规则自动判定并固化为 Opened(2) 或 Closed(3)；触发降级时推送通知以显示官方提示。
/// </summary>
public sealed class VideoDegradationPolicyService : IVideoDegradationPolicyService, IDisposable
{
    private readonly BootstrapContext _bootstrap;
    private readonly ISettingsService _settings;
    private readonly LauncherApiClient? _chinaApi;
    private readonly LauncherApiClient? _globalApi;
    private readonly ITelemetry? _telemetry;
    private readonly Func<PerfHardwareProfile> _collectHardware;
    private readonly Func<LauncherRegion, CancellationToken, Task<VideoDegradationPolicyDto?>>? _fetchPolicyOverride;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Signal<VideoDegradationResult> _evaluated = new();
    private readonly string _cacheDirectory;

    private PerfHardwareProfile? _hardware;
    private VideoDegradationResult? _lastResult;
    private bool _fallbackTriggered;
    private bool _disposed;

    public VideoDegradationPolicyService(
        BootstrapContext bootstrap,
        ISettingsService settings,
        LauncherApiClient chinaApi,
        LauncherApiClient? globalApi = null,
        ITelemetry? telemetry = null,
        Func<PerfHardwareProfile>? collectHardware = null,
        Func<LauncherRegion, CancellationToken, Task<VideoDegradationPolicyDto?>>? fetchPolicyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(chinaApi);

        _bootstrap = bootstrap;
        _settings = settings;
        _chinaApi = chinaApi;
        _globalApi = globalApi;
        _telemetry = telemetry;
        _collectHardware = collectHardware ?? PerfHardwareCollector.Collect;
        _fetchPolicyOverride = fetchPolicyOverride;
        _cacheDirectory = string.IsNullOrWhiteSpace(bootstrap.CacheDirectory)
            ? Path.Combine(StoragePaths.Resolve(bootstrap.DataDirectory), "Cache")
            : Path.GetFullPath(bootstrap.CacheDirectory);
    }

    /// <summary>供单元测试使用的无网络依赖构造函数。</summary>
    internal VideoDegradationPolicyService(
        BootstrapContext bootstrap,
        ISettingsService settings,
        Func<PerfHardwareProfile> collectHardware,
        Func<LauncherRegion, CancellationToken, Task<VideoDegradationPolicyDto?>> fetchPolicy,
        ITelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(collectHardware);
        ArgumentNullException.ThrowIfNull(fetchPolicy);

        _bootstrap = bootstrap;
        _settings = settings;
        _collectHardware = collectHardware;
        _fetchPolicyOverride = fetchPolicy;
        _telemetry = telemetry;
        _cacheDirectory = string.IsNullOrWhiteSpace(bootstrap.CacheDirectory)
            ? Path.Combine(StoragePaths.Resolve(bootstrap.DataDirectory), "Cache")
            : Path.GetFullPath(bootstrap.CacheDirectory);
    }

    public bool FallbackTriggered => Volatile.Read(ref _fallbackTriggered);

    public VideoDegradationResult? LastResult => Volatile.Read(ref _lastResult);

    public IObservable<VideoDegradationResult> Evaluated => _evaluated;

    public async Task<VideoDegradationResult> EvaluateAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed))
            return _lastResult ?? new VideoDegradationResult();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed))
                return _lastResult ?? new VideoDegradationResult();

            var region = _settings.Launcher.Publisher;
            var cachedPolicy = ReadCachedPolicy(region);

            // 后台并发采集硬件（仅首次）与拉取最新远端策略
            var hardwareTask = _hardware is not null
                ? Task.FromResult(_hardware)
                : Task.Run(_collectHardware, cancellationToken);

            var remotePolicyTask = FetchRemotePolicySafeAsync(region, cancellationToken);
            await Task.WhenAll(hardwareTask, remotePolicyTask).ConfigureAwait(false);

            var hardware = hardwareTask.Result;
            _hardware = hardware;

            var remotePolicy = remotePolicyTask.Result;
            VideoDegradationPolicyDto? effectivePolicy;
            if (remotePolicy is { CpuConfig: not null, GpuConfig: not null })
            {
                effectivePolicy = remotePolicy;
                WriteCachedPolicy(region, remotePolicy);
            }
            else
            {
                effectivePolicy = cachedPolicy;
            }

            var cpuName = hardware.CpuName ?? "";
            var gpuName = PerfHardwareCollector.SelectTargetGpuName(hardware.Gpus);
            var startupState = _settings.Launcher.DynamicBackgroundStartupState;

            _telemetry?.Log(
                TelemetryLevel.Info,
                $"[perfmgr] hardware cpu='{cpuName}', clock={hardware.CpuClockMhz}MHz, gpus={hardware.Gpus.Count}, targetGpu='{gpuName}', mem={hardware.TotalMemoryMb}MB, startupState={startupState}");

            // 对照 CVideoDegradationPolicyAssist::GetVideoDegradationPolicy (0x14038D1A0):
            // 仅当启动状态为 Default(1) 且已有有效策略时才进行判定；否则直接返回未就绪结果。
            if (startupState != DynamicBackgroundStartupState.Default || effectivePolicy is null)
            {
                var skippedResult = new VideoDegradationResult
                {
                    Ready = false,
                    ShouldDegrade = false,
                    State = "",
                    Trigger = "",
                    CpuName = cpuName,
                    GpuName = gpuName,
                };
                Volatile.Write(ref _lastResult, skippedResult);
                return skippedResult;
            }

            // 对照 0x14038D1A0 第 57-61 行：open_auto=false 时返回 ready=false, state="skipped"，
            // 上报检查结果但不把 Default 固化为 Opened，以便将来服务端开启 open_auto 时仍能自动评估。
            if (!effectivePolicy.OpenAuto)
            {
                var closedFeatureResult = new VideoDegradationResult
                {
                    Ready = false,
                    ShouldDegrade = false,
                    State = "skipped",
                    Trigger = "",
                    CpuName = cpuName,
                    GpuName = gpuName,
                };
                ReportTelemetry(region, closedFeatureResult);
                Volatile.Write(ref _lastResult, closedFeatureResult);
                _evaluated.OnNext(closedFeatureResult);
                return closedFeatureResult;
            }

            var judged = VideoDegradationJudge.Evaluate(effectivePolicy, hardware);
            var updatedSettings = false;
            var triggeredFallback = false;

            if (judged.Ready && _settings.Launcher.DynamicBackgroundStartupState == DynamicBackgroundStartupState.Default)
            {
                var nextState = judged.ShouldDegrade
                    ? DynamicBackgroundStartupState.Closed
                    : DynamicBackgroundStartupState.Opened;

                await _settings.UpdateLauncherAsync(s =>
                {
                    // 防止并发期间用户刚在设置页手动修改开关
                    if (s.DynamicBackgroundStartupState != DynamicBackgroundStartupState.Default)
                        return s;

                    updatedSettings = true;
                    return s with { DynamicBackgroundStartupState = nextState };
                }, cancellationToken).ConfigureAwait(false);

                if (updatedSettings)
                {
                    try { await _settings.FlushAsync(cancellationToken).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

                    if (judged.ShouldDegrade)
                    {
                        triggeredFallback = true;
                        Volatile.Write(ref _fallbackTriggered, true);
                    }
                }
            }

            var finalResult = judged with
            {
                SettingsUpdated = updatedSettings,
                FallbackTriggered = triggeredFallback,
            };

            if (updatedSettings)
                ReportTelemetry(region, finalResult);

            Volatile.Write(ref _lastResult, finalResult);
            _evaluated.OnNext(finalResult);
            return finalResult;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<VideoDegradationPolicyDto?> FetchRemotePolicySafeAsync(
        LauncherRegion region,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_fetchPolicyOverride is not null)
                return await _fetchPolicyOverride(region, cancellationToken).ConfigureAwait(false);

            var api = region == LauncherRegion.Global ? (_globalApi ?? _chinaApi) : _chinaApi;
            if (api is null) return null;

            var (appCode, channel, subChannel) = ResolveLauncherIdentity(region);
            return await api.GetLauncherSettingAsync(
                appCode,
                channel,
                subChannel,
                _bootstrap.LauncherVersion,
                targetApp: "",
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Warning, $"[perfmgr] get_launcher_setting failed ({region}): {ex.Message}");
            return null;
        }
    }

    private (string AppCode, string Channel, string SubChannel) ResolveLauncherIdentity(LauncherRegion region)
    {
        if (region == LauncherRegion.Global)
            return (GameChannel.Gryphline.LauncherAppCode, GameChannel.Gryphline.Channel, GameChannel.Gryphline.LauncherSubChannel);

        if (_bootstrap.Channel == LauncherChannel.Bilibili)
            return (GameChannel.Bilibili.LauncherAppCode, GameChannel.Bilibili.Channel, _bootstrap.SubChannel ?? GameChannel.Bilibili.LauncherSubChannel);

        return (GameChannel.Official.LauncherAppCode, GameChannel.Official.Channel, _bootstrap.SubChannel ?? GameChannel.Official.LauncherSubChannel);
    }

    private void ReportTelemetry(LauncherRegion region, VideoDegradationResult result)
    {
        var (appCode, _, _) = ResolveLauncherIdentity(region);
        _telemetry?.Event(TelemetryEvents.DynamicBgCheckEnd, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["appcode"] = appCode,
            ["state"] = result.State,
            ["trigger"] = result.Trigger,
            ["cpu"] = result.CpuName,
            ["gpu"] = result.GpuName,
        });
    }

    private string CacheFilePath(LauncherRegion region) =>
        Path.Combine(_cacheDirectory, $"video-degradation-policy.{(region == LauncherRegion.Global ? "sg" : "cn")}.json");

    private VideoDegradationPolicyDto? ReadCachedPolicy(LauncherRegion region)
    {
        var path = CacheFilePath(region);
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            var dto = JsonSerializer.Deserialize(bytes, GameContentJsonContext.Default.VideoDegradationPolicyDto);
            return dto is { CpuConfig: not null, GpuConfig: not null } ? dto : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteCachedPolicy(LauncherRegion region, VideoDegradationPolicyDto policy)
    {
        var path = CacheFilePath(region);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(policy, GameContentJsonContext.Default.VideoDegradationPolicyDto);
            DurableFile.WriteAllBytesAtomicAsync(path, bytes, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _telemetry?.Log(TelemetryLevel.Warning, $"[perfmgr] cache write failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true)) return;
        _evaluated.OnCompleted();
        _gate.Dispose();
    }
}
