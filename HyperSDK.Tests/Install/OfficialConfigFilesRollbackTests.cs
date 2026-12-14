using System.Security.Cryptography;
using HyperSDK.Install;
using Xunit;

namespace HyperSDK.Tests.Install;

public sealed class OfficialConfigFilesRollbackTests
{
    [Fact]
    public async Task MatchingMd5SkipsDownloadCaseInsensitively()
    {
        using var fixture = new TempFixture();
        var root = Path.Combine(fixture.Root, "game");
        var remote = Path.Combine(fixture.Root, "remote");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(remote);

        var bytesA = "patch-manifest-v2"u8.ToArray();
        var bytesB = "verify-manifest-v2"u8.ToArray();
        var targetA = Path.Combine(root, "patch.json");
        var targetB = Path.Combine(root, "verify_files");
        await File.WriteAllBytesAsync(targetA, bytesA);
        await File.WriteAllBytesAsync(targetB, bytesB);

        var downloader = new CountingDownloader();
        var result = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            [
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.PatchJsonFile,
                    TargetPath = targetA,
                    DownloadUrl = new Uri(Path.Combine(remote, "patch.json")),
                    ServerMd5 = Md5Hex(bytesA).ToUpperInvariant(),
                },
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.VerifyFiles,
                    TargetPath = targetB,
                    DownloadUrl = new Uri(Path.Combine(remote, "verify_files")),
                    ServerMd5 = Md5Hex(bytesB),
                },
            ],
            downloader,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(OfficialConfigCheckReason.Success, result.Reason);
        Assert.Equal(0, downloader.Calls);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal(0, result.AppliedFiles);
        Assert.Equal(2, result.SkippedFiles);
        Assert.Equal(bytesA, await File.ReadAllBytesAsync(targetA));
        Assert.Equal(bytesB, await File.ReadAllBytesAsync(targetB));
    }

    [Fact]
    public async Task DownloadWritesPartRenamesToDlTmpRetriesUpToThreeTimesAndCleansOnGiveUp()
    {
        using var fixture = new TempFixture();
        var root = Path.Combine(fixture.Root, "game");
        var remote = Path.Combine(fixture.Root, "remote");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(remote);

        var oldA = "old-patch"u8.ToArray();
        var oldB = "old-verify"u8.ToArray();
        var newA = "new-patch-payload"u8.ToArray();
        var newB = "new-verify-payload"u8.ToArray();
        var targetA = Path.Combine(root, "patch.json");
        var targetB = Path.Combine(root, "verify_files");
        await File.WriteAllBytesAsync(targetA, oldA);
        await File.WriteAllBytesAsync(targetB, oldB);

        var remoteA = Path.Combine(remote, "patch.json");
        var remoteB = Path.Combine(remote, "verify_files");
        await File.WriteAllBytesAsync(remoteA, newA);
        await File.WriteAllBytesAsync(remoteB, newB);

        // 1. 第一项失败 3 次、第 4 次成功（对应 QtExtFileListDownload maxRetry = 3）；验证实际写入的是 *_dl_tmp.part。
        var transientDownloader = new ScriptedDownloader(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["patch.json_dl_tmp"] = 3,
            ["verify_files_dl_tmp"] = 0,
        });

        var okResult = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            [
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.PatchJsonFile,
                    TargetPath = targetA,
                    DownloadUrl = new Uri(remoteA),
                    ServerMd5 = Md5Hex(newA),
                },
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.VerifyFiles,
                    TargetPath = targetB,
                    DownloadUrl = new Uri(remoteB),
                    ServerMd5 = Md5Hex(newB),
                },
            ],
            transientDownloader,
            CancellationToken.None);

        Assert.True(okResult.Succeeded);
        Assert.Equal(OfficialConfigCheckReason.Success, okResult.Reason);
        Assert.Equal(4, transientDownloader.AttemptsByRelative["patch.json_dl_tmp"]);
        Assert.Equal(1, transientDownloader.AttemptsByRelative["verify_files_dl_tmp"]);
        Assert.All(transientDownloader.ObservedDestinations, dest => Assert.EndsWith("_dl_tmp.part", dest, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(newA, await File.ReadAllBytesAsync(targetA));
        Assert.Equal(newB, await File.ReadAllBytesAsync(targetB));
        Assert.Empty(Directory.EnumerateFiles(root, "*_dl_tmp*"));
        Assert.Empty(Directory.EnumerateFiles(root, "*_bak*"));

        // 2. 复位旧内容；第二项连续失败 4 次（超过 3 次重试），应返回 DownloadFailed(8)、不碰目标、清理所有 _dl_tmp 和 .part。
        await File.WriteAllBytesAsync(targetA, oldA);
        await File.WriteAllBytesAsync(targetB, oldB);

        var failingDownloader = new ScriptedDownloader(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["patch.json_dl_tmp"] = 0,
            ["verify_files_dl_tmp"] = 10,
        });

        var failResult = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            [
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.PatchJsonFile,
                    TargetPath = targetA,
                    DownloadUrl = new Uri(remoteA),
                    ServerMd5 = Md5Hex(newA),
                },
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.VerifyFiles,
                    TargetPath = targetB,
                    DownloadUrl = new Uri(remoteB),
                    ServerMd5 = Md5Hex(newB),
                },
            ],
            failingDownloader,
            CancellationToken.None);

        Assert.False(failResult.Succeeded);
        Assert.Equal(OfficialConfigCheckReason.DownloadFailed, failResult.Reason);
        Assert.Equal(1, failingDownloader.AttemptsByRelative["patch.json_dl_tmp"]);
        Assert.Equal(4, failingDownloader.AttemptsByRelative["verify_files_dl_tmp"]);
        Assert.Equal(oldA, await File.ReadAllBytesAsync(targetA));
        Assert.Equal(oldB, await File.ReadAllBytesAsync(targetB));
        Assert.Empty(Directory.EnumerateFiles(root, "*_dl_tmp*"));
        Assert.Empty(Directory.EnumerateFiles(root, "*_bak*"));
    }

    [Fact]
    public async Task PrepareDownloadFileNameFallsBackToNumberedSuffixWhenDefaultTempLocked()
    {
        using var fixture = new TempFixture();
        var root = Path.Combine(fixture.Root, "game");
        var remote = Path.Combine(fixture.Root, "remote");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(remote);

        var lockedTemp = Path.Combine(root, "patch.json_dl_tmp");
        await File.WriteAllBytesAsync(lockedTemp, "locked"u8.ToArray());

        var newPayload = "fresh-patch"u8.ToArray();
        var remoteA = Path.Combine(remote, "patch.json");
        await File.WriteAllBytesAsync(remoteA, newPayload);

        var targetA = Path.Combine(root, "patch.json");
        var ops = new RecordingFileOps
        {
            RefuseDeletePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { lockedTemp },
        };
        var downloader = new ScriptedDownloader([]);

        var result = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            [
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.PatchJsonFile,
                    TargetPath = targetA,
                    DownloadUrl = new Uri(remoteA),
                    ServerMd5 = Md5Hex(newPayload),
                },
            ],
            downloader,
            CancellationToken.None,
            ops);

        Assert.True(result.Succeeded);
        Assert.Contains(Path.Combine(root, "patch.json_dl_tmp_1.part"), downloader.ObservedDestinations);
        Assert.Equal(newPayload, await File.ReadAllBytesAsync(targetA));
        Assert.True(File.Exists(lockedTemp));
    }

    [Fact]
    public async Task ApplyFailureRollsBackInExactReverseOrderWithLocalTimestampsAsideAndBakPreservation()
    {
        using var fixture = new TempFixture();
        var root = Path.Combine(fixture.Root, "game");
        var remote = Path.Combine(fixture.Root, "remote");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(remote);

        var oldA = "old-new-game-files"u8.ToArray();
        var oldC = "old-patch-json"u8.ToArray();
        var newA = "v2-new-game-files"u8.ToArray();
        var newB = "v2-verify-files"u8.ToArray();
        var newC = "v2-patch-json"u8.ToArray();

        var targetA = Path.Combine(root, "new_game_files");
        var targetB = Path.Combine(root, "verify_files"); // 原先不存在
        var targetC = Path.Combine(root, "patch.json");
        await File.WriteAllBytesAsync(targetA, oldA);
        await File.WriteAllBytesAsync(targetC, oldC);

        var remoteA = Path.Combine(remote, "new_game_files");
        var remoteB = Path.Combine(remote, "verify_files");
        var remoteC = Path.Combine(remote, "patch.json");
        await File.WriteAllBytesAsync(remoteA, newA);
        await File.WriteAllBytesAsync(remoteB, newB);
        await File.WriteAllBytesAsync(remoteC, newC);

        var tick = 0;
        DateTime Clock() => new DateTime(2026, 12, 14, 19, 30, 0, DateTimeKind.Local).AddMilliseconds(++tick);

        // 模拟：
        // - 第 3 项 patch.json 在备份成功后，把 patch.json_dl_tmp 移入 patch.json 失败 -> 单项立刻恢复 patch.json 的 _bak；
        // - 进入逆序回滚：先删 verify_files（原无旧文件），再回滚 new_game_files（首次删除被拒绝 -> 触发 _MoveAside，再恢复 _bak）。
        var ops = new RecordingFileOps
        {
            FailMoveToTarget = targetC,
            RefuseDeleteOncePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetA },
        };

        OfficialConfigFileSpec[] specs =
        [
            new OfficialConfigFileSpec
            {
                Type = OfficialConfigFileType.NewGameFiles,
                TargetPath = targetA,
                DownloadUrl = new Uri(remoteA),
                ServerMd5 = Md5Hex(newA),
            },
            new OfficialConfigFileSpec
            {
                Type = OfficialConfigFileType.VerifyFiles,
                TargetPath = targetB,
                DownloadUrl = new Uri(remoteB),
                ServerMd5 = Md5Hex(newB),
            },
            new OfficialConfigFileSpec
            {
                Type = OfficialConfigFileType.PatchJsonFile,
                TargetPath = targetC,
                DownloadUrl = new Uri(remoteC),
                ServerMd5 = Md5Hex(newC),
            },
        ];

        var failResult = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            specs, new LocalFileDownloader(), CancellationToken.None, ops, Clock);

        Assert.False(failResult.Succeeded);
        Assert.Equal(OfficialConfigCheckReason.ApplyFailed, failResult.Reason);
        Assert.Equal(2, failResult.RolledBackFiles);

        // 验证三项状态完整回滚
        Assert.Equal(oldA, await File.ReadAllBytesAsync(targetA));
        Assert.False(File.Exists(targetB));
        Assert.Equal(oldC, await File.ReadAllBytesAsync(targetC));

        // 验证 _bak 命名格式为官方逐文件实时本地时间戳 <dest>_yyyy_MM_dd_HH_mm_ss_fff_bak
        Assert.Contains(ops.Moves, m => m.Destination.EndsWith("new_game_files_2026_12_14_19_30_00_001_bak", StringComparison.Ordinal));
        Assert.Contains(ops.Moves, m => m.Destination.EndsWith("patch.json_2026_12_14_19_30_00_002_bak", StringComparison.Ordinal));

        // 验证逆序回滚顺序：先删 verify_files，再处理 new_game_files（del 失败 -> _MoveAside 使用新时间戳 003 -> 恢复 _bak）
        var delBIndex = ops.Log.FindIndex(e => e == $"DEL:{targetB}");
        var delAIndex = ops.Log.FindIndex(e => e == $"DEL:{targetA}");
        var asideAIndex = ops.Log.FindIndex(e => e.Contains("new_game_files_2026_12_14_19_30_00_003_aside", StringComparison.Ordinal));
        Assert.True(delBIndex >= 0 && delAIndex > delBIndex && asideAIndex > delAIndex,
            $"Unexpected rollback sequence: {string.Join(" | ", ops.Log)}");

        Assert.Single(Directory.EnumerateFiles(root, "new_game_files_2026_12_14_19_30_00_003_aside"));
        Assert.Empty(Directory.EnumerateFiles(root, "*_dl_tmp*"));
        Assert.Empty(Directory.EnumerateFiles(root, "*_bak*"));

        // 回滚后重试应全部成功并清理 _bak
        var retry = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            specs, new LocalFileDownloader(), CancellationToken.None, localClock: Clock);
        Assert.True(retry.Succeeded);
        Assert.Equal(3, retry.AppliedFiles);
        Assert.Equal(newA, await File.ReadAllBytesAsync(targetA));
        Assert.Equal(newB, await File.ReadAllBytesAsync(targetB));
        Assert.Equal(newC, await File.ReadAllBytesAsync(targetC));
        Assert.Empty(Directory.EnumerateFiles(root, "*_dl_tmp*"));
        Assert.Empty(Directory.EnumerateFiles(root, "*_bak*"));
    }

    [Fact]
    public async Task RollbackPreservesBackupWhenDestCannotBeDeletedOrMovedAside()
    {
        using var fixture = new TempFixture();
        var root = Path.Combine(fixture.Root, "game");
        var remote = Path.Combine(fixture.Root, "remote");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(remote);

        var oldA = "old-a"u8.ToArray();
        var oldB = "old-b"u8.ToArray();
        var newA = "new-a"u8.ToArray();
        var newB = "new-b"u8.ToArray();

        var targetA = Path.Combine(root, "new_game_files");
        var targetB = Path.Combine(root, "patch.json");
        await File.WriteAllBytesAsync(targetA, oldA);
        await File.WriteAllBytesAsync(targetB, oldB);

        var remoteA = Path.Combine(remote, "new_game_files");
        var remoteB = Path.Combine(remote, "patch.json");
        await File.WriteAllBytesAsync(remoteA, newA);
        await File.WriteAllBytesAsync(remoteB, newB);

        // 模拟：targetB 替换失败触发回滚；回滚 targetA 时既删不掉也 _MoveAside 失败 -> 跳过恢复并保留 _bak。
        var ops = new RecordingFileOps
        {
            FailMoveToTarget = targetB,
            RefuseDeletePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetA },
            FailMoveAsideForSource = targetA,
        };

        var result = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            [
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.NewGameFiles,
                    TargetPath = targetA,
                    DownloadUrl = new Uri(remoteA),
                    ServerMd5 = Md5Hex(newA),
                },
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.PatchJsonFile,
                    TargetPath = targetB,
                    DownloadUrl = new Uri(remoteB),
                    ServerMd5 = Md5Hex(newB),
                },
            ],
            new LocalFileDownloader(),
            CancellationToken.None,
            ops);

        Assert.False(result.Succeeded);
        Assert.Equal(OfficialConfigCheckReason.ApplyFailed, result.Reason);
        Assert.Equal(oldB, await File.ReadAllBytesAsync(targetB));
        // targetA 仍被新文件占用，原备份 _bak 必须保留在磁盘上不丢失。
        Assert.Equal(newA, await File.ReadAllBytesAsync(targetA));
        var bakFile = Assert.Single(Directory.EnumerateFiles(root, "new_game_files_*_bak"));
        Assert.Equal(oldA, await File.ReadAllBytesAsync(bakFile));
        Assert.Empty(Directory.EnumerateFiles(root, "*_dl_tmp*"));
    }

    [Fact]
    public async Task CancellationDuringDownloadStopsAndCleansAllTempAndPartFilesWithoutTouchingTargets()
    {
        using var fixture = new TempFixture();
        var root = Path.Combine(fixture.Root, "game");
        var remote = Path.Combine(fixture.Root, "remote");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(remote);

        var oldA = "old-patch"u8.ToArray();
        var oldB = "old-verify"u8.ToArray();
        var targetA = Path.Combine(root, "patch.json");
        var targetB = Path.Combine(root, "verify_files");
        await File.WriteAllBytesAsync(targetA, oldA);
        await File.WriteAllBytesAsync(targetB, oldB);

        var remoteA = Path.Combine(remote, "patch.json");
        var remoteB = Path.Combine(remote, "verify_files");
        await File.WriteAllBytesAsync(remoteA, "new-patch"u8.ToArray());
        await File.WriteAllBytesAsync(remoteB, "new-verify"u8.ToArray());

        using var cts = new CancellationTokenSource();
        var downloader = new CancelOnSecondFileDownloader(cts);

        var result = await OfficialConfigFilesChecker.CheckConfigFilesAsync(
            [
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.PatchJsonFile,
                    TargetPath = targetA,
                    DownloadUrl = new Uri(remoteA),
                    ServerMd5 = Md5Hex("new-patch"u8),
                },
                new OfficialConfigFileSpec
                {
                    Type = OfficialConfigFileType.VerifyFiles,
                    TargetPath = targetB,
                    DownloadUrl = new Uri(remoteB),
                    ServerMd5 = Md5Hex("new-verify"u8),
                },
            ],
            downloader,
            cts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(OfficialConfigCheckReason.Stopped, result.Reason);
        Assert.Equal(oldA, await File.ReadAllBytesAsync(targetA));
        Assert.Equal(oldB, await File.ReadAllBytesAsync(targetB));
        Assert.Empty(Directory.EnumerateFiles(root, "*_dl_tmp*"));
        Assert.Empty(Directory.EnumerateFiles(root, "*_bak*"));
    }

    private static string Md5Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(MD5.HashData(bytes));

    private sealed class CountingDownloader : IFileDownloader
    {
        public int Calls { get; private set; }

        public Task<DownloadedFile> DownloadAsync(
            FileDownloadRequest request, IProgress<long>? bytesDelta = null, CancellationToken ct = default)
        {
            Calls++;
            throw new InvalidOperationException("Downloader should not be invoked when MD5 matches.");
        }
    }

    private sealed class ScriptedDownloader(Dictionary<string, int> failuresByRelative) : IFileDownloader
    {
        private readonly LocalFileDownloader _inner = new();

        public Dictionary<string, int> AttemptsByRelative { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> ObservedDestinations { get; } = [];

        public async Task<DownloadedFile> DownloadAsync(
            FileDownloadRequest request, IProgress<long>? bytesDelta = null, CancellationToken ct = default)
        {
            var key = request.RelativePath ?? Path.GetFileName(request.DestinationPath);
            AttemptsByRelative[key] = AttemptsByRelative.GetValueOrDefault(key) + 1;
            ObservedDestinations.Add(request.DestinationPath);

            if (failuresByRelative.TryGetValue(key, out var remaining) && remaining > 0)
            {
                failuresByRelative[key] = remaining - 1;
                // 模拟写入残缺 .part 后下载报错
                await File.WriteAllBytesAsync(request.DestinationPath, "partial"u8.ToArray(), ct);
                throw new FileDownloadException($"Simulated transient download error for {key}.");
            }

            return await _inner.DownloadAsync(request, bytesDelta, ct);
        }
    }

    private sealed class CancelOnSecondFileDownloader(CancellationTokenSource cts) : IFileDownloader
    {
        private readonly LocalFileDownloader _inner = new();
        private int _count;

        public async Task<DownloadedFile> DownloadAsync(
            FileDownloadRequest request, IProgress<long>? bytesDelta = null, CancellationToken ct = default)
        {
            if (++_count == 2)
            {
                await File.WriteAllBytesAsync(request.DestinationPath, "partial-before-cancel"u8.ToArray(), ct);
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }

            return await _inner.DownloadAsync(request, bytesDelta, ct);
        }
    }

    private sealed class RecordingFileOps : IOfficialConfigFileOps
    {
        public string? FailMoveToTarget { get; init; }
        public string? FailMoveAsideForSource { get; init; }
        public HashSet<string> RefuseDeletePaths { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RefuseDeleteOncePaths { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Log { get; } = [];
        public List<(string Source, string Destination)> Moves { get; } = [];

        public bool Exists(string path) => DurableFile.Exists(path);

        public bool TryMoveNoOverwrite(string source, string destination)
        {
            if (FailMoveToTarget is not null &&
                string.Equals(destination, FailMoveToTarget, StringComparison.OrdinalIgnoreCase) &&
                source.Contains("_dl_tmp", StringComparison.OrdinalIgnoreCase))
            {
                Log.Add($"MOVE_FAIL:{source}->{destination}");
                return false;
            }

            if (FailMoveAsideForSource is not null &&
                string.Equals(source, FailMoveAsideForSource, StringComparison.OrdinalIgnoreCase) &&
                destination.Contains("_aside", StringComparison.OrdinalIgnoreCase))
            {
                Log.Add($"ASIDE_FAIL:{source}->{destination}");
                return false;
            }

            try
            {
                File.Move(LongPath.Io(source), LongPath.Io(destination), overwrite: false);
                Log.Add($"MOVE:{source}->{destination}");
                Moves.Add((source, destination));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Add($"MOVE_ERR:{source}->{destination}");
                return false;
            }
        }

        public bool Delete(string path)
        {
            Log.Add($"DEL:{path}");
            if (RefuseDeletePaths.Contains(path)) return false;
            if (RefuseDeleteOncePaths.Remove(path)) return false;
            return !DurableFile.Exists(path) || DurableFile.TryDelete(path);
        }

        public Task<string?> ComputeMd5Async(string path, CancellationToken ct) =>
            DurableFile.TryComputeMd5Async(path, null, ct);
    }

    private sealed class TempFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "HyperLauncher.Tests", Guid.NewGuid().ToString("N"));

        public TempFixture() => Directory.CreateDirectory(Root);

        public void Dispose() => DurableFile.TryDeleteDirectory(Root);
    }
}
