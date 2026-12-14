using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Content;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;
using HyperSDK.Platform;
using HyperSDK.Storage;
using ReactiveUI.Primitives;
using Xunit;

namespace HyperSDK.Tests.Content;

public sealed class NativeGameIconAndShortcutTests
{
    private const string EndfieldAppCode = "6LL0KJuqHBVz33WK";
    private const string ArknightsAppCode = "GzD1CpaWgmSq1wew";

    [Fact]
    public async Task NativeIconServiceValidatesIcoPreservesPriorOnFailureWithdrawsEmptyAndIsolatesPublishers()
    {
        using var fixture = new TempFixture();
        var dataDir = Path.Combine(fixture.Root, "data");
        Directory.CreateDirectory(dataDir);

        var fallbackIco = Path.Combine(fixture.Root, "fallback-endfield.ico");
        await File.WriteAllBytesAsync(fallbackIco, BuildValidIcoBytes(seed: 1));
        var remoteIcoV1 = BuildValidIcoBytes(seed: 2);
        var remoteIcoGlobal = BuildValidIcoBytes(seed: 3);
        var truncatedIco = remoteIcoV1[..18];

        Assert.True(IcoValidator.IsValidIco(remoteIcoV1));
        Assert.False(IcoValidator.IsValidIco(truncatedIco));
        Assert.False(IcoValidator.IsValidIco("<html>error</html>"u8));

        var bootstrap = BootstrapContext.Create(dataDir, GameChannel.Official, "1.0.0", "device-test");
        using var settings = new SettingsService(bootstrap);
        await settings.LoadAsync();

        var handler = new FakeIconHttpHandler
        {
            BatchResponseFactory = (doc, _) =>
            {
                var req = doc.RootElement.GetProperty("proxy_reqs")[0];
                Assert.Equal("get_game_icon", req.GetProperty("kind").GetString());
                var prms = req.GetProperty("get_game_icon_req").GetProperty("params");
                Assert.True(prms.TryGetProperty(EndfieldAppCode, out var endfield));
                Assert.Equal("Windows", endfield.GetProperty("platform").GetString());
                Assert.False(endfield.GetProperty("patch_encrypt").GetBoolean());
                Assert.False(string.IsNullOrEmpty(endfield.GetProperty("launcher_appcode").GetString()));
                return """
                    {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
                      "6LL0KJuqHBVz33WK":{"icon":"https://cdn.example/endfield-v1.ico"},
                      "GzD1CpaWgmSq1wew":{"icon":""}
                    }}}]}
                    """;
            },
            IconPayloads =
            {
                ["https://cdn.example/endfield-v1.ico"] = remoteIcoV1,
                ["https://cdn.example/endfield-same.ico"] = remoteIcoV1,
                ["https://cdn.example/endfield-bad.ico"] = truncatedIco,
                ["https://cdn.example/endfield-global.ico"] = remoteIcoGlobal,
            },
        };

        using var http = new HttpClient(handler);
        using var service = new NativeGameIconService(http, bootstrap, settings);

        // 官服多游戏分发不把游戏图标应用到主窗/托盘（0x1403AD690）。
        Assert.False(NativeGameIconService.ShouldAppIconFollowGame(LauncherChannel.Official));
        Assert.True(NativeGameIconService.ShouldAppIconFollowGame(LauncherChannel.Bilibili));
        Assert.Null(service.GetEffectiveAppIconPath(fallbackIco));

        // 1. 首次获取有效远程 ICO 并发布。
        var changed = await service.RefreshAsync(new Dictionary<string, string> { [EndfieldAppCode] = fallbackIco });
        Assert.True(changed);
        var publishedCn = service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco);
        Assert.NotNull(publishedCn);
        Assert.NotEqual(fallbackIco, publishedCn);
        Assert.Equal(remoteIcoV1, await File.ReadAllBytesAsync(publishedCn!));
        Assert.Equal(fallbackIco, service.GetEffectiveGameIconPath(ArknightsAppCode, fallbackIco));

        // 2. 下载到相同字节的 ICO 时不重写文件、不触发刷新（0x1401B8DE0）。
        handler.BatchResponseFactory = (_, _) => """
            {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
              "6LL0KJuqHBVz33WK":{"icon":"https://cdn.example/endfield-same.ico"}
            }}}]}
            """;
        Assert.False(await service.RefreshAsync());
        Assert.Equal(publishedCn, service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco));

        // 3. 下载无效/截断 ICO 时拒绝覆盖并保留原有效缓存（0x1401B9120）。
        handler.BatchResponseFactory = (_, _) => """
            {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
              "6LL0KJuqHBVz33WK":{"icon":"https://cdn.example/endfield-bad.ico"}
            }}}]}
            """;
        Assert.False(await service.RefreshAsync());
        Assert.Equal(publishedCn, service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(dataDir, "Icons", "Remote", "tmp"), "*"));

        // 4. 接口网络失败时保留已有远程缓存（0x1401B9D40）。
        handler.ForceBatchStatus = HttpStatusCode.InternalServerError;
        Assert.False(await service.RefreshAsync());
        Assert.Equal(publishedCn, service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco));
        handler.ForceBatchStatus = null;

        // 5. 切到国际服发行方时使用独立缓存键，不与国服串图。
        await settings.UpdateLauncherAsync(s => s with { Publisher = LauncherRegion.Global });
        Assert.Equal(fallbackIco, service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco));
        handler.BatchResponseFactory = (doc, _) =>
        {
            var prms = doc.RootElement.GetProperty("proxy_reqs")[0]
                .GetProperty("get_game_icon_req").GetProperty("params");
            Assert.True(prms.TryGetProperty("YDUTE5gscDZ229CW", out JsonElement _));
            return """
                {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
                  "YDUTE5gscDZ229CW":{"icon":"https://cdn.example/endfield-global.ico"}
                }}}]}
                """;
        };
        Assert.True(await service.RefreshAsync());
        var publishedGlobal = service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco);
        Assert.NotNull(publishedGlobal);
        Assert.NotEqual(publishedCn, publishedGlobal);
        Assert.Equal(remoteIcoGlobal, await File.ReadAllBytesAsync(publishedGlobal!));

        // 切回国服仍保留国服图标，再由服务端返回空 icon 撤回回退到本地图标。
        await settings.UpdateLauncherAsync(s => s with { Publisher = LauncherRegion.China });
        Assert.Equal(publishedCn, service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco));
        handler.BatchResponseFactory = (_, _) => """
            {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
              "6LL0KJuqHBVz33WK":{}
            }}}]}
            """;
        Assert.True(await service.RefreshAsync());
        Assert.Equal(fallbackIco, service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco));
        Assert.False(File.Exists(publishedCn!));
    }

    [Fact]
    public async Task NativeIconServiceRetriesPartDownloadRecordsFallbackUrlAndNotifiesBeforeCleanup()
    {
        using var fixture = new TempFixture();
        var dataDir = Path.Combine(fixture.Root, "data");
        var cacheDir = Path.Combine(dataDir, "Icons", "Remote");
        var tmpDir = Path.Combine(cacheDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        await File.WriteAllBytesAsync(Path.Combine(tmpDir, "stale.ico.part"), [1, 2, 3]);

        var fallbackIco = Path.Combine(fixture.Root, "fallback-endfield.ico");
        var fallbackBytes = BuildValidIcoBytes(seed: 10);
        var remoteV1 = BuildValidIcoBytes(seed: 11);
        var remoteV2 = BuildValidIcoBytes(seed: 12);
        await File.WriteAllBytesAsync(fallbackIco, fallbackBytes);

        var bootstrap = BootstrapContext.Create(dataDir, GameChannel.Official, "1.0.0", "device-retry");
        var handler = new FakeIconHttpHandler
        {
            FailIconAttemptsBeforeSuccess =
            {
                ["http://cdn.example/endfield-flaky.ico"] = 2,
            },
            IconPayloads =
            {
                ["http://cdn.example/endfield-same-as-fallback.ico"] = fallbackBytes,
                ["http://cdn.example/endfield-flaky.ico"] = remoteV1,
                ["http://cdn.example/endfield-v2.ico"] = remoteV2,
            },
        };

        using var http = new HttpClient(handler);
        using var service = new NativeGameIconService(http, bootstrap);

        // 启动扫描清空 tmp/ 中遗留的 .part 文件（0x1401BC630）。
        Assert.Empty(Directory.EnumerateFiles(tmpDir, "*"));

        // 1. 远端 ICO 与回退图标逐字节一致时记录 appliedUrl，下一次刷新直接跳过下载（0x1401B9120 / 0x1401BAAA0）。
        handler.BatchResponseFactory = (_, _) => """
            {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
              "6LL0KJuqHBVz33WK":{"icon":"http://cdn.example/endfield-same-as-fallback.ico"}
            }}}]}
            """;
        var fallbacks = new Dictionary<string, string> { [EndfieldAppCode] = fallbackIco };
        Assert.False(await service.RefreshAsync(fallbacks));
        Assert.Equal(1, handler.GetIconRequestCount("http://cdn.example/endfield-same-as-fallback.ico"));
        Assert.False(await service.RefreshAsync(fallbacks));
        Assert.Equal(1, handler.GetIconRequestCount("http://cdn.example/endfield-same-as-fallback.ico"));

        // 2. 支持 http URL 与最多 3 次 .part 下载重试（前 2 次 503，第 3 次成功）。
        handler.BatchResponseFactory = (_, _) => """
            {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
              "6LL0KJuqHBVz33WK":{"icon":"http://cdn.example/endfield-flaky.ico"}
            }}}]}
            """;
        Assert.True(await service.RefreshAsync(fallbacks));
        Assert.Equal(3, handler.GetIconRequestCount("http://cdn.example/endfield-flaky.ico"));
        var v1Path = service.GetEffectiveGameIconPath(EndfieldAppCode, fallbackIco);
        Assert.NotNull(v1Path);
        Assert.True(File.Exists(v1Path!));
        Assert.Empty(Directory.EnumerateFiles(tmpDir, "*"));

        // 3. 发布 v2 时先发出 IconsUpdated 通知（此时 v1 尚未删除），随后再清理旧缓存（0x1401B9120）。
        var oldStillPresentDuringSignal = false;
        using var sub = service.IconsUpdated.Subscribe(_ => oldStillPresentDuringSignal = File.Exists(v1Path!));
        handler.BatchResponseFactory = (_, _) => """
            {"proxy_rsps":[{"kind":"get_game_icon","get_game_icon_rsp":{"result":{
              "6LL0KJuqHBVz33WK":{"icon":"http://cdn.example/endfield-v2.ico"}
            }}}]}
            """;
        Assert.True(await service.RefreshAsync(fallbacks));
        Assert.True(oldStillPresentDuringSignal);
        Assert.False(File.Exists(v1Path!));
    }

    [Fact]
    public async Task OwnedShortcutRefreshHandlesAumidBackfillForeignAumidDepthAndUrlFiles()
    {
        using var fixture = new TempFixture();
        var desktop = Path.Combine(fixture.Root, "desktop");
        var programs = Path.Combine(fixture.Root, "programs");
        var programsSub = Path.Combine(programs, "HyperLauncher");
        var programsTooDeep = Path.Combine(programsSub, "L2", "L3");
        var taskbar = Path.Combine(fixture.Root, "taskbar");
        var appDir = Path.Combine(fixture.Root, "app");
        var oldVersionDir = Path.Combine(appDir, "1.7.2");
        Directory.CreateDirectory(desktop);
        Directory.CreateDirectory(programsTooDeep);
        Directory.CreateDirectory(taskbar);
        Directory.CreateDirectory(oldVersionDir);

        var launcherExe = Path.Combine(appDir, "HyperLauncher.exe");
        var oldVersionExe = Path.Combine(oldVersionDir, "HyperLauncher.exe");
        var foreignExe = Path.Combine(appDir, "OtherLauncher.exe");
        await File.WriteAllBytesAsync(launcherExe, [0x4D, 0x5A]);
        await File.WriteAllBytesAsync(oldVersionExe, [0x4D, 0x5A]);
        await File.WriteAllBytesAsync(foreignExe, [0x4D, 0x5A]);

        var oldIcon = Path.Combine(fixture.Root, "old.ico");
        var newIcon = Path.Combine(fixture.Root, "new.ico");
        var appIcon = Path.Combine(fixture.Root, "app.ico");
        var foreignIcon = Path.Combine(fixture.Root, "foreign.ico");
        await File.WriteAllBytesAsync(oldIcon, BuildValidIcoBytes(1));
        await File.WriteAllBytesAsync(newIcon, BuildValidIcoBytes(2));
        await File.WriteAllBytesAsync(appIcon, BuildValidIcoBytes(4));
        await File.WriteAllBytesAsync(foreignIcon, BuildValidIcoBytes(3));

        const string ownAumid = "hyperlauncher.launcher.testidentity";
        const string foreignAumid = "other.launcher.foreign";

        var desktopShortcuts = new ShortcutService(telemetry: null, userDesktopProvider: () => desktop, commonDesktopProvider: () => null);
        var programsShortcuts = new ShortcutService(telemetry: null, userDesktopProvider: () => programsSub, commonDesktopProvider: () => null);
        var deepShortcuts = new ShortcutService(telemetry: null, userDesktopProvider: () => programsTooDeep, commonDesktopProvider: () => null);
        var taskbarShortcuts = new ShortcutService(telemetry: null, userDesktopProvider: () => taskbar, commonDesktopProvider: () => null);

        // 1. 桌面：本启动器带额外参数的终末地快捷方式（官方 0x14009D800 允许额外参数，只取首个 --game=）。
        Assert.True(await desktopShortcuts.CreateDesktopShortcutAsync(
            "Arknights Endfield", launcherExe, "--game=Endfield --reason=4 --custom-flag", oldIcon));
        // 2. 桌面：指向外部程序的无关快捷方式。
        Assert.True(await desktopShortcuts.CreateDesktopShortcutAsync(
            "Arknights Endfield", foreignExe, "--game=Endfield --reason=4", foreignIcon));
        // 3. 桌面：指向本程序但绑定了外部 AUMID 的快捷方式，必须跳过（0x14009F060）。
        Assert.True(await desktopShortcuts.CreateDesktopShortcutAsync(
            "Foreign Aumid Endfield", launcherExe, "--game=Endfield", foreignIcon));
        var foreignAumidLink = Path.Combine(desktop, "Foreign Aumid Endfield.lnk");
        Assert.True(await ShortcutService.SetShortcutAppUserModelIdAsync(foreignAumidLink, foreignAumid));

        // 4. 开始菜单子目录（depth=1）：无 --game= 的启动器自身快捷方式 -> 应更新为 appIcon 并补写空 AUMID。
        Assert.True(await programsShortcuts.CreateDesktopShortcutAsync(
            "HyperLauncher", launcherExe, null, oldIcon));
        // 5. 开始菜单超过 depth=2 的深层目录 -> 必须超出深度忽略。
        Assert.True(await deepShortcuts.CreateDesktopShortcutAsync(
            "Too Deep Endfield", launcherExe, "--game=Endfield", oldIcon));
        // 6. 任务栏固定目录：旧版本子目录 1.7.2\HyperLauncher.exe -> 仍应按任务栏版本目录规则匹配并更新为 appIcon。
        Assert.True(await taskbarShortcuts.CreateDesktopShortcutAsync(
            "Pinned HyperLauncher", oldVersionExe, null, oldIcon));
        // 7. 桌面 Google Play Games .url 快捷方式 -> 应更新 IconFile 与 IconIndex=0。
        var gpgUrl = Path.Combine(desktop, "Endfield GPG.url");
        await File.WriteAllTextAsync(gpgUrl,
            "[InternetShortcut]\r\nURL=googleplaygames://launch/?id=com.gryphline.endfield\r\nIconFile=C:\\old.ico\r\nIconIndex=1\r\n");

        var roots = new ShortcutScanRoot[]
        {
            new(taskbar, MaxDepth: 0, ShortcutLocationKind.TaskbarPinned),
            new(desktop, MaxDepth: 0, ShortcutLocationKind.Desktop),
            new(programs, MaxDepth: 2, ShortcutLocationKind.Programs),
        };

        var refresh = await desktopShortcuts.RefreshShortcutsInRootsAsync(
            launcherExe,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [EndfieldAppCode] = newIcon },
            explicitRoots: roots,
            notifyShell: false,
            appIconPath: appIcon,
            appUserModelId: ownAumid);

        Assert.Equal(4, refresh.Matched);
        Assert.Equal(4, refresh.Updated);
        Assert.Equal(0, refresh.Failed);

        var ownedDesktop = await ShortcutService.ReadShortcutAsync(Path.Combine(desktop, "Arknights Endfield.lnk"));
        Assert.NotNull(ownedDesktop);
        Assert.Equal(Path.GetFullPath(newIcon), ownedDesktop!.Icon, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("", ownedDesktop.AppUserModelId); // 桌面快捷方式不写 AUMID（0x1400A2390）

        var afterForeignExe = await ShortcutService.ReadShortcutAsync(Path.Combine(desktop, "Arknights Endfield (2).lnk"));
        Assert.Equal(Path.GetFullPath(foreignIcon), afterForeignExe!.Icon, StringComparer.OrdinalIgnoreCase);

        var afterForeignAumid = await ShortcutService.ReadShortcutAsync(foreignAumidLink);
        Assert.Equal(Path.GetFullPath(foreignIcon), afterForeignAumid!.Icon, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(foreignAumid, afterForeignAumid.AppUserModelId);

        var programsLauncher = await ShortcutService.ReadShortcutAsync(Path.Combine(programsSub, "HyperLauncher.lnk"));
        Assert.Equal(Path.GetFullPath(appIcon), programsLauncher!.Icon, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ownAumid, programsLauncher.AppUserModelId); // 非桌面快捷方式自动补写空 AUMID

        var tooDeep = await ShortcutService.ReadShortcutAsync(Path.Combine(programsTooDeep, "Too Deep Endfield.lnk"));
        Assert.Equal(Path.GetFullPath(oldIcon), tooDeep!.Icon, StringComparer.OrdinalIgnoreCase);

        var pinnedTaskbar = await ShortcutService.ReadShortcutAsync(Path.Combine(taskbar, "Pinned HyperLauncher.lnk"));
        Assert.Equal(Path.GetFullPath(appIcon), pinnedTaskbar!.Icon, StringComparer.OrdinalIgnoreCase);

        var updatedUrlText = await File.ReadAllTextAsync(gpgUrl);
        Assert.Contains($"IconFile={Path.GetFullPath(newIcon)}", updatedUrlText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IconIndex=0", updatedUrlText, StringComparison.Ordinal);

        // 8. 再次刷新相同图标应全部跳过写入。
        var secondRefresh = await desktopShortcuts.RefreshShortcutsInRootsAsync(
            launcherExe,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [EndfieldAppCode] = newIcon },
            explicitRoots: roots,
            notifyShell: false,
            appIconPath: appIcon,
            appUserModelId: ownAumid);
        Assert.Equal(4, secondRefresh.Matched);
        Assert.Equal(0, secondRefresh.Updated);
        Assert.Equal(0, secondRefresh.Failed);
    }

    [Fact]
    public async Task RepairPinnedTaskbarShortcutsFixesVersionTargetWorkingDirMissingIconAndEmptyAumid()
    {
        using var fixture = new TempFixture();
        var taskbar = Path.Combine(fixture.Root, "taskbar");
        var appDir = Path.Combine(fixture.Root, "app");
        var oldVersionDir = Path.Combine(appDir, "1.7.2");
        Directory.CreateDirectory(taskbar);
        Directory.CreateDirectory(oldVersionDir);

        var launcherExe = Path.Combine(appDir, "HyperLauncher.exe");
        var oldVersionExe = Path.Combine(oldVersionDir, "HyperLauncher.exe");
        var appIcon = Path.Combine(fixture.Root, "app.ico");
        var missingIcon = Path.Combine(fixture.Root, "missing.ico");
        await File.WriteAllBytesAsync(launcherExe, [0x4D, 0x5A]);
        await File.WriteAllBytesAsync(oldVersionExe, [0x4D, 0x5A]);
        await File.WriteAllBytesAsync(appIcon, BuildValidIcoBytes(5));

        const string ownAumid = "hyperlauncher.launcher.repairtest";
        var shortcuts = new ShortcutService(telemetry: null, userDesktopProvider: () => taskbar, commonDesktopProvider: () => null);
        Assert.True(await shortcuts.CreateDesktopShortcutAsync("HyperLauncher", oldVersionExe, null, missingIcon));

        var pinnedPath = Path.Combine(taskbar, "HyperLauncher.lnk");
        var repair = await shortcuts.RepairPinnedTaskbarShortcutsAsync(
            launcherExe,
            appIconPath: appIcon,
            appUserModelId: ownAumid,
            taskbarDirectories: [taskbar]);

        Assert.Equal(1, repair.Matched);
        Assert.Equal(1, repair.Updated);
        Assert.Equal(0, repair.Failed);

        var repaired = await ShortcutService.ReadShortcutAsync(pinnedPath);
        Assert.NotNull(repaired);
        Assert.Equal(Path.GetFullPath(launcherExe), repaired!.Target, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFullPath(appDir) + "\\", repaired.WorkingDirectory, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFullPath(appIcon), repaired.Icon, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ownAumid, repaired.AppUserModelId);
    }

    private static byte[] BuildValidIcoBytes(byte seed)
    {
        // 构造最小的 1x1 32bpp DIB ICO（6B ICONDIR + 16B ICONDIRENTRY + 40B BITMAPINFOHEADER + 8B 像素/掩码）。
        const int dibSize = 40 + 4 + 4;
        var data = new byte[6 + 16 + dibSize];
        data[0] = 0;
        data[1] = 0;
        data[2] = 1;
        data[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), 1);

        data[6] = 1; // width
        data[7] = 1; // height
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10, 2), 1);  // planes
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12, 2), 32); // bpp
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14, 4), dibSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(18, 4), 22);

        var dib = data.AsSpan(22, dibSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.Slice(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.Slice(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.Slice(8, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.Slice(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.Slice(14, 2), 32);
        dib[40] = seed;
        dib[41] = 0x80;
        dib[42] = 0x40;
        dib[43] = 0xFF;
        return data;
    }

    private sealed class FakeIconHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _iconRequestCounts = new(StringComparer.Ordinal);

        public Func<JsonDocument, HttpRequestMessage, string>? BatchResponseFactory { get; set; }
        public HttpStatusCode? ForceBatchStatus { get; set; }
        public Dictionary<string, byte[]> IconPayloads { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> FailIconAttemptsBeforeSuccess { get; } = new(StringComparer.Ordinal);

        public int GetIconRequestCount(string url) =>
            _iconRequestCounts.TryGetValue(url, out var count) ? count : 0;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsolutePath.EndsWith("/api/proxy/batch_proxy", StringComparison.Ordinal) == true)
            {
                if (ForceBatchStatus is { } status)
                    return new HttpResponseMessage(status);

                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var json = BatchResponseFactory?.Invoke(doc, request) ?? """{"proxy_rsps":[]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json),
                };
            }

            if (request.Method == HttpMethod.Get && request.RequestUri is { } uri)
            {
                var key = uri.AbsoluteUri;
                _iconRequestCounts[key] = _iconRequestCounts.TryGetValue(key, out var c) ? c + 1 : 1;

                if (FailIconAttemptsBeforeSuccess.TryGetValue(key, out var failCount) &&
                    _iconRequestCounts[key] <= failCount)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                if (IconPayloads.TryGetValue(key, out var payload))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(payload),
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class TempFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "HyperLauncher.Tests", Guid.NewGuid().ToString("N"));

        public TempFixture() => Directory.CreateDirectory(Root);

        public void Dispose() => DurableFile.TryDeleteDirectory(Root);
    }
}
