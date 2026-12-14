using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Localization;
using HyperSDK.Models;
using HyperSDK.Platform;
using HyperSDK.Storage;
using ReactiveUI.Primitives;
using Xunit;

namespace HyperSDK.Tests.Platform;

public sealed class VideoDegradationAndPerfTests
{
    private const string ProductionCpuConfig = """
        {
          "rules": [
            { "vendor": "Intel", "series": "i3", "maxGeneration": 5 },
            { "vendor": "Intel", "series": "i5", "maxGeneration": 4 },
            { "vendor": "Intel", "series": "Pentium" },
            { "vendor": "Intel", "series": "Celeron" },
            { "vendor": "AMD", "series": "Ryzen 3", "maxGeneration": 2 },
            { "vendor": "AMD", "series": "Athlon" },
            { "vendor": "AMD", "series": "FX" }
          ],
          "blacklistModels": []
        }
        """;

    private const string ProductionGpuConfig = """
        {
          "rules": [
            { "vendor": "NVIDIA", "series": "GT 710" },
            { "vendor": "NVIDIA", "series": "GT 720" },
            { "vendor": "NVIDIA", "series": "GT 730" },
            { "vendor": "NVIDIA", "series": "GT 740" },
            { "vendor": "NVIDIA", "series": "MX" },
            { "vendor": "NVIDIA", "series": "GTX 650" },
            { "vendor": "AMD", "series": "Radeon R5" }
          ],
          "blacklistModels": []
        }
        """;

    private static VideoDegradationPolicyDto ProductionPolicy(bool openAuto = true) =>
        new(openAuto, ProductionCpuConfig, ProductionGpuConfig);

    [Theory]
    [InlineData("Intel(R) Core(TM) i3-5005U CPU @ 2.00GHz", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    [InlineData("Intel(R) Core(TM) i3-10100 CPU @ 3.60GHz", "NVIDIA GeForce RTX 4060", false, "")]
    [InlineData("Intel(R) Core(TM) i5-4590 CPU @ 3.30GHz", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    [InlineData("12th Gen Intel(R) Core(TM) i5-12400F", "NVIDIA GeForce RTX 4060", false, "")]
    [InlineData("Intel(R) Pentium(R) CPU G4560 @ 3.50GHz", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    [InlineData("Intel(R) Celeron(R) N4020 CPU @ 1.10GHz", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    [InlineData("AMD Ryzen 3 2200G with Radeon Vega Graphics", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    [InlineData("AMD Ryzen 3 3200G with Radeon Vega Graphics", "NVIDIA GeForce RTX 4060", false, "")]
    [InlineData("AMD Ryzen 5 2600 Six-Core Processor", "NVIDIA GeForce RTX 4060", false, "")]
    [InlineData("AMD Athlon 3000G with Radeon Vega Graphics", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    [InlineData("AMD FX(tm)-8350 Eight-Core Processor", "NVIDIA GeForce RTX 4060", true, "cpu_rule")]
    public void CpuProductionRulesMatchOfficialDegradationJudge(
        string cpu, string gpu, bool expectedDegrade, string expectedTrigger)
    {
        var result = VideoDegradationJudge.Evaluate(ProductionPolicy(openAuto: true), cpu, gpu);

        Assert.True(result.Ready);
        Assert.Equal(expectedDegrade, result.ShouldDegrade);
        Assert.Equal(expectedTrigger, result.Trigger);
        Assert.Equal(expectedDegrade ? "triggered" : "passed", result.State);
    }

    [Theory]
    [InlineData("NVIDIA GeForce GT 730", true, "gpu_rule")]
    [InlineData("GeForce GTX 650", true, "gpu_rule")]
    [InlineData("NVIDIA GeForce GTX 650 Ti", false, "")]
    [InlineData("NVIDIA GeForce MX150", true, "gpu_rule")]
    [InlineData("NVIDIA GeForce MX450", true, "gpu_rule")]
    [InlineData("AMD Radeon R5 M330", true, "gpu_rule")]
    [InlineData("NVIDIA GeForce RTX 4070 SUPER", false, "")]
    public void GpuProductionRulesRespectAliasesMxAndVariantSuffixGuard(
        string gpu, bool expectedDegrade, string expectedTrigger)
    {
        var result = VideoDegradationJudge.Evaluate(
            ProductionPolicy(openAuto: true),
            "13th Gen Intel(R) Core(TM) i7-13700K",
            gpu);

        Assert.True(result.Ready);
        Assert.Equal(expectedDegrade, result.ShouldDegrade);
        Assert.Equal(expectedTrigger, result.Trigger);
    }

    [Fact]
    public void BlacklistModelsIgnoreNoiseTokensAndProtectVariantSuffixes()
    {
        var policy = new VideoDegradationPolicyDto(
            OpenAuto: true,
            CpuConfig: """{"rules":[],"blacklistModels":["Core i5 3470"]}""",
            GpuConfig: """{"rules":[],"blacklistModels":["GTX 1050","RX 6600"]}""");

        var hitCpu = VideoDegradationJudge.Evaluate(policy, "Intel Core i5-3470", "RTX 4090");
        Assert.True(hitCpu.ShouldDegrade);
        Assert.Equal("cpu_blacklist", hitCpu.Trigger);

        var hitGpu = VideoDegradationJudge.Evaluate(policy, "Intel Core i9-14900K", "NVIDIA GeForce GTX 1050");
        Assert.True(hitGpu.ShouldDegrade);
        Assert.Equal("gpu_blacklist", hitGpu.Trigger);

        var guardedTi = VideoDegradationJudge.Evaluate(policy, "Intel Core i9-14900K", "NVIDIA GeForce GTX 1050 Ti");
        Assert.False(guardedTi.ShouldDegrade);

        var guardedXt = VideoDegradationJudge.Evaluate(policy, "Intel Core i9-14900K", "AMD Radeon RX 6600 XT");
        Assert.False(guardedXt.ShouldDegrade);
    }

    [Fact]
    public void HardwareCollectorFiltersVirtualAdaptersClassifiesDiscreteAndSelectsTargetGpu()
    {
        Assert.True(PerfHardwareCollector.IsVirtualAdapter("Microsoft Basic Render Driver", 0x1414));
        Assert.True(PerfHardwareCollector.IsVirtualAdapter("OrayIddDriver Device"));
        Assert.True(PerfHardwareCollector.IsVirtualAdapter("Parsec Virtual Display Adapter"));
        Assert.False(PerfHardwareCollector.IsVirtualAdapter("NVIDIA GeForce RTX 4060", 0x10DE));

        Assert.True(PerfHardwareCollector.IsDiscreteAdapter("NVIDIA GeForce GT 710", 0x10DE, 0));
        Assert.True(PerfHardwareCollector.IsDiscreteAdapter("Intel(R) Arc(TM) A770 Graphics", 0x8086, 0));
        Assert.False(PerfHardwareCollector.IsDiscreteAdapter("Intel(R) UHD Graphics 770", 0x8086, 1UL << 30));
        Assert.False(PerfHardwareCollector.IsDiscreteAdapter("AMD Radeon(TM) Graphics", 0x1002, 512UL << 20));
        Assert.True(PerfHardwareCollector.IsDiscreteAdapter("AMD Radeon RX 7800 XT", 0x1002, 16UL << 30));

        // 优先级验证：Default && Discrete > Default > Discrete > First
        var integratedDefault = new PerfGpuAdapter { Name = "Intel(R) UHD Graphics 770", IsDefault = true, IsDiscrete = false };
        var discreteNonDefault = new PerfGpuAdapter { Name = "NVIDIA GeForce RTX 4060", IsDefault = false, IsDiscrete = true };
        var discreteDefault = new PerfGpuAdapter { Name = "NVIDIA GeForce RTX 4070", IsDefault = true, IsDiscrete = true };

        Assert.Equal("NVIDIA GeForce RTX 4070",
            PerfHardwareCollector.SelectTargetGpuName([integratedDefault, discreteNonDefault, discreteDefault]));
        Assert.Equal("Intel(R) UHD Graphics 770",
            PerfHardwareCollector.SelectTargetGpuName([discreteNonDefault, integratedDefault]));
        Assert.Equal("NVIDIA GeForce RTX 4060",
            PerfHardwareCollector.SelectTargetGpuName([
                new PerfGpuAdapter { Name = "Intel(R) UHD Graphics 630", IsDefault = false, IsDiscrete = false },
                discreteNonDefault,
            ]));

        // 本机实际采集烟雾测试（不崩溃，能采到内存与处理器信息）
        var local = PerfHardwareCollector.Collect();
        Assert.True(local.TotalMemoryMb > 0);
        Assert.False(string.IsNullOrWhiteSpace(local.CpuName));
    }

    [Fact]
    public async Task PolicyServiceAppliesTriStatePersistenceFallbackNoticeAndCacheFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "HyperSDK.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var bootstrap = new BootstrapContext { DataDirectory = root, CacheDirectory = Path.Combine(root, "Cache") };
            using var settings = new SettingsService(bootstrap);
            var telemetry = new RecordingTelemetry();

            var lowEndHardware = new PerfHardwareProfile
            {
                CpuName = "Intel(R) Core(TM) i3-4160 CPU @ 3.60GHz",
                Gpus = [new PerfGpuAdapter { Name = "NVIDIA GeForce GT 730", IsDefault = true, IsDiscrete = true }],
                TotalMemoryMb = 8192,
            };

            // 1. open_auto=false 时跳过判定且不固化 Default 状态
            VideoDegradationPolicyDto? remotePolicy = ProductionPolicy(openAuto: false);
            using var service = new VideoDegradationPolicyService(
                bootstrap,
                settings,
                () => lowEndHardware,
                (_, _) => Task.FromResult<VideoDegradationPolicyDto?>(remotePolicy),
                telemetry);

            var notified = new List<VideoDegradationResult>();
            using var sub = service.Evaluated.Subscribe(notified.Add);

            var skipped = await service.EvaluateAsync();
            Assert.False(skipped.Ready);
            Assert.Equal("skipped", skipped.State);
            Assert.False(skipped.FallbackTriggered);
            Assert.True(settings.Launcher.DynamicBackgroundEnabled);
            Assert.Equal(DynamicBackgroundStartupState.Default, settings.Launcher.DynamicBackgroundStartupState);

            // 2. 服务端开启 open_auto=true 后触发降级并固化为 Closed，同时写入本地缓存
            remotePolicy = ProductionPolicy(openAuto: true);
            var degraded = await service.EvaluateAsync();
            Assert.True(degraded.Ready);
            Assert.True(degraded.ShouldDegrade);
            Assert.True(degraded.SettingsUpdated);
            Assert.True(degraded.FallbackTriggered);
            Assert.True(service.FallbackTriggered);
            Assert.False(settings.Launcher.DynamicBackgroundEnabled);
            Assert.Equal(DynamicBackgroundStartupState.Closed, settings.Launcher.DynamicBackgroundStartupState);
            Assert.Contains(telemetry.Events, e => e.Name == TelemetryEvents.DynamicBgCheckEnd && e.Properties["state"] == "triggered");

            // 3. 用户重新在设置页打开开关 -> 固化为 Opened，再次评估不再覆盖用户选择
            await settings.UpdateLauncherAsync(s => s with
            {
                DynamicBackgroundStartupState = DynamicBackgroundStartupState.Opened,
            });
            var afterManualEnable = await service.EvaluateAsync();
            Assert.False(afterManualEnable.SettingsUpdated);
            Assert.False(afterManualEnable.FallbackTriggered);
            Assert.True(settings.Launcher.DynamicBackgroundEnabled);
            Assert.Equal(DynamicBackgroundStartupState.Opened, settings.Launcher.DynamicBackgroundStartupState);

            // 4. 新实例重置回 Default，模拟远端返回 null，验证回退命中磁盘缓存策略
            await settings.UpdateLauncherAsync(s => s with
            {
                DynamicBackgroundStartupState = DynamicBackgroundStartupState.Default,
            });
            using var cachedService = new VideoDegradationPolicyService(
                bootstrap,
                settings,
                () => lowEndHardware,
                (_, _) => Task.FromResult<VideoDegradationPolicyDto?>(null),
                telemetry);

            var fromCache = await cachedService.EvaluateAsync();
            Assert.True(fromCache.ShouldDegrade);
            Assert.True(fromCache.FallbackTriggered);
            Assert.Equal(DynamicBackgroundStartupState.Closed, settings.Launcher.DynamicBackgroundStartupState);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void InProcessPerformanceMonitorSamplesCurrentProcessAndDetectsExitedGame()
    {
        var telemetry = new RecordingTelemetry();
        using var monitor = new ProcessPerformanceMonitor(
            telemetry,
            sampleInterval: TimeSpan.FromMinutes(10),
            reportInterval: TimeSpan.FromMinutes(10));

        var reports = new List<ProcessPerformanceReport>();
        using var sub = monitor.Reports.Subscribe(reports.Add);

        monitor.StartLauncherMonitor("test-launcher");
        monitor.SampleOnce(forceReport: true);

        var launcherReport = Assert.Single(reports);
        Assert.Equal("test-launcher", launcherReport.AppCode);
        Assert.False(launcherReport.IsGameProcess);
        Assert.True(launcherReport.IsAlive);
        Assert.True(launcherReport.WorkingSetBytes > 0);
        Assert.Contains(telemetry.Events, e => e.Name == TelemetryEvents.GamePerformanceMonitorReport);

        // 无效/已退出 PID 应产生 IsAlive=false 报告并自动释放游戏槽位
        reports.Clear();
        monitor.TrackGameProcess("dead-game", int.MaxValue - 4);
        monitor.SampleOnce(forceReport: false);

        var deadReport = Assert.Single(reports);
        Assert.Equal("dead-game", deadReport.AppCode);
        Assert.True(deadReport.IsGameProcess);
        Assert.False(deadReport.IsAlive);
    }

    [Fact]
    public void DegradationToastLocalizationExistsInAllSupportedLocales()
    {
        foreach (var locale in new[] { "zh-CN", "zh-TW", "en-US", "ja-JP", "ko-KR", "de-DE", "fr-FR", "ru-RU" })
        {
            using var service = new LocalizationService(locale);
            var text = service["dynamic_bg.system_resources_low"];
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.NotEqual("dynamic_bg.system_resources_low", text);
        }

        using var zhCn = new LocalizationService("zh-CN");
        Assert.Equal("检测到系统资源紧张，已自动切换为静态背景", zhCn["dynamic_bg.system_resources_low"]);
    }

    private sealed class RecordingTelemetry : ITelemetry
    {
        public List<(string Name, IReadOnlyDictionary<string, string> Properties)> Events { get; } = [];

        public void Event(string name, IReadOnlyDictionary<string, string>? properties = null) =>
            Events.Add((name, properties ?? new Dictionary<string, string>()));

        public void Log(TelemetryLevel level, string message, Exception? exception = null) { }
    }
}
