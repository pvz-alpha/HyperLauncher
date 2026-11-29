[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')]
    [string] $Version,

    [string] $IsccPath,

    [switch] $IncludePortableZip
)

$ErrorActionPreference = 'Stop'

if (-not $IsccPath) {
    $IsccPath = (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $IsccPath) {
        foreach ($directory in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, "$env:LOCALAPPDATA\Programs")) {
            $candidate = Join-Path $directory 'Inno Setup 7\ISCC.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $IsccPath = $candidate
                break
            }
        }
    }
    if (-not $IsccPath) {
        $uninstallKey = 'Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 7_is1'
        foreach ($key in "HKCU:\Software\$uninstallKey", "HKLM:\Software\$uninstallKey", "HKLM:\Software\WOW6432Node\$uninstallKey") {
            $directory = Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation -ErrorAction SilentlyContinue
            if ([string]::IsNullOrWhiteSpace($directory)) { continue }

            $candidate = Join-Path $directory 'ISCC.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                $IsccPath = $candidate
                break
            }
        }
    }
}

if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw '找不到 Inno Setup 的 ISCC.exe。请安装 Inno Setup 7 或使用 -IsccPath 指定编译器。'
}
$compiler = (Resolve-Path -LiteralPath $IsccPath).ProviderPath

$repository = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repository 'HyperLauncher\HyperLauncher.csproj'
if (-not $Version) {
    $evaluatedVersion = & dotnet msbuild $project -nologo -getProperty:Version -p:Configuration=Release
    if ($LASTEXITCODE -ne 0) { throw "读取项目版本失败，退出码 $LASTEXITCODE。" }
    $Version = ([string] ($evaluatedVersion | Select-Object -Last 1)).Trim()
    if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$') {
        throw '项目版本须为 x.y.z 或 x.y.z-prerelease。也可以传入 -Version。'
    }
}

$output = New-Item -ItemType Directory -Path (Join-Path $repository 'artifacts\installer') -Force
# 每次发布到新目录，避免之前构建遗留的文件被安装包收录。
$stage = New-Item -ItemType Directory -Path (Join-Path $output.FullName "publish-$([guid]::NewGuid().ToString('N'))")
try {
    & dotnet publish $project -c Release -r win-x64 -p:PublishAot=true "-p:Version=$Version" -o $stage.FullName
    if ($LASTEXITCODE -ne 0) { throw "Native AOT 发布失败，退出码 $LASTEXITCODE。" }

    & $compiler "/DPublishDir=$($stage.FullName)" "/DReleaseVersion=$Version" (Join-Path $PSScriptRoot 'HyperLauncher.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup 编译失败，退出码 $LASTEXITCODE。" }

    $artifacts = [System.Collections.Generic.List[string]]::new()
    $installer = Join-Path $output.FullName "HyperLauncher-$Version-win-x64-setup.exe"
    $artifacts.Add($installer)

    if ($IncludePortableZip) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $portableZip = Join-Path $output.FullName "HyperLauncher-$Version-win-x64.zip"
        if (Test-Path -LiteralPath $portableZip) {
            Remove-Item -LiteralPath $portableZip -Force
        }

        $stagePrefix = $stage.FullName.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
        $zip = [System.IO.Compression.ZipFile]::Open($portableZip, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            Get-ChildItem -LiteralPath $stage.FullName -Recurse -File |
                Where-Object { $_.Extension -ne '.pdb' } |
                ForEach-Object {
                    $entryName = $_.FullName.Substring($stagePrefix.Length).Replace('\', '/')
                    [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                        $zip,
                        $_.FullName,
                        $entryName,
                        [System.IO.Compression.CompressionLevel]::Optimal
                    )
                }
        }
        finally {
            $zip.Dispose()
        }

        $artifacts.Add($portableZip)
    }

    foreach ($artifact in $artifacts) {
        Get-FileHash -LiteralPath $artifact -Algorithm SHA256 | Format-List Path, Hash
    }
}
finally {
    $cleanup = Get-Item -LiteralPath $stage.FullName
    if ($cleanup.Parent.FullName -ne $output.FullName -or $cleanup.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "发布暂存目录不符合预期，保留 $($cleanup.FullName)。"
    }
    Remove-Item -LiteralPath $cleanup.FullName -Recurse -Force
}
