using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using HyperSDK.Models;

namespace HyperSDK.Download;

public static class DownloadSelfTest
{
    private const string Mirror = "https://mirrors.aliyun.com/debian/";

    private const string SelfTestUserAgent = "HyperLauncher-SelfTest/0.1";

    private const string ResumeTarget = "dists/stable/main/binary-amd64/Packages.gz";

    private static readonly string[] SmallFiles =
    [
        "README",
        "dists/stable/main/binary-amd64/Release",
        "dists/stable/Release",
        "doc/FAQ/debian-faq.en.txt.gz",
    ];

    public static async Task<int> RunAsync(
        Action<string>? log = null,
        bool includeNetwork = true,
        CancellationToken ct = default)
    {
        log ??= Console.WriteLine;
        var runner = new Runner(log);
        var workspace = Path.Combine(Path.GetTempPath(), "HyperLauncher-I3-SelfTest", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workspace);

        log($"workspace {workspace}");
        log("");

        try
        {
            await runner.RunAsync("md5 primitive", () => Md5PrimitiveAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("manifest path safety", () => PathSafetyAsync(runner)).ConfigureAwait(false);
            await runner.RunAsync("disk-space preflight", () => PreflightAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("fake cdn: fresh queue", () => FakeFreshAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("fake cdn: interrupt and resume", () => FakeResumeAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("fake cdn: server ignores Range", () => FakeIgnoresRangeAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("fake cdn: retry then succeed", () => FakeRetryAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("pause and resume", () => PauseResumeAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("speed cap", () => SpeedCapAsync(runner, workspace, ct)).ConfigureAwait(false);
            await runner.RunAsync("whole-install verification", () => VerifyInstallAsync(runner, workspace, ct)).ConfigureAwait(false);

            if (includeNetwork)
            {
                await runner.RunAsync("network: fresh queue from a public mirror",
                    () => NetworkFreshAsync(runner, workspace, ct)).ConfigureAwait(false);
                await runner.RunAsync("network: INTERRUPT AND RESUME (the proof)",
                    () => NetworkResumeAsync(runner, workspace, ct)).ConfigureAwait(false);
            }
            else
            {
                log("skipping the network checks by request");
            }
        }
        finally
        {
            TryDeleteTree(workspace);
        }

        log("");
        log($"{runner.Passed} passed, {runner.Failed} failed");
        return runner.Failed;
    }

    private static async Task Md5PrimitiveAsync(Runner r, string workspace, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes("HyperLauncher download engine self-test");
        var path = Path.Combine(workspace, "md5-probe.bin");
        await File.WriteAllBytesAsync(path, payload, ct).ConfigureAwait(false);

        var independent = Convert.ToHexStringLower(MD5.HashData(payload));
        var streamed = await new IntegrityVerifier().ComputeMd5Async(path, ct).ConfigureAwait(false);

        r.Check(streamed == independent, $"streaming md5 {streamed} == one-shot md5 {independent}");
        r.Check(streamed is { Length: 32 }, "digest is 32 hex characters");
        r.Check(streamed == streamed?.ToLowerInvariant(), "digest is lowercase");

        var upper = independent.ToUpperInvariant();
        var matches = await new IntegrityVerifier().MatchesAsync(path, payload.Length, upper, ct).ConfigureAwait(false);
        r.Check(matches, "comparison against an uppercase manifest hash is case-insensitive");
    }

    private static Task PathSafetyAsync(Runner r)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "root"));

        r.Check(Throws(() => PathSafety.ResolveUnderRoot(root, "../escape.txt")), "'..' is rejected");
        r.Check(Throws(() => PathSafety.ResolveUnderRoot(root, "a/../../escape.txt")), "nested '..' is rejected");
        r.Check(Throws(() => PathSafety.ResolveUnderRoot(root, "C:/windows/system32/x")), "a drive-qualified path is rejected");
        r.Check(Throws(() => PathSafety.ResolveUnderRoot(root, "/etc/passwd")), "a rooted path is rejected");

        var ok = PathSafety.ResolveUnderRoot(root, "Endfield_Data/StreamingAssets/VFS/24ED34CF/x.chk");
        r.Check(ok.StartsWith(root, StringComparison.OrdinalIgnoreCase), "a normal manifest path resolves under the root");

        var url = CdnUrlBuilder.Combine(new Uri("https://beyond.hycdn.cn/KEY/1.2/resource/Windows/main/v_t/files"), "VFS/A/B.chk");
        r.Check(url.AbsoluteUri == "https://beyond.hycdn.cn/KEY/1.2/resource/Windows/main/v_t/files/VFS/A/B.chk",
            $"a prefix missing its trailing slash still builds {url.AbsoluteUri}");

        return Task.CompletedTask;
    }

    private static async Task PreflightAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "preflight");
        Directory.CreateDirectory(root);

        var handler = new FakeCdnHandler();
        handler.Add("huge.bin", 1024);

        var options = new DownloadEngineOptions { FreeSpaceMarginBytes = 0 };
        using var http = new HttpClient(handler);
        using var engine = new DownloadEngine(http, options);

        var session = new DownloadSession
        {
            SessionId = "preflight",
            InstallRoot = root,
            Items = [new DownloadItem { RelativePath = "huge.bin", Url = FakeCdnHandler.UriFor("huge.bin"), Size = long.MaxValue / 4 }],
        };

        var threw = false;
        try
        {
            await engine.RunAsync(session, null, ct).ConfigureAwait(false);
        }
        catch (InsufficientDiskSpaceException ex)
        {
            threw = true;
            r.Log($"  refused: {ex.Message}");
        }

        r.Check(threw, "an impossible size fails the preflight");
        r.Check(handler.RequestCount == 0, $"no request was issued before failing ({handler.RequestCount})");
        r.Check(DiskSpacePreflight.AvailableFreeSpace(root) > 0, "free space is readable for the workspace volume");
    }

    private static async Task FakeFreshAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "fake-fresh");
        var handler = new FakeCdnHandler();
        var items = new List<DownloadItem>
        {
            handler.AddItem("a/one.bin", 0),
            handler.AddItem("a/two.bin", 1),
            handler.AddItem("b/three.bin", 65_536),
            handler.AddItem("b/c/four.bin", 3_000_000),
        };

        using var http = new HttpClient(handler);
        using var engine = new DownloadEngine(http, new DownloadEngineOptions { Log = r.Log });

        var result = await engine.RunAsync(
            new DownloadSession { SessionId = "fresh", InstallRoot = root, Items = items }, null, ct).ConfigureAwait(false);

        r.Check(result.Success, $"outcome {result.Outcome}, {result.Failures.Count} failure(s)");
        r.Check(result.FilesPlaced == 4, $"4 files placed ({result.FilesPlaced})");
        r.Check(handler.RequestCount == 3, $"the zero-byte entry cost no request ({handler.RequestCount} requests for 4 files)");

        foreach (var item in items)
        {
            var full = Path.Combine(root, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var actual = await new IntegrityVerifier().ComputeMd5Async(full, ct).ConfigureAwait(false);
            r.Check(actual == item.Md5, $"{item.RelativePath} hashes to {actual}");
        }

        r.Check(CountStagingArtefacts(root) == 0, "no .hlpart or sidecar survives a clean run");

        handler.RequestCount = 0;
        var again = await engine.RunAsync(
            new DownloadSession { SessionId = "fresh", InstallRoot = root, Items = items }, null, ct).ConfigureAwait(false);
        r.Check(again.FilesAlreadyPresent == 4 && handler.RequestCount == 0, "re-running fetches nothing");
    }

    private static async Task FakeResumeAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "fake-resume");
        var handler = new FakeCdnHandler { TruncateBodyAfter = 400_000 };
        var item = handler.AddItem("big.bin", 2_000_000);
        var session = new DownloadSession { SessionId = "resume", InstallRoot = root, Items = [item] };

        using var http = new HttpClient(handler);
        using (var engine = new DownloadEngine(http, new DownloadEngineOptions { MaxAttemptsPerFile = 1, Log = r.Log }))
        {
            var first = await engine.RunAsync(session, null, ct).ConfigureAwait(false);
            r.Check(first.Outcome == DownloadOutcome.Failed, $"a truncated body fails the file ({first.Outcome})");
        }

        var part = Path.Combine(root, "big.bin" + PathSafety.PartExtension);
        var staged = new FileInfo(part).Length;
        r.Check(staged is > 0 and < 2_000_000, $"a resumable partial survives: {staged:N0} of 2,000,000 bytes");
        r.Check(File.Exists(Path.Combine(root, "big.bin" + PathSafety.StateExtension)), "the sidecar survives beside it");

        handler.TruncateBodyAfter = null;
        handler.RangeHeaders.Clear();

        using (var engine = new DownloadEngine(http, new DownloadEngineOptions { Log = r.Log }))
        {
            var second = await engine.RunAsync(session, null, ct).ConfigureAwait(false);
            r.Check(second.Success, $"the resumed run succeeds ({second.Outcome})");
            r.Check(second.BytesTransferred == 2_000_000 - staged,
                $"only the tail was refetched: {second.BytesTransferred:N0} == 2,000,000 - {staged:N0}");
        }

        r.Check(handler.RangeHeaders.Contains($"bytes={staged}-"),
            $"the resumed request carried 'Range: bytes={staged}-'");
        r.Check(handler.LastStatus == 206, $"the origin answered 206 ({handler.LastStatus})");

        var actual = await new IntegrityVerifier().ComputeMd5Async(Path.Combine(root, "big.bin"), ct).ConfigureAwait(false);
        r.Check(actual == item.Md5, $"the resumed file hashes to {actual}, matching the manifest");
    }

    private static async Task FakeIgnoresRangeAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "fake-ignore-range");
        var handler = new FakeCdnHandler { TruncateBodyAfter = 300_000 };
        var item = handler.AddItem("stubborn.bin", 1_500_000);
        var session = new DownloadSession { SessionId = "ignore-range", InstallRoot = root, Items = [item] };

        using var http = new HttpClient(handler);
        using (var engine = new DownloadEngine(http, new DownloadEngineOptions { MaxAttemptsPerFile = 1, Log = r.Log }))
        {
            await engine.RunAsync(session, null, ct).ConfigureAwait(false);
        }

        var staged = new FileInfo(Path.Combine(root, "stubborn.bin" + PathSafety.PartExtension)).Length;
        r.Check(staged > 0, $"{staged:N0} bytes staged before the interruption");

        handler.TruncateBodyAfter = null;
        handler.IgnoreRange = true;

        using (var engine = new DownloadEngine(http, new DownloadEngineOptions { Log = r.Log }))
        {
            var second = await engine.RunAsync(session, null, ct).ConfigureAwait(false);
            r.Check(second.Success, $"the file still completes ({second.Outcome})");
            r.Check(second.BytesTransferred == 1_500_000,
                $"the whole file was refetched, not appended: {second.BytesTransferred:N0} bytes");
        }

        r.Check(handler.LastStatus == 200, "the origin answered 200 to a Range request");

        var full = Path.Combine(root, "stubborn.bin");
        r.Check(new FileInfo(full).Length == 1_500_000, "the result is exactly one file long, not one and a bit");

        var actual = await new IntegrityVerifier().ComputeMd5Async(full, ct).ConfigureAwait(false);
        r.Check(actual == item.Md5, $"the restarted file hashes to {actual}");
    }

    private static async Task FakeRetryAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "fake-retry");
        var handler = new FakeCdnHandler { FailNextWithStatus = 503, FailCount = 2 };
        var item = handler.AddItem("flaky.bin", 250_000);

        using var http = new HttpClient(handler);
        using var engine = new DownloadEngine(http, new DownloadEngineOptions
        {
            RetryBaseDelay = TimeSpan.FromMilliseconds(20),
            Log = r.Log,
        });

        var result = await engine.RunAsync(
            new DownloadSession { SessionId = "retry", InstallRoot = root, Items = [item] }, null, ct).ConfigureAwait(false);

        r.Check(result.Success, $"two 503s then a 200 still completes ({result.Outcome})");
        r.Check(handler.RequestCount == 3, $"exactly 3 attempts were made ({handler.RequestCount})");

        var fatal = new FakeCdnHandler { FailNextWithStatus = 403, FailCount = 99 };
        var forbidden = fatal.AddItem("denied.bin", 1024);
        using var http2 = new HttpClient(fatal);
        using var engine2 = new DownloadEngine(http2, new DownloadEngineOptions { RetryBaseDelay = TimeSpan.FromMilliseconds(5) });

        var denied = await engine2.RunAsync(
            new DownloadSession { SessionId = "denied", InstallRoot = Path.Combine(workspace, "fake-403"), Items = [forbidden] },
            null, ct).ConfigureAwait(false);

        r.Check(denied.Outcome == DownloadOutcome.Failed, "403 fails the file");
        r.Check(fatal.RequestCount == 1, $"403 is not retried ({fatal.RequestCount} request)");
        r.Check(denied.Failures.Count == 1 && denied.Failures[0].HttpStatus == 403,
            $"the failure names the status: {(denied.Failures is [var first, ..] ? first : null)}");
    }

    private static async Task PauseResumeAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "pause");
        var handler = new FakeCdnHandler { PerChunkDelay = TimeSpan.FromMilliseconds(20) };
        var item = handler.AddItem("paused.bin", 4_000_000);
        var session = new DownloadSession { SessionId = "pause", InstallRoot = root, Items = [item] };

        using var http = new HttpClient(handler);
        using var engine = new DownloadEngine(http, new DownloadEngineOptions { Log = r.Log });

        var run = engine.RunAsync(session, null, ct);
        await Task.Delay(300, ct).ConfigureAwait(false);
        engine.Pause();
        var paused = await run.ConfigureAwait(false);

        r.Check(paused.Outcome == DownloadOutcome.Paused, $"outcome is Paused ({paused.Outcome})");

        var staged = new FileInfo(Path.Combine(root, "paused.bin" + PathSafety.PartExtension)).Length;
        r.Check(staged is > 0 and < 4_000_000, $"{staged:N0} bytes were kept");

        var sidecar = ResumeStore.TryReadPartialState(Path.Combine(root, "paused.bin"));
        r.Check(sidecar is { CleanStop: true }, $"the sidecar records a clean stop: {(sidecar is null ? "missing" : ResumeStore.Describe(sidecar))}");

        handler.PerChunkDelay = TimeSpan.Zero;
        var resumed = await engine.RunAsync(session, null, ct).ConfigureAwait(false);
        r.Check(resumed.Success, $"resuming the same engine completes ({resumed.Outcome})");

        var actual = await new IntegrityVerifier().ComputeMd5Async(Path.Combine(root, "paused.bin"), ct).ConfigureAwait(false);
        r.Check(actual == item.Md5, $"the file hashes to {actual}");
    }

    private static async Task SpeedCapAsync(Runner r, string workspace, CancellationToken ct)
    {
        const long cap = 512 * 1024;
        const int size = 1_400_000;

        var root = Path.Combine(workspace, "speed");
        var handler = new FakeCdnHandler();
        var item = handler.AddItem("capped.bin", size);

        using var http = new HttpClient(handler);
        using var engine = new DownloadEngine(http, new DownloadEngineOptions { SpeedLimitBytesPerSecond = cap });

        var started = Stopwatch.GetTimestamp();
        var result = await engine.RunAsync(
            new DownloadSession { SessionId = "speed", InstallRoot = root, Items = [item] }, null, ct).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started);

        r.Check(result.Success, "the capped transfer completes");

        var floor = TimeSpan.FromSeconds((double)(size - cap) / cap);
        var sustained = (size - cap) / elapsed.TotalSeconds;
        r.Check(elapsed >= floor,
            $"{size:N0} B at a {cap / 1024:N0} KiB/s cap took {elapsed.TotalSeconds:0.00}s (floor {floor.TotalSeconds:0.00}s); " +
            $"sustained {sustained / 1024:N0} KiB/s after the opening burst");

        engine.SpeedLimitBytesPerSecond = 0;
        r.Check(engine.SpeedLimitBytesPerSecond == 0, "the cap can be cleared while the engine is alive");
    }

    private static async Task VerifyInstallAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "verify");
        var handler = new FakeCdnHandler();
        var items = new List<DownloadItem>
        {
            handler.AddItem("good.bin", 40_000),
            handler.AddItem("corrupt.bin", 40_000),
            handler.AddItem("missing.bin", 40_000),
            handler.AddItem("short.bin", 40_000),
        };

        using var http = new HttpClient(handler);
        using var engine = new DownloadEngine(http);
        await engine.RunAsync(new DownloadSession { SessionId = "verify", InstallRoot = root, Items = items }, null, ct)
            .ConfigureAwait(false);

        var manifest = items.Select(i => new ManifestEntry { Path = i.RelativePath, Md5 = i.Md5, Size = i.Size }).ToList();

        var corrupt = Path.Combine(root, "corrupt.bin");
        var bytes = await File.ReadAllBytesAsync(corrupt, ct).ConfigureAwait(false);
        bytes[12_345] ^= 0xFF;
        await File.WriteAllBytesAsync(corrupt, bytes, ct).ConfigureAwait(false);
        File.Delete(Path.Combine(root, "missing.bin"));
        await File.WriteAllBytesAsync(Path.Combine(root, "short.bin"), bytes.AsMemory(0, 999).ToArray(), ct).ConfigureAwait(false);

        var report = await new IntegrityVerifier().VerifyInstallAsync(root, manifest, null, ct).ConfigureAwait(false);

        r.Check(report.FilesChecked == 4, $"4 files checked ({report.FilesChecked})");
        r.Check(report.Repairs.Count == 3, $"3 repairs found ({report.Repairs.Count})");
        foreach (var repair in report.Repairs) r.Log($"  {repair}");

        r.Check(Reason(report, "corrupt.bin") == RepairReason.HashMismatch, "corrupt.bin is a hash mismatch");
        r.Check(Reason(report, "missing.bin") == RepairReason.Missing, "missing.bin is missing");
        r.Check(Reason(report, "short.bin") == RepairReason.SizeMismatch, "short.bin is a size mismatch");
        r.Check(report.RepairPaths.Count == 3 && !report.IsComplete, "the repair list is ready to re-queue");

        var repairItems = items.Where(i => report.RepairPaths.Contains(i.RelativePath)).ToList();
        var healed = await engine.RunAsync(
            new DownloadSession { SessionId = "verify", InstallRoot = root, Items = repairItems }, null, ct).ConfigureAwait(false);

        r.Check(healed.Success, $"the repair run succeeds ({healed.Outcome})");

        var after = await new IntegrityVerifier().VerifyInstallAsync(root, manifest, null, ct).ConfigureAwait(false);
        r.Check(after.IsComplete, $"the install verifies clean afterwards ({after.Repairs.Count} repairs)");
    }

    private static async Task NetworkFreshAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "net-fresh");
        var baseUri = new Uri(Mirror);

        using var reference = NewReferenceClient(TimeSpan.FromSeconds(60));
        var items = new List<DownloadItem>();

        foreach (var name in SmallFiles)
        {
            var url = new Uri(baseUri, name);
            var body = await reference.GetByteArrayAsync(url, ct).ConfigureAwait(false);
            var md5 = Convert.ToHexStringLower(MD5.HashData(body));
            r.Log($"  reference {name}: {body.Length:N0} B, md5 {md5}");
            items.Add(new DownloadItem { RelativePath = name, Url = url, Size = body.Length, Md5 = md5 });
        }

        using var engine = new DownloadEngine(new DownloadEngineOptions { UserAgent = SelfTestUserAgent, Log = r.Log });
        var result = await engine.RunAsync(
            new DownloadSession { SessionId = "net-fresh", InstallRoot = root, Items = items }, null, ct).ConfigureAwait(false);

        r.Check(result.Success, $"outcome {result.Outcome}, {result.Failures.Count} failure(s)");
        r.Check(result.FilesPlaced == items.Count, $"{items.Count} files placed ({result.FilesPlaced})");

        foreach (var item in items)
        {
            var full = Path.Combine(root, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var actual = await new IntegrityVerifier().ComputeMd5Async(full, ct).ConfigureAwait(false);
            r.Check(actual == item.Md5, $"{item.RelativePath} == {item.Md5}");
        }

        r.Check(CountStagingArtefacts(root) == 0, "no staging artefacts remain");
    }

    private static async Task NetworkResumeAsync(Runner r, string workspace, CancellationToken ct)
    {
        var root = Path.Combine(workspace, "net-resume");
        var url = new Uri(new Uri(Mirror), ResumeTarget);

        using var reference = NewReferenceClient(TimeSpan.FromSeconds(120));
        var body = await reference.GetByteArrayAsync(url, ct).ConfigureAwait(false);
        var expected = Convert.ToHexStringLower(MD5.HashData(body));
        r.Log($"  reference: {url}");
        r.Log($"  reference: {body.Length:N0} bytes, md5 {expected} (stock HttpClient + MD5.HashData)");

        var item = new DownloadItem { RelativePath = ResumeTarget, Url = url, Size = body.Length, Md5 = expected };
        var session = new DownloadSession { SessionId = "net-resume", InstallRoot = root, Items = [item] };
        var destination = Path.Combine(root, ResumeTarget.Replace('/', Path.DirectorySeparatorChar));
        var partPath = destination + PathSafety.PartExtension;

        using var kill = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var trigger = body.Length / 4;
        var interrupted = false;

        var watcher = new Watcher(state =>
        {
            if (interrupted || state.Step != DownloadPhase.Download) return;
            if (state.Progress is { } p && p.Value >= trigger)
            {
                interrupted = true;
                r.Log($"  interrupting at {p.Value:N0} bytes ({p.Percent}%), speed {p.Speed / 1024:N0} KiB/s, eta {p.RemainingTime:0.0}s");
                kill.Cancel();
            }
        });

        var killed = false;
        using (var engine = new DownloadEngine(new DownloadEngineOptions
        {
            SpeedLimitBytesPerSecond = 2 * 1024 * 1024,
            ProgressInterval = TimeSpan.FromMilliseconds(200),
            UserAgent = SelfTestUserAgent,
            Log = r.Log,
        }))
        {
            try
            {
                await engine.RunAsync(session, watcher, kill.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                killed = true;
            }
        }

        r.Check(killed, "run 1 was killed mid-transfer");

        var staged = new FileInfo(partPath).Length;
        r.Check(staged is > 0, $"run 1 left {staged:N0} bytes in {Path.GetFileName(partPath)}");
        r.Check(staged < body.Length, $"the partial is short of the full {body.Length:N0} bytes");
        r.Check(!File.Exists(destination), "nothing was placed at the destination: a partial can never masquerade as complete");

        var sidecar = ResumeStore.TryReadPartialState(destination);
        r.Check(sidecar is not null, $"the sidecar describes it: {(sidecar is null ? "missing" : ResumeStore.Describe(sidecar))}");

        using var restarted = new DownloadEngine(new DownloadEngineOptions { UserAgent = SelfTestUserAgent, Log = r.Log });
        var result = await restarted.RunAsync(session, null, ct).ConfigureAwait(false);

        r.Check(result.Success, $"run 2 outcome {result.Outcome}, {result.Failures.Count} failure(s)");
        r.Check(result.BytesAlreadyPresent == staged, $"run 2 started from the {staged:N0} bytes on disk");
        r.Check(result.BytesTransferred == body.Length - staged,
            $"run 2 fetched only the remaining {body.Length - staged:N0} bytes (transferred {result.BytesTransferred:N0})");

        var actual = await new IntegrityVerifier().ComputeMd5Async(destination, ct).ConfigureAwait(false);
        r.Check(new FileInfo(destination).Length == body.Length, $"the joined file is {body.Length:N0} bytes");
        r.Check(actual == expected, $"RESUMED FILE MD5 {actual} == REFERENCE MD5 {expected}");

        var onDisk = await File.ReadAllBytesAsync(destination, ct).ConfigureAwait(false);
        r.Check(onDisk.AsSpan().SequenceEqual(body), "the joined file is byte-identical to the reference download");
        r.Check(CountStagingArtefacts(root) == 0, "the staging file and sidecar were cleaned up");
    }

    private static HttpClient NewReferenceClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(SelfTestUserAgent);
        return client;
    }

    private static RepairReason? Reason(VerificationReport report, string path) =>
        report.Repairs.FirstOrDefault(x => x.RelativePath == path)?.Reason;

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (UnsafeManifestPathException)
        {
            return true;
        }
    }

    private static int CountStagingArtefacts(string root)
    {
        if (!Directory.Exists(root)) return 0;
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Count(p => p.EndsWith(PathSafety.PartExtension, StringComparison.OrdinalIgnoreCase)
                     || p.EndsWith(PathSafety.StateExtension, StringComparison.OrdinalIgnoreCase));
    }

    private static void TryDeleteTree(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class Watcher(Action<DownloadState> onReport) : IProgress<DownloadState>
    {
        public void Report(DownloadState value) => onReport(value);
    }

    private sealed class Runner(Action<string> log)
    {
        public int Passed { get; private set; }
        public int Failed { get; private set; }

        public void Log(string message) => log("    " + message);

        public void Check(bool condition, string description)
        {
            if (condition) Passed++;
            else Failed++;
            log($"  [{(condition ? "PASS" : "FAIL")}] {description}");
        }

        public async Task RunAsync(string name, Func<Task> body)
        {
            log($"== {name}");
            var started = Stopwatch.GetTimestamp();
            try
            {
                await body().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Failed++;
                log($"  [FAIL] threw {ex.GetType().Name}: {ex.Message}");
            }

            log($"   ({Stopwatch.GetElapsedTime(started).TotalSeconds:0.00}s)");
            log("");
        }
    }

    private sealed class FakeCdnHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = [with(StringComparer.Ordinal)];
        private readonly Lock _gate = new();

        public int RequestCount;
        public int LastStatus;
        public bool IgnoreRange;
        public int? TruncateBodyAfter;
        public int FailNextWithStatus;
        public int FailCount;
        public TimeSpan PerChunkDelay;
        public List<string> RangeHeaders { get; } = [];

        public static Uri UriFor(string name) => new("https://fake.invalid/" + name);

        public byte[] Add(string name, int size)
        {
            var bytes = new byte[size];

            uint x = 0x9E3779B9 ^ (uint)name.GetHashCode(StringComparison.Ordinal);
            for (var i = 0; i < size; i++)
            {
                x = (x * 1664525) + 1013904223;
                bytes[i] = (byte)(x >> 24);
            }

            _files[name] = bytes;
            return bytes;
        }

        public DownloadItem AddItem(string name, int size)
        {
            var bytes = Add(name, size);
            return new DownloadItem
            {
                RelativePath = name,
                Url = UriFor(name),
                Size = size,
                Md5 = Convert.ToHexStringLower(MD5.HashData(bytes)),
            };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_gate) RequestCount++;

            var name = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (!_files.TryGetValue(name, out var body))
                return Status(HttpStatusCode.NotFound);

            if (FailCount > 0)
            {
                FailCount--;
                return Status((HttpStatusCode)FailNextWithStatus);
            }

            var from = 0L;
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range?.From is { } requested)
            {
                lock (_gate) RangeHeaders.Add($"bytes={requested}-");
                if (requested > body.Length) return Status(HttpStatusCode.RequestedRangeNotSatisfiable);
                if (!IgnoreRange) from = requested;
            }

            var slice = body.AsMemory((int)from);
            var partial = from > 0;

            var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new ScriptedStream(slice, TruncateBodyAfter, PerChunkDelay)),
            };

            response.Headers.AcceptRanges.Add("bytes");
            response.Headers.ETag = new EntityTagHeaderValue($"\"{body.Length:x}-{name.Length:x}\"");
            response.Content.Headers.ContentLength = slice.Length;
            response.Content.Headers.LastModified = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            if (partial)
            {
                response.Content.Headers.ContentRange =
                    new ContentRangeHeaderValue(from, body.Length - 1, body.Length);
            }

            LastStatus = (int)response.StatusCode;
            await Task.Yield();
            return response;
        }

        private HttpResponseMessage Status(HttpStatusCode code)
        {
            LastStatus = (int)code;
            return new HttpResponseMessage(code) { Content = new ByteArrayContent([]) };
        }
    }

    private sealed class ScriptedStream(ReadOnlyMemory<byte> payload, int? truncateAfter, TimeSpan perChunkDelay) : Stream
    {
        private const int ChunkSize = 64 * 1024;
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (perChunkDelay > TimeSpan.Zero) await Task.Delay(perChunkDelay, ct).ConfigureAwait(false);
            else await Task.Yield();

            return Read(buffer.Span);
        }

        public override int Read(Span<byte> buffer)
        {
            var remaining = payload.Length - _position;
            if (remaining <= 0) return 0;

            var count = Math.Min(Math.Min(buffer.Length, ChunkSize), remaining);
            if (truncateAfter is { } cap) count = Math.Min(count, Math.Max(cap - _position, 0));

            if (count == 0)
                throw new HttpIOException(HttpRequestError.ResponseEnded, "connection reset by peer (simulated)");

            payload.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
