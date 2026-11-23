using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HyperSDK.Content;
using HyperSDK.Install;
using HyperSDK.Games;
using HyperSDK.Models;
using Xunit;

namespace HyperSDK.Tests.Install;

public sealed class OfficialUpdateTests
{
    private const string AesArchiveBase64 =
        "UEsDBDMAAQBjAMcCFF0AAAAARQAAACkAAAALAAsAcGF5bG9hZC50eHQBmQcAAgBBRQMAAMoq+sGfFXd9MQQ9mfiMAcYUHUqnZeG6XGFF7bz0i5sbLIcQpPp5Z65KrwledFy8APUZSB/xdbtRuQI5EyhEMI06F82Dm1BLAQI/ADMAAQBjAMcCFF0AAAAARQAAACkAAAALAC8AAAAAAAAAIAAAAAAAAABwYXlsb2FkLnR4dAoAIAAAAAAAAQAYABIH4uT2L90BAAAAAAAAAAAAAAAAAAAAAAGZBwACAEFFAwAAUEsFBgAAAAABAAEAaAAAAHkAAAAAAA==";

    [Theory]
    [InlineData("ProbeSecret42", 2)]
    [InlineData("ProbeSecret42", 1)]
    [InlineData("incorrect-key", 2)]
    public async Task OfficialUpdateRunsArchiveManifestAndJournalPipeline(string? password, int cachedVolumes)
    {
        using var fixture = new TempFixture();
        var installRoot = Path.Combine(fixture.Root, "game");
        var sourceRoot = Path.Combine(fixture.Root, "source");
        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(sourceRoot);
        await File.WriteAllTextAsync(Path.Combine(installRoot, "payload.txt"), "old");

        var archive = Convert.FromBase64String(AesArchiveBase64);
        var preDownloadRoot = await CreateOfficialPreloadAsync(installRoot);
        var split = archive.Length / 2;
        var first = archive[..split];
        var second = archive[split..];
        var firstCached = Path.Combine(preDownloadRoot, "formal.zip.001.tmp");
        var secondCached = Path.Combine(preDownloadRoot, "formal.zip.002.tmp");
        var unrelatedVolume = Path.Combine(preDownloadRoot, "pre-download.zip.001.tmp");
        var firstRemote = Path.Combine(sourceRoot, "formal.zip.001");
        var secondRemote = Path.Combine(sourceRoot, "formal.zip.002");
        await File.WriteAllBytesAsync(firstCached, first);
        await File.WriteAllBytesAsync(secondCached, cachedVolumes == 2 ? second : new byte[second.Length]);
        if (cachedVolumes == 1)
            await File.WriteAllBytesAsync(secondRemote, second);
        await File.WriteAllBytesAsync(unrelatedVolume, first);
        var expected = Encoding.UTF8.GetBytes("HyperLauncher official v2 archive probe.\n");
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(expected));
        var regularPath = Path.Combine(sourceRoot, "patch.zip");
        await File.WriteAllBytesAsync(regularPath, BuildZip("payload.txt", expected));

        var patchJson = $$"""
                          {"version":"2.0.0","vfs_base_path":"","files":[{"name":"payload.txt","name_path":"","md5":"{{expectedMd5}}","size":{{expected.Length}},"diffType":1,"local_path":"payload.txt"}]}
                          """;
        var patchInfoPath = Path.Combine(sourceRoot, "patch.json");
        await File.WriteAllTextAsync(patchInfoPath, patchJson);
        var verifyPlain = JsonSerializer.SerializeToUtf8Bytes(
            new VerifyManifest
            {
                Move = [new ManifestEntry { Path = "payload.txt", Md5 = expectedMd5, Size = expected.Length }],
            },
            InstallJsonContext.Default.VerifyManifest);
        var verifyCipher = EncryptManifest(verifyPlain);
        var verifyPath = Path.Combine(sourceRoot, "verify_files");
        await File.WriteAllBytesAsync(verifyPath, verifyCipher);

        await new InstallStateStore(installRoot).SaveAsync(new InstallStateDocument
        {
            InstallRoot = installRoot,
            Version = "1.0.0",
            InstalledAt = DateTimeOffset.UtcNow,
        });

        var targetConfig = BuildGameConfig("2.0.0");
        await File.WriteAllBytesAsync(Path.Combine(sourceRoot, GameConfigReader.FileName), targetConfig);
        var targetConfigMd5 = ManifestCrypto.Md5Hex(targetConfig);
        var gameFilesText = $$"""
            {"path":"payload.txt","md5":"{{expectedMd5}}","size":{{expected.Length}}}
            {"path":"config.ini","md5":"{{targetConfigMd5}}","size":{{targetConfig.Length}}}
            """;
        var targetGameFiles = ManifestCrypto.Encrypt(Encoding.UTF8.GetBytes(gameFilesText));
        var target = ManifestCrypto.ReadManifest(targetGameFiles);
        target = new GameManifest(target.Files, target.Rejected) { OfficialBytes = targetGameFiles };
        var installer = new GameInstaller(
            new LocalFileDownloader { ComputeHash = true },
            new ManagedSingleStreamPatchApplier(),
            new InstallerOptions { EnforceDiskSpace = false });

        var request = new UpdateRequest
        {
            InstallRoot = installRoot,
            TargetManifest = target,
            TargetVersion = "2.0.0",
            FileUrlPrefix = new Uri(sourceRoot + Path.DirectorySeparatorChar),
            AppCode = "endfield",
            OfficialPatch = new OfficialPatchPackage
            {
                SourceVersion = "1.0.0",
                TargetVersion = "2.0.0",
                Password = password,
                ExpandedSize = expected.Length,
                Parts =
                [
                    new OfficialArchivePart
                    {
                        Url = new Uri(firstRemote),
                        FileName = "formal.zip.001",
                        Size = first.Length,
                        Md5 = Convert.ToHexStringLower(MD5.HashData(first)),
                    },
                    new OfficialArchivePart
                    {
                        Url = new Uri(secondRemote),
                        FileName = "formal.zip.002",
                        Size = second.Length,
                        Md5 = Convert.ToHexStringLower(MD5.HashData(second)),
                    },
                ],
                RegularPackage = RemoteFile(regularPath),
                PatchInfo = RemoteFile(patchInfoPath),
                VerifyFiles = RemoteFile(verifyPath),
            },
        };

        if (password != "ProbeSecret42")
        {
            // 解密失败时保留缓存和源安装。正式清单有分卷时，备用 URL 不参与选包。
            var failure = await Record.ExceptionAsync(() => installer.UpdateAsync(request));
            Assert.True(failure is InvalidDataException or CryptographicException, failure?.ToString());
            Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(installRoot, "payload.txt")));
            Assert.True(File.Exists(firstCached));
            Assert.True(File.Exists(secondCached));
            return;
        }

        var result = await installer.UpdateAsync(request);
        Assert.Equal(InstallStatus.Completed, result.Status);
        Assert.Equal(cachedVolumes == 2 ? 2 : 3, result.FilesDownloaded);
        Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(installRoot, "payload.txt")));
        Assert.Equal(targetGameFiles, await File.ReadAllBytesAsync(InstallPaths.InstalledManifestFile(installRoot)));
        Assert.Equal("2.0.0", (await GameConfigReader.TryReadAsync(installRoot))?.Version);
        Assert.Equal(verifyCipher, await File.ReadAllBytesAsync(Path.Combine(installRoot, "verify_files")));
        Assert.Equal("2.0.0", (await new InstallStateStore(installRoot).LoadAsync())?.Version);
        Assert.False(File.Exists(InstallPaths.JournalFile(installRoot)));
        Assert.False(File.Exists(firstCached));
        Assert.Equal(cachedVolumes == 1, File.Exists(secondCached));
        Assert.Equal(first, await File.ReadAllBytesAsync(unrelatedVolume));
    }

    [Fact]
    public async Task OfficialUpdateWithoutFormalPartsUsesSinglePackage()
    {
        using var fixture = new TempFixture();
        var installRoot = Path.Combine(fixture.Root, "game");
        var archivePath = fixture.Write("regular-patch.zip", BuildZip(
            "payload.txt", "regular formal archive\n"u8.ToArray()));
        Directory.CreateDirectory(installRoot);
        await File.WriteAllTextAsync(Path.Combine(installRoot, "payload.txt"), "old");
        var preDownloadRoot = await CreateOfficialPreloadAsync(installRoot);
        var corruptVolume = Path.Combine(preDownloadRoot, "must-not-download-aes.zip.001.tmp");
        await File.WriteAllBytesAsync(corruptVolume, [1]);

        var expected = "regular formal archive\n"u8.ToArray();
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(expected));
        var patchInfoPath = fixture.Write("patch.json", Encoding.UTF8.GetBytes($$"""
            {"version":"2.0.0","vfs_base_path":"","files":[{"name":"payload.txt","md5":"{{expectedMd5}}","size":{{expected.Length}},"diffType":1,"local_path":"payload.txt"}]}
            """));
        var verifyPath = fixture.Write("verify_files", EncryptManifest(JsonSerializer.SerializeToUtf8Bytes(
            new VerifyManifest
            {
                Move = [new ManifestEntry { Path = "payload.txt", Md5 = expectedMd5, Size = expected.Length }],
            },
            InstallJsonContext.Default.VerifyManifest)));

        await new InstallStateStore(installRoot).SaveAsync(new InstallStateDocument
        {
            InstallRoot = installRoot,
            Version = "1.0.0",
            InstalledAt = DateTimeOffset.UtcNow,
        });

        var installer = new GameInstaller(
            new LocalFileDownloader { ComputeHash = true },
            new ManagedSingleStreamPatchApplier(),
            new InstallerOptions { EnforceDiskSpace = false });
        var result = await installer.UpdateAsync(new UpdateRequest
        {
            InstallRoot = installRoot,
            TargetManifest = ManifestParser.FromFiles(
            [new ManifestFile
            {
                Path = "payload.txt", Md5 = expectedMd5, Size = expected.Length, Section = ManifestSection.Move,
            }]),
            TargetVersion = "2.0.0",
            FileUrlPrefix = new Uri(fixture.Root + Path.DirectorySeparatorChar),
            AppCode = "endfield",
            OfficialPatch = new OfficialPatchPackage
            {
                SourceVersion = "1.0.0",
                TargetVersion = "2.0.0",
                RegularPackage = new OfficialRemoteFile
                {
                    Url = new Uri(archivePath),
                    // 没有权威长度时仍可按 MD5 校验。
                    Size = 1,
                    IsSizeAuthoritative = false,
                    Md5 = Convert.ToHexStringLower(MD5.HashData(await File.ReadAllBytesAsync(archivePath))),
                },
                ExpandedSize = expected.Length,
                PatchInfo = RemoteFile(patchInfoPath),
                VerifyFiles = RemoteFile(verifyPath),
            },
        });

        Assert.Equal(InstallStatus.Completed, result.Status);
        Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(installRoot, "payload.txt")));
        Assert.Equal("2.0.0", (await new InstallStateStore(installRoot).LoadAsync())?.Version);
        Assert.True(File.Exists(corruptVolume));
    }

    [Fact]
    public async Task OfficialUpdateRollsBackWhenPostCopyVerificationFails()
    {
        using var fixture = new TempFixture();
        var installRoot = Path.Combine(fixture.Root, "game");
        var sourceRoot = Path.Combine(fixture.Root, "source");
        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(sourceRoot);
        await File.WriteAllTextAsync(Path.Combine(installRoot, "payload.txt"), "old");

        var expected = Encoding.UTF8.GetBytes("HyperLauncher official v2 archive probe.\n");
        var archive = BuildZip("payload.txt", expected);
        var archivePath = fixture.Write("patch.zip", archive);
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(expected));
        var patchInfoPath = fixture.Write("patch.json", Encoding.UTF8.GetBytes($$"""
            {"version":"2.0.0","vfs_base_path":"","files":[{"name":"payload.txt","md5":"{{expectedMd5}}","size":{{expected.Length}},"diffType":1,"local_path":"payload.txt"}]}
            """));
        var verifyPlain = JsonSerializer.SerializeToUtf8Bytes(
            new VerifyManifest
            {
                Move = [new ManifestEntry { Path = "payload.txt", Md5 = expectedMd5, Size = expected.Length }],
            },
            InstallJsonContext.Default.VerifyManifest);
        var verifyPath = fixture.Write("verify_files", EncryptManifest(verifyPlain));
        await new InstallStateStore(installRoot).SaveAsync(new InstallStateDocument
        {
            InstallRoot = installRoot,
            Version = "1.0.0",
            InstalledAt = DateTimeOffset.UtcNow,
        });

        var installer = new GameInstaller(
            new LocalFileDownloader { ComputeHash = true },
            new ManagedSingleStreamPatchApplier(),
            new InstallerOptions { EnforceDiskSpace = false })
        {
            FaultHook = (point, detail) =>
            {
                if (point == InstallFaultPoint.FilePlaced && detail == "payload.txt")
                    File.WriteAllText(Path.Combine(installRoot, "payload.txt"), "corrupted");
            }
        };

        await Assert.ThrowsAsync<InstallException>(() => installer.UpdateAsync(new UpdateRequest
        {
            InstallRoot = installRoot,
            TargetManifest = ManifestParser.FromFiles(
            [new ManifestFile
            {
                Path = "payload.txt", Md5 = expectedMd5, Size = expected.Length, Section = ManifestSection.Move,
            }]),
            TargetVersion = "2.0.0",
            FileUrlPrefix = new Uri(sourceRoot + Path.DirectorySeparatorChar),
            OfficialPatch = new OfficialPatchPackage
            {
                SourceVersion = "1.0.0", TargetVersion = "2.0.0",
                ExpandedSize = expected.Length,
                RegularPackage = new OfficialRemoteFile
                {
                    Url = new Uri(archivePath),
                    Size = archive.Length,
                    Md5 = Convert.ToHexStringLower(MD5.HashData(archive)),
                },
                PatchInfo = RemoteFile(patchInfoPath), VerifyFiles = RemoteFile(verifyPath),
            },
        }));

        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(installRoot, "payload.txt")));
        Assert.Equal("1.0.0", (await new InstallStateStore(installRoot).LoadAsync())?.Version);
    }

    [Fact]
    public async Task OfficialUpdateFallsBackToFullFileWithDownloadProgress()
    {
        using var fixture = new TempFixture();
        var installRoot = Path.Combine(fixture.Root, "game");
        var sourceRoot = Path.Combine(fixture.Root, "source");
        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(sourceRoot);
        await File.WriteAllTextAsync(Path.Combine(installRoot, "payload.txt"), "old");

        var expected = Encoding.UTF8.GetBytes("full file fallback after an unusable patch\n");
        var archive = BuildZip("other.bin", "unrelated archive entry"u8.ToArray());
        var archivePath = Path.Combine(sourceRoot, "patch.zip");
        await File.WriteAllBytesAsync(archivePath, archive);
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(expected));
        await File.WriteAllBytesAsync(Path.Combine(sourceRoot, "payload.txt"), expected);

        var patchInfoPath = Path.Combine(sourceRoot, "patch.json");
        await File.WriteAllTextAsync(patchInfoPath, $$"""
            {"version":"2.0.0","vfs_base_path":"","files":[{"name":"payload.txt","name_path":"","md5":"{{expectedMd5}}","size":{{expected.Length}},"diffType":1,"local_path":"payload.txt"}]}
            """);
        var verifyPlain = JsonSerializer.SerializeToUtf8Bytes(
            new VerifyManifest
            {
                Move = [new ManifestEntry { Path = "payload.txt", Md5 = expectedMd5, Size = expected.Length }],
            },
            InstallJsonContext.Default.VerifyManifest);
        var verifyPath = Path.Combine(sourceRoot, "verify_files");
        await File.WriteAllBytesAsync(verifyPath, EncryptManifest(verifyPlain));

        await new InstallStateStore(installRoot).SaveAsync(new InstallStateDocument
        {
            InstallRoot = installRoot,
            Version = "1.0.0",
            InstalledAt = DateTimeOffset.UtcNow,
        });
        var target = ManifestParser.FromFiles(
        [
            new ManifestFile
            {
                Path = "payload.txt",
                Md5 = expectedMd5,
                Size = expected.Length,
                Section = ManifestSection.Move,
            },
        ]);
        var installer = new GameInstaller(
            new LocalFileDownloader { ComputeHash = true },
            new ManagedSingleStreamPatchApplier(),
            new InstallerOptions { EnforceDiskSpace = false });
        var phases = new List<DownloadPhase>();
        installer.ProgressChanged += (_, progress) => phases.Add(progress.Phase);

        var result = await installer.UpdateAsync(new UpdateRequest
        {
            InstallRoot = installRoot,
            TargetManifest = target,
            TargetVersion = "2.0.0",
            FileUrlPrefix = new Uri(sourceRoot + Path.DirectorySeparatorChar),
            OfficialPatch = new OfficialPatchPackage
            {
                SourceVersion = "1.0.0",
                TargetVersion = "2.0.0",
                ExpandedSize = expected.Length,
                RegularPackage = new OfficialRemoteFile
                {
                    Url = new Uri(archivePath),
                    Size = archive.Length,
                    Md5 = Convert.ToHexStringLower(MD5.HashData(archive)),
                },
                PatchInfo = RemoteFile(patchInfoPath),
                VerifyFiles = RemoteFile(verifyPath),
            },
        });

        Assert.Equal(InstallStatus.Completed, result.Status);
        Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(installRoot, "payload.txt")));
        var installPhase = phases.FindIndex(static phase => phase == DownloadPhase.Decompress);
        Assert.True(installPhase >= 0);
        Assert.Contains(DownloadPhase.Download, phases.Skip(installPhase + 1));
    }

    [Fact]
    public async Task FullInstallDownloadsRegularZipVolumesAndExtractsIntoInstallRoot()
    {
        using var fixture = new TempFixture();
        var installRoot = Path.Combine(fixture.Root, "game");
        var archivePath = Path.Combine(fixture.Root, "full.zip");
        var content = "full package install"u8.ToArray();

        await using (var output = File.Create(archivePath))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
        {
            var entry = archive.CreateEntry("bin/payload.txt", CompressionLevel.Fastest);
            await using (var stream = entry.Open())
                await stream.WriteAsync(content);

            var gameFiles = archive.CreateEntry("game_files");
            await using (var gameFilesStream = gameFiles.Open())
                await gameFilesStream.WriteAsync("archive metadata"u8.ToArray());

            var packageFiles = archive.CreateEntry("package_files");
            await using var packageFilesStream = packageFiles.Open();
            await packageFilesStream.WriteAsync("package bookkeeping"u8.ToArray());
        }

        var archiveBytes = await File.ReadAllBytesAsync(archivePath);
        var volumes = new List<string>();
        for (var offset = 0; offset < archiveBytes.Length; offset += 23)
        {
            var length = Math.Min(23, archiveBytes.Length - offset);
            volumes.Add(fixture.Write(
                $"full.zip.{volumes.Count + 1:D3}", archiveBytes.AsSpan(offset, length).ToArray()));
        }

        var packages = volumes.Select(path => new PackageEntry
        {
            Path = Path.GetFileName(path),
            Url = new Uri(path),
            Size = new FileInfo(path).Length,
            Md5 = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(path))),
        }).ToArray();
        var manifest = ManifestParser.FromFiles(
        [
            new ManifestFile
            {
                Path = "bin/payload.txt",
                Md5 = Convert.ToHexStringLower(MD5.HashData(content)),
                Size = content.Length,
                Section = ManifestSection.Move,
            },
        ]);

        var result = await new GameInstaller(
            new LocalFileDownloader { ComputeHash = true },
            options: new InstallerOptions { EnforceDiskSpace = false })
            .InstallAsync(new InstallRequest
            {
                InstallRoot = installRoot,
                Manifest = manifest,
                Version = "1.0.0",
                FileUrlPrefix = new Uri(fixture.Root + Path.DirectorySeparatorChar),
                Packages = packages,
                StagingRoot = Path.Combine(fixture.Root, "staging"),
            });

        Assert.Equal(InstallStatus.Completed, result.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(installRoot, "bin", "payload.txt")));
        Assert.Equal("archive metadata", await File.ReadAllTextAsync(Path.Combine(installRoot, "game_files")));
        Assert.Equal("package bookkeeping", await File.ReadAllTextAsync(Path.Combine(installRoot, "package_files")));
        Assert.Equal("1.0.0", (await new InstallStateStore(installRoot).LoadAsync())?.Version);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "staging")));
    }

    private static byte[] BuildZip(string path, byte[] content)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
            using var stream = entry.Open();
            stream.Write(content);
        }

        return output.ToArray();
    }

    [Fact]
    public async Task ArchiveExtractionRejectsZipSlip()
    {
        using var fixture = new TempFixture();
        var archivePath = Path.Combine(fixture.Root, "unsafe.zip");
        await using (var file = File.Create(archivePath))
        using (var archive = new System.IO.Compression.ZipArchive(
                   file, ZipArchiveMode.Create, leaveOpen: false))
        {
            var entry = archive.CreateEntry("../outside.txt");
            await using var writer = entry.Open();
            await writer.WriteAsync("unsafe"u8.ToArray());
        }

        var output = Path.Combine(fixture.Root, "output");
        await Assert.ThrowsAsync<ZipSlipException>(() => ArchiveExtractor.ExtractWithPasswordAsync(
            [archivePath], "unused", output, ct: CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "outside.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedPatcherAppliesSingleStreamDiff(bool compressed)
    {
        using var fixture = new TempFixture();
        var oldBytes = "abc123"u8.ToArray();
        var literal = compressed ? new string('X', 1024) : "XYZ";
        var expected = Encoding.ASCII.GetBytes("abc" + literal + "123!");
        var oldPath = fixture.Write("old.bin", oldBytes);
        var patchPath = fixture.Write(
            "change.patch", BuildPatch(oldBytes.Length, Encoding.ASCII.GetBytes(literal), compressed));
        var outputPath = Path.Combine(fixture.Root, "new.bin");

        var applier = new ManagedSingleStreamPatchApplier();
        var result = await applier.ApplyAsync(
            new PatchDescriptor
            {
                RelativePath = "new.bin",
                BasePath = oldPath,
                PatchPath = patchPath,
                BaseSize = oldBytes.Length,
                PatchSize = new FileInfo(patchPath).Length,
                TargetSize = expected.Length,
                DiffType = 1,
            },
            outputPath,
            null,
            CancellationToken.None);

        Assert.True(result.Applied, result.Reason);
        Assert.Equal(expected, await File.ReadAllBytesAsync(outputPath));
    }

    [Fact]
    public async Task ManagedPatcherRejectsMismatchedBaseWithoutWritingOutput()
    {
        using var fixture = new TempFixture();
        var oldPath = fixture.Write("old.bin", "short"u8.ToArray());
        var patchPath = fixture.Write("change.patch", BuildPatch(6, "XYZ"u8.ToArray(), compressed: false));
        var outputPath = Path.Combine(fixture.Root, "new.bin");

        var result = await new ManagedSingleStreamPatchApplier().ApplyAsync(
            new PatchDescriptor
            {
                RelativePath = "new.bin",
                BasePath = oldPath,
                PatchPath = patchPath,
                BaseSize = 6,
                PatchSize = new FileInfo(patchPath).Length,
                TargetSize = 10,
                DiffType = 1,
            }, outputPath, null, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.False(File.Exists(outputPath));
    }

    private static byte[] BuildPatch(int oldSize, byte[] literal, bool compressed)
    {
        var newSize = checked(oldSize + literal.Length + 1);
        using var covers = new MemoryStream();
        WriteUInt(covers, 0);
        WriteUInt(covers, 0);
        WriteUInt(covers, 3);
        WriteUInt(covers, 0);
        WriteUInt(covers, checked((ulong)literal.Length));
        WriteUInt(covers, 3);
        WriteUInt(covers, 0);
        WriteUInt(covers, 1);
        WriteUInt(covers, 0);
        var coverBytes = covers.ToArray();

        using var body = new MemoryStream();
        WriteUInt(body, checked((ulong)coverBytes.Length));
        WriteUInt(body, 1);
        body.Write(coverBytes);
        body.WriteByte(6);
        body.Write(literal);
        body.WriteByte((byte)'!');
        var plain = body.ToArray();

        byte[] payload;
        if (compressed)
        {
            using var destination = new MemoryStream();
            using (var zlib = new ZLibStream(destination, CompressionLevel.SmallestSize, leaveOpen: true))
                zlib.Write(plain);
            payload = destination.ToArray();
        }
        else
        {
            payload = plain;
        }

        using var patch = new MemoryStream();
        patch.Write("HDIFFSF20&"u8);
        patch.Write(compressed ? "zlib\0"u8 : "\0"u8);
        WriteUInt(patch, checked((ulong)newSize));
        WriteUInt(patch, checked((ulong)oldSize));
        WriteUInt(patch, 3);
        WriteUInt(patch, checked((ulong)coverBytes.Length + 1));
        WriteUInt(patch, checked((ulong)plain.Length));
        WriteUInt(patch, compressed ? checked((ulong)payload.Length) : 0);
        patch.Write(payload);
        return patch.ToArray();
    }

    private static async Task<string> CreateOfficialPreloadAsync(string root)
    {
        await File.WriteAllBytesAsync(Path.Combine(root, GameConfigReader.FileName),
            BuildGameConfig("1.0.0"));
        var uuid = GameConfigReader.DeriveUuid("6LL0KJuqHBVz33WK", "1", "cn")!;
        return Directory.CreateDirectory(Path.Combine(root, "launcher_tmp", uuid, "preload")).FullName;
    }

    private static byte[] BuildGameConfig(string version) => ManifestCrypto.Encrypt(Encoding.UTF8.GetBytes(
        $"[Game]\nappcode=6LL0KJuqHBVz33WK\nchannel=1\nsub_channel=1\nregion=cn\nversion={version}\n"));

    private static OfficialRemoteFile RemoteFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return new OfficialRemoteFile
        {
            Url = new Uri(path),
            Size = bytes.Length,
            Md5 = Convert.ToHexStringLower(MD5.HashData(bytes)),
        };
    }

    private static byte[] EncryptManifest(byte[] plain)
    {
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString(ManifestCrypto.KeyHex);
        return aes.EncryptCbc(
            plain, Convert.FromHexString(ManifestCrypto.IvHex), PaddingMode.PKCS7);
    }

    private static void WriteUInt(Stream output, ulong value)
    {
        var bytes = new byte[10];
        var additional = 0;
        while ((value >> (7 * additional)) > 0x7f) additional++;
        var count = additional + 1;

        bytes[0] = (byte)(value >> (7 * (count - 1)));
        if (count > 1) bytes[0] |= 0x80;
        for (var i = 1; i < count; i++)
        {
            var shift = 7 * (count - i - 1);
            bytes[i] = (byte)((value >> shift) & 0x7f);
            if (i < count - 1) bytes[i] |= 0x80;
        }

        output.Write(bytes, 0, count);
    }

    private sealed class TempFixture : IDisposable
    {
        public TempFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "HyperLauncher-OfficialUpdateTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Write(string name, byte[] bytes)
        {
            var path = Path.Combine(Root, name);
            File.WriteAllBytes(path, bytes);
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
