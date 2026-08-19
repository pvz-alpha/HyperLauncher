using System.Text;
using HyperSDK.Install;
using HyperSDK.Models;
using Xunit;

namespace HyperSDK.Tests.Install;

public sealed class InstallTransactionTests
{
    [Fact]
    public async Task RecoveryLeavesOriginalFileWhenRecordedBackupWasNotCreated()
    {
        using var fixture = new TempFixture();
        var target = fixture.Write("game/data.bin", "original");

        var restored = await InstallJournal.UnwindAsync(
            fixture.Root,
            [new JournalRecord { Op = JournalOp.Replace, Path = "game/data.bin", Backup = "000001.bak" }],
            CancellationToken.None);

        Assert.Equal(0, restored);
        Assert.Equal("original", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task InstalledManifestParticipatesInJournalRollback()
    {
        using var fixture = new TempFixture();
        var installedManifest = fixture.Write(".hyperlauncher/installed_files.json", "old-manifest");
        var stagedManifest = fixture.Write("staging/installed_files.json", "new-manifest");

        await using var journal = InstallJournal.Create(fixture.Root);
        await journal.PlaceAsync(
            ".hyperlauncher/installed_files.json", stagedManifest, CancellationToken.None);

        Assert.Equal("new-manifest", await File.ReadAllTextAsync(installedManifest));
        Assert.Contains(journal.Records, static record =>
            record is { Op: JournalOp.Replace, Path: ".hyperlauncher/installed_files.json" });

        var restored = await InstallJournal.UnwindAsync(
            fixture.Root, journal.Records, CancellationToken.None);

        Assert.Equal(1, restored);
        Assert.Equal("old-manifest", await File.ReadAllTextAsync(installedManifest));
    }

    [Fact]
    public async Task InspectionCleansCommittedJournalWithoutRollingBackFiles()
    {
        using var fixture = new TempFixture();
        var target = fixture.Write("game/data.bin", "old");
        var staged = fixture.Write("staging/data.bin", "new");

        await using (var journal = InstallJournal.Create(fixture.Root))
        {
            await journal.PlaceAsync("game/data.bin", staged, CancellationToken.None);
        }

        await new InstallStateStore(fixture.Root).SaveAsync(new InstallStateDocument
        {
            InstallRoot = fixture.Root,
            Version = "2.0.0",
            InstalledAt = DateTimeOffset.UtcNow,
            Pending = null,
        });

        var inspection = await GameInstaller.InspectAsync(fixture.Root);

        Assert.Equal(InstallCondition.Installed, inspection.Condition);
        Assert.Equal("new", await File.ReadAllTextAsync(target));
        Assert.False(File.Exists(InstallPaths.JournalFile(fixture.Root)));
        Assert.False(Directory.Exists(InstallPaths.RollbackDirectory(fixture.Root)));
    }

    [Fact]
    public async Task FailedRollbackKeepsPendingStateAndCanBeRetried()
    {
        using var fixture = new TempFixture();
        var staged = fixture.Write("staging/new.bin", "new");
        var state = new InstallStateDocument
        {
            InstallRoot = fixture.Root,
            Version = "1.0.0",
            Pending = new PendingOperation
            {
                Operation = InstallOperation.Update,
                FromVersion = "1.0.0",
                TargetVersion = "2.0.0",
                Phase = DownloadPhase.Copy,
                StartedAt = DateTimeOffset.UtcNow,
                ProcessId = Environment.ProcessId,
                StagingDirectory = Path.Combine(fixture.Root, "staging"),
                Journalled = true,
            },
        };
        await new InstallStateStore(fixture.Root).SaveAsync(state);
        await using (var journal = InstallJournal.Create(fixture.Root))
        {
            await journal.PlaceAsync("game/new.bin", staged, CancellationToken.None);
        }

        var target = Path.Combine(fixture.Root, "game", "new.bin");
        await using (var held = new FileStream(
                         target, FileMode.Open, FileAccess.Read, FileShare.None,
                         bufferSize: 1, FileOptions.Asynchronous))
        {
            var failed = await new GameInstaller(new LocalFileDownloader()).RecoverAsync(
                fixture.Root, RecoveryDecision.RollBack);

            Assert.False(failed.IsConsistent);
            Assert.NotNull((await new InstallStateStore(fixture.Root).LoadAsync())?.Pending);
            Assert.True(File.Exists(InstallPaths.JournalFile(fixture.Root)));

            await Assert.ThrowsAsync<InstallRecoveryRequiredException>(() =>
                new GameInstaller(new LocalFileDownloader()).UpdateAsync(new UpdateRequest
                {
                    InstallRoot = fixture.Root,
                    TargetManifest = GameManifest.Empty,
                    TargetVersion = "2.0.0",
                    FileUrlPrefix = new Uri(fixture.Root + Path.DirectorySeparatorChar),
                }));
            Assert.True(File.Exists(InstallPaths.JournalFile(fixture.Root)));
        }

        var recovered = await new GameInstaller(new LocalFileDownloader()).RecoverAsync(
            fixture.Root, RecoveryDecision.RollBack);

        Assert.True(recovered.IsConsistent);
        Assert.Null((await new InstallStateStore(fixture.Root).LoadAsync())?.Pending);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(InstallPaths.JournalFile(fixture.Root)));
    }

    [Fact]
    public async Task FailedOwnedInstallCleanupCanBeRetried()
    {
        using var fixture = new TempFixture();
        var target = fixture.Write("game/new.bin", "new");
        await new InstallStateStore(fixture.Root).SaveAsync(new InstallStateDocument
        {
            InstallRoot = fixture.Root,
            Pending = new PendingOperation
            {
                Operation = InstallOperation.Install,
                TargetVersion = "1.0.0",
                Phase = DownloadPhase.Copy,
                StartedAt = DateTimeOffset.UtcNow,
                ProcessId = Environment.ProcessId,
                OwnsRoot = true,
                Journalled = false,
            },
        });

        await using (var held = new FileStream(
                         target, FileMode.Open, FileAccess.Read, FileShare.None,
                         bufferSize: 1, FileOptions.Asynchronous))
        {
            var failed = await new GameInstaller(new LocalFileDownloader()).RecoverAsync(
                fixture.Root, RecoveryDecision.Discard);

            Assert.False(failed.IsConsistent);
            Assert.NotNull((await new InstallStateStore(fixture.Root).LoadAsync())?.Pending);
        }

        var recovered = await new GameInstaller(new LocalFileDownloader()).RecoverAsync(
            fixture.Root, RecoveryDecision.Discard);

        Assert.True(recovered.IsConsistent);
        Assert.Null((await new InstallStateStore(fixture.Root).LoadAsync())?.Pending);
        Assert.False(File.Exists(target));
    }

    private sealed class TempFixture : IDisposable
    {
        public TempFixture()
        {
            Root = Path.Combine(
                Path.GetTempPath(), "HyperLauncher-InstallTransactionTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Write(string relativePath, string content)
        {
            var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, Encoding.UTF8);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
