using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HyperSDK.Content;
using HyperSDK.Install;
using HyperSDK.Models;
using Xunit;

namespace HyperSDK.Tests.Install;

public sealed class OfficialUpdateTests
{
    private const string AesArchiveBase64 =
        "UEsDBDMAAQBjAMcCFF0AAAAARQAAACkAAAALAAsAcGF5bG9hZC50eHQBmQcAAgBBRQMAAMoq+sGfFXd9MQQ9mfiMAcYUHUqnZeG6XGFF7bz0i5sbLIcQpPp5Z65KrwledFy8APUZSB/xdbtRuQI5EyhEMI06F82Dm1BLAQI/ADMAAQBjAMcCFF0AAAAARQAAACkAAAALAC8AAAAAAAAAIAAAAAAAAABwYXlsb2FkLnR4dAoAIAAAAAAAAQAYABIH4uT2L90BAAAAAAAAAAAAAAAAAAAAAAGZBwACAEFFAwAAUEsFBgAAAAABAAEAaAAAAHkAAAAAAA==";

    [Fact]
    public async Task OfficialUpdateRunsArchiveManifestAndJournalPipeline()
    {
        using var fixture = new TempFixture();
        var installRoot = Path.Combine(fixture.Root, "game");
        var sourceRoot = Path.Combine(fixture.Root, "source");
        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(sourceRoot);
        await File.WriteAllTextAsync(Path.Combine(installRoot, "payload.txt"), "old");

        var archive = Convert.FromBase64String(AesArchiveBase64);
        var archivePath = Path.Combine(sourceRoot, "patch.zip.001");
        await File.WriteAllBytesAsync(archivePath, archive);
        var preDownloadRoot = Path.Combine(fixture.Root, "predownload");
        var preDownloadPayload = InstallPaths.PayloadDirectory(preDownloadRoot);
        Directory.CreateDirectory(preDownloadPayload);
        await File.WriteAllBytesAsync(Path.Combine(preDownloadPayload, "patch.zip.001"), archive);
        var expected = Encoding.UTF8.GetBytes("HyperLauncher official v2 archive probe.\n");
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(expected));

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

        var result = await installer.UpdateAsync(new UpdateRequest
        {
            InstallRoot = installRoot,
            TargetManifest = target,
            TargetVersion = "2.0.0",
            FileUrlPrefix = new Uri(sourceRoot + Path.DirectorySeparatorChar),
            PreDownloadStagingRoot = preDownloadRoot,
            PreDownloadSourceVersion = "1.0.0",
            PreDownloadTargetVersion = "2.0.0",
            OfficialPatch = new OfficialPatchPackage
            {
                SourceVersion = "1.0.0",
                TargetVersion = "2.0.0",
                Password = "ProbeSecret42",
                ExpandedSize = expected.Length,
                Parts =
                [
                    new OfficialArchivePart
                    {
                        Url = new Uri(Path.Combine(sourceRoot, "formal-package-must-not-download.zip.001")),
                        FileName = "patch.zip.001",
                        Size = archive.Length,
                        Md5 = Convert.ToHexStringLower(MD5.HashData(archive)),
                    },
                ],
                PatchInfo = RemoteFile(patchInfoPath),
                VerifyFiles = RemoteFile(verifyPath),
            },
        });

        Assert.Equal(InstallStatus.Completed, result.Status);
        Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(installRoot, "payload.txt")));
        Assert.Equal("2.0.0", (await new InstallStateStore(installRoot).LoadAsync())?.Version);
        Assert.False(File.Exists(InstallPaths.JournalFile(installRoot)));
        Assert.False(Directory.Exists(preDownloadRoot));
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

        var archive = Convert.FromBase64String(AesArchiveBase64);
        var archivePath = fixture.Write("patch.zip.001", archive);
        var expected = Encoding.UTF8.GetBytes("HyperLauncher official v2 archive probe.\n");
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
            new InstallerOptions { EnforceDiskSpace = false });
        installer.FaultHook = (point, detail) =>
        {
            if (point == InstallFaultPoint.FilePlaced && detail == "payload.txt")
                File.WriteAllText(Path.Combine(installRoot, "payload.txt"), "corrupted");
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
                SourceVersion = "1.0.0", TargetVersion = "2.0.0", Password = "ProbeSecret42",
                ExpandedSize = expected.Length,
                Parts =
                [new OfficialArchivePart
                {
                    Url = new Uri(archivePath), FileName = "patch.zip.001", Size = archive.Length,
                    Md5 = Convert.ToHexStringLower(MD5.HashData(archive)),
                }],
                PatchInfo = RemoteFile(patchInfoPath), VerifyFiles = RemoteFile(verifyPath),
            },
        }));

        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(installRoot, "payload.txt")));
        Assert.Equal("1.0.0", (await new InstallStateStore(installRoot).LoadAsync())?.Version);
    }

    [Fact]
    public void OfficialPreDownloadReuseRequiresMatchingSourceAndTargetVersions()
    {
        var package = new OfficialPatchPackage
        {
            SourceVersion = "1.4.4",
            TargetVersion = "1.5.3",
            Password = "published-password",
            Parts = [],
        };
        var request = new UpdateRequest
        {
            InstallRoot = "C:\\game",
            TargetManifest = ManifestParser.FromFiles([]),
            TargetVersion = "1.5.3",
            FileUrlPrefix = new Uri("https://cdn.example.invalid/files/"),
            PreDownloadStagingRoot = "C:\\cache",
            PreDownloadSourceVersion = "1.4.4",
            PreDownloadTargetVersion = "1.5.3",
        };

        Assert.True(GameInstaller.CanReusePreDownload(request, package));
        Assert.False(GameInstaller.CanReusePreDownload(
            request with { PreDownloadSourceVersion = "1.3.3" }, package));
        Assert.False(GameInstaller.CanReusePreDownload(
            request with { PreDownloadTargetVersion = "1.4.4" }, package));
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

        var archive = Convert.FromBase64String(AesArchiveBase64);
        var archivePath = Path.Combine(sourceRoot, "patch.zip.001");
        await File.WriteAllBytesAsync(archivePath, archive);
        var expected = Encoding.UTF8.GetBytes("full file fallback after an unusable patch\n");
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
                Password = "ProbeSecret42",
                ExpandedSize = expected.Length,
                Parts =
                [
                    new OfficialArchivePart
                    {
                        Url = new Uri(archivePath),
                        FileName = "patch.zip.001",
                        Size = archive.Length,
                        Md5 = Convert.ToHexStringLower(MD5.HashData(archive)),
                    },
                ],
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
    public async Task AesArchiveCanBeExtractedFromSplitVolumes()
    {
        using var fixture = new TempFixture();
        var archive = Convert.FromBase64String(AesArchiveBase64);
        var volumes = new List<string>();
        for (var offset = 0; offset < archive.Length; offset += 16)
        {
            var length = Math.Min(16, archive.Length - offset);
            volumes.Add(fixture.Write(
                $"probe.zip.{volumes.Count + 1:D3}", archive.AsSpan(offset, length).ToArray()));
        }

        await EncryptedArchiveExtractor.ExtractAsync(
            volumes, "ProbeSecret42", fixture.Root, ct: CancellationToken.None);

        Assert.Equal(
            "HyperLauncher official v2 archive probe.\n",
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "payload.txt")));
    }

    [Fact]
    public async Task AesArchiveRejectsWrongPassword()
    {
        using var fixture = new TempFixture();
        var archive = Convert.FromBase64String(AesArchiveBase64);
        var volume = fixture.Write("probe.zip.001", archive);

        await Assert.ThrowsAnyAsync<Exception>(() => EncryptedArchiveExtractor.ExtractAsync(
            [volume], "wrong-password", fixture.Root, ct: CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "payload.txt")));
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
        await Assert.ThrowsAsync<ZipSlipException>(() => EncryptedArchiveExtractor.ExtractAsync(
            [archivePath], "unused", output, ct: CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "outside.txt")));
    }

    [Fact]
    public async Task MultiVolumeStreamReadsAndSeeksAcrossBoundaries()
    {
        using var fixture = new TempFixture();
        var paths = new[]
        {
            fixture.Write("one.part", [0, 1, 2]),
            fixture.Write("two.part", [3, 4]),
            fixture.Write("three.part", [5, 6, 7, 8]),
        };

        await using var stream = new MultiVolumeReadStream(paths);
        var all = new byte[9];
        await stream.ReadExactlyAsync(all);
        Assert.Equal(Enumerable.Range(0, 9).Select(static i => (byte)i), all);

        stream.Seek(2, SeekOrigin.Begin);
        var crossing = new byte[5];
        await stream.ReadExactlyAsync(crossing);
        Assert.Equal([2, 3, 4, 5, 6], crossing);

        stream.Seek(-2, SeekOrigin.End);
        Assert.Equal(7, stream.ReadByte());
        Assert.Equal(8, stream.ReadByte());
        Assert.Equal(-1, stream.ReadByte());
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

    [Fact]
    public void OfficialPathsCombineAllManifestPrefixes()
    {
        Assert.Equal(
            "Endfield_Data/StreamingAssets/VFS/group/file.chk",
            GameInstaller.JoinOfficialPath(
                "Endfield_Data/StreamingAssets/VFS", "group", "file.chk"));
        Assert.Equal(
            "vfs_files/vfs_patch/diff/group_file.chk_patch",
            GameInstaller.JoinOfficialPath(
                "vfs_files/vfs_patch", "diff", "group_file.chk_patch"));
        Assert.Throws<InstallException>(() =>
            GameInstaller.JoinOfficialPath("vfs_files/vfs_patch", "..", "outside.bin"));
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
