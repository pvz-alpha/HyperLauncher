using System.Text.Json.Serialization;

namespace HyperSDK.Install;

public sealed record OfficialArchivePart
{
    public required Uri Url { get; init; }
    public required string FileName { get; init; }
    public required long Size { get; init; }
    public string? Md5 { get; init; }
}

public sealed record OfficialRemoteFile
{
    public required Uri Url { get; init; }
    // 某些正式 patch 响应的 package_size 只描述加密预下载分卷总量，
    // 与 patch.url 普通 ZIP 的实际 Content-Length 不同，因此可标记为非权威。
    public required long Size { get; init; }
    public bool IsSizeAuthoritative { get; init; } = true;
    public string? Md5 { get; init; }
}

public sealed record OfficialPatchPackage
{
    public required string SourceVersion { get; init; }
    public required string TargetVersion { get; init; }
    // patch.patches[] 是预下载阶段保存的 WinZip AES 分卷；正式期只有在
    // 这些分卷完整命中缓存时才使用它们。
    public IReadOnlyList<OfficialArchivePart> Parts { get; init; } = [];
    // patch.url 是没有预下载缓存时使用的正式普通 ZIP。
    public OfficialRemoteFile? RegularPackage { get; init; }
    public long ExpandedSize { get; init; }
    // 正式响应才公布的 cd_key，仅用于解密已缓存的预下载分卷。
    public string? Password { get; init; }
    public OfficialRemoteFile? PatchInfo { get; init; }
    public OfficialRemoteFile? VerifyFiles { get; init; }
    public IReadOnlyList<string> VerifyCategories { get; init; } = [];
}

public sealed record OfficialPreDownloadPackage
{
    public required string SourceVersion { get; init; }
    public required string TargetVersion { get; init; }
    public required IReadOnlyList<OfficialArchivePart> Parts { get; init; }
}

public sealed record OfficialPatchFile
{
    [JsonPropertyName("name")]
    public required string TargetPath { get; init; }
    [JsonPropertyName("name_path")]
    public string? TargetPathPrefix { get; init; }
    [JsonPropertyName("md5")]
    public required string Md5 { get; init; }
    [JsonPropertyName("size")]
    public required long Size { get; init; }
    [JsonPropertyName("diffType")]
    public int DiffType { get; init; }
    [JsonPropertyName("local_path")]
    public string? LocalPath { get; init; }
    [JsonPropertyName("patch")]
    public IReadOnlyList<OfficialPatchStep>? Patches { get; init; }
}

public sealed record OfficialPatchStep
{
    [JsonPropertyName("base_file")]
    public required string BaseFile { get; init; }
    [JsonPropertyName("base_file_path")]
    public string? BaseFilePathPrefix { get; init; }
    [JsonPropertyName("patch")]
    public required string PatchPath { get; init; }
    [JsonPropertyName("patch_path")]
    public string? PatchPathPrefix { get; init; }
    [JsonPropertyName("patch_size")]
    public required long PatchSize { get; init; }
    [JsonPropertyName("base_md5")]
    public string? BaseMd5 { get; init; }
    [JsonPropertyName("base_size")]
    public long BaseSize { get; init; }
}

public sealed record OfficialPatchManifest
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }
    [JsonPropertyName("vfs_base_path")]
    public string? VfsBasePath { get; init; }
    [JsonPropertyName("files")]
    public IReadOnlyList<OfficialPatchFile> Files { get; init; } = [];
}
