param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactPath,
    [Parameter(Mandatory = $true)]
    [string]$ExpectedVersion
)

$ErrorActionPreference = "Stop"
$artifact = [IO.Path]::GetFullPath($ArtifactPath)
if (-not (Test-Path -LiteralPath $artifact -PathType Container)) {
    throw "Release artifact directory not found: $artifact"
}

$required = @(
    "YunKao.exe",
    "README.txt",
    "app\YunKao.App.exe",
    "app\worker\YunKao.Worker.exe",
    "app\Scripts\yunkao-bridge.js",
    "app\ComputeSharp.D2D1.WinUI.dll",
    "app\Microsoft.Graphics.Canvas.dll",
    "app\Assets\Luna.png",
    "app\Assets\AppIcon.ico",
    "app\Assets\AppIcon.png",
    "app\Assets\GlassNotices\NOTICE.txt",
    "app\Assets\GlassNotices\ComputeSharp-MIT.txt",
    "app\VERSION",
    "app\release-manifest.json"
)
foreach ($relativePath in $required) {
    $path = Join-Path $artifact $relativePath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Release artifact missing required file: $relativePath"
    }
}

$version = (Get-Content -Raw -LiteralPath (Join-Path $artifact "app\VERSION")).Trim()
if ($version -ne $ExpectedVersion) {
    throw "Release version mismatch: expected $ExpectedVersion, got $version"
}

$launcherVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $artifact "YunKao.exe")).FileVersion
if ($launcherVersion -ne "$ExpectedVersion.0") {
    throw "Launcher version mismatch: expected $ExpectedVersion.0, got $launcherVersion"
}

$fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $artifact "app\YunKao.App.exe")).FileVersion
if ($fileVersion -ne "$ExpectedVersion.0") {
    throw "Executable version mismatch: expected $ExpectedVersion.0, got $fileVersion"
}

$manifest = Get-Content -Raw -LiteralPath (Join-Path $artifact "app\release-manifest.json") | ConvertFrom-Json
if ($manifest.version -ne $ExpectedVersion) {
    throw "Release manifest version mismatch: expected $ExpectedVersion, got $($manifest.version)"
}

$workerHash = (Get-FileHash -LiteralPath (Join-Path $artifact "app\worker\YunKao.Worker.exe") -Algorithm SHA256).Hash
$bridgeHash = (Get-FileHash -LiteralPath (Join-Path $artifact "app\Scripts\yunkao-bridge.js") -Algorithm SHA256).Hash
if ($workerHash -ne $manifest.workerSha256 -or $bridgeHash -ne $manifest.bridgeSha256) {
    throw "Release manifest checksum verification failed"
}

$bridge = Get-Content -Raw -LiteralPath (Join-Path $artifact "app\Scripts\yunkao-bridge.js")
if ($bridge -notmatch "YunKaoBridge") {
    throw "Release bridge does not contain the YunKaoBridge entry point"
}

Write-Host "Release integrity verified: $artifact" -ForegroundColor Green
