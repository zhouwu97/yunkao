param(
    [switch]$SkipWorker,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$versionPath = Join-Path $projectRoot "VERSION"
$version = (Get-Content -Raw -LiteralPath $versionPath).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid VERSION: $version" }

if (-not $SkipTests) {
    & dotnet test (Join-Path $projectRoot "src\YunKao.Tests\YunKao.Tests.csproj") --configuration Debug --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "Core regression tests failed: exit code $LASTEXITCODE" }
    & python -m pytest (Join-Path $projectRoot "tests") -q
    if ($LASTEXITCODE -ne 0) { throw "Worker regression tests failed: exit code $LASTEXITCODE" }
    & node --test (Join-Path $projectRoot "tests\bridge.test.js")
    if ($LASTEXITCODE -ne 0) { throw "Bridge regression tests failed: exit code $LASTEXITCODE" }
}

$artifactName = "yunkao-desktop-v$version-windows-x64"
$distRoot = Join-Path $projectRoot "dist"
$artifactDir = Join-Path $distRoot $artifactName
$buildRoot = Join-Path $projectRoot "build\$artifactName"
$publishDir = Join-Path $buildRoot "app"
$zipPath = Join-Path $distRoot "$artifactName.zip"
$checksumsPath = Join-Path $distRoot "SHA256SUMS.txt"

$rootFullPath = [IO.Path]::GetFullPath($projectRoot).TrimEnd('\') + '\'
foreach ($target in @($artifactDir, $buildRoot, $zipPath, $checksumsPath)) {
    $targetFullPath = [IO.Path]::GetFullPath($target)
    if (-not $targetFullPath.StartsWith($rootFullPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean path outside workspace: $targetFullPath"
    }
}

foreach ($target in @($artifactDir, $buildRoot, $zipPath, $checksumsPath)) {
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
}
if (Test-Path -LiteralPath $distRoot) {
    Get-ChildItem -LiteralPath $distRoot -Filter "$artifactName.zip.part*" -File | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Force
    }
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

if (-not $SkipWorker) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $projectRoot "tools\build-worker.ps1") -PackageForApp -OneFile
    if ($LASTEXITCODE -ne 0) { throw "Worker bundle build failed: exit code $LASTEXITCODE" }
}

$appProject = Join-Path $projectRoot "src\YunKao.App\YunKao.App.csproj"
& dotnet publish $appProject -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "WinUI publish failed: exit code $LASTEXITCODE" }

$workerPath = Join-Path $projectRoot "worker\YunKao.Worker.exe"
if (-not (Test-Path -LiteralPath $workerPath)) { throw "Worker bundle not found: $workerPath" }
$publishedWorker = Join-Path $publishDir "worker\YunKao.Worker.exe"
if (-not (Test-Path -LiteralPath $publishedWorker)) { throw "Published WinUI app does not contain Worker: $publishedWorker" }
if (-not (Test-Path -LiteralPath (Join-Path $publishDir "Scripts\yunkao-bridge.js"))) { throw "Published WinUI app does not contain Bridge" }

$artifactAppDir = Join-Path $artifactDir "app"
New-Item -ItemType Directory -Path $artifactDir -Force | Out-Null
Copy-Item -LiteralPath $publishDir -Destination $artifactAppDir -Recurse -Force

$cscPath = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $cscPath)) { throw "C# compiler not found for launcher: $cscPath" }
$launcherSource = Join-Path $projectRoot "tools\Launcher.cs"
$launcherAsmInfo = Join-Path $buildRoot "LauncherAssemblyInfo.cs"
@"
using System.Reflection;
[assembly: AssemblyTitle("融智云考桌面版")]
[assembly: AssemblyProduct("融智云考桌面版")]
[assembly: AssemblyVersion("$version.0")]
[assembly: AssemblyFileVersion("$version.0")]
"@ | Set-Content -LiteralPath $launcherAsmInfo -Encoding UTF8

$iconPath = Join-Path $projectRoot "src\YunKao.App\Assets\AppIcon.ico"
if (-not (Test-Path -LiteralPath $iconPath)) { $iconPath = Join-Path $projectRoot "app_icon.ico" }
$launcherExe = Join-Path $artifactDir "YunKao.exe"
& $cscPath /nologo /target:winexe /optimize+ /platform:x64 /utf8output "/win32icon:$iconPath" "/out:$launcherExe" $launcherSource $launcherAsmInfo
if ($LASTEXITCODE -ne 0) { throw "Launcher build failed: exit code $LASTEXITCODE" }

$readmePath = (Get-ChildItem -LiteralPath $projectRoot -Filter "README_*.txt" | Select-Object -First 1).FullName
if ([string]::IsNullOrWhiteSpace($readmePath)) { throw "Release README not found" }
Copy-Item -LiteralPath $readmePath -Destination (Join-Path $artifactDir "README.txt") -Force
Copy-Item -LiteralPath $versionPath -Destination (Join-Path $artifactAppDir "VERSION") -Force

$releaseManifest = [ordered]@{
    version = $version
    platform = "windows-x64"
    generatedAt = [DateTimeOffset]::UtcNow.ToString("O")
    workerSha256 = (Get-FileHash -LiteralPath (Join-Path $artifactAppDir "worker\YunKao.Worker.exe") -Algorithm SHA256).Hash
    bridgeSha256 = (Get-FileHash -LiteralPath (Join-Path $artifactAppDir "Scripts\yunkao-bridge.js") -Algorithm SHA256).Hash
}
$releaseManifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $artifactAppDir "release-manifest.json") -Encoding UTF8

& (Join-Path $projectRoot "tools\verify-release.ps1") -ArtifactPath $artifactDir -ExpectedVersion $version
& python (Join-Path $projectRoot "tools\smoke-worker.py") (Join-Path $artifactAppDir "worker\YunKao.Worker.exe")
if ($LASTEXITCODE -ne 0) { throw "Packaged Worker smoke test failed: exit code $LASTEXITCODE" }

& tar.exe -a -c -f $zipPath -C $distRoot $artifactName
if ($LASTEXITCODE -ne 0) { throw "Archive creation failed: exit code $LASTEXITCODE" }

$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($checksumsPath, "$zipHash  $artifactName.zip`n", $utf8NoBom)

$splitParts = @()
$zipSize = (Get-Item -LiteralPath $zipPath).Length
$splitThresholdBytes = 95MB
$chunkSizeBytes = 90MB
if ($zipSize -gt $splitThresholdBytes) {
    $inputStream = [IO.File]::OpenRead($zipPath)
    try {
        $buffer = New-Object byte[] (4MB)
        $partIndex = 1
        while ($inputStream.Position -lt $inputStream.Length) {
            $partPath = Join-Path $distRoot ("$artifactName.zip.part{0:D2}" -f $partIndex)
            $remaining = [Math]::Min([long]$chunkSizeBytes, $inputStream.Length - $inputStream.Position)
            $outputStream = [IO.File]::Create($partPath)
            try {
                while ($remaining -gt 0) {
                    $toRead = [int][Math]::Min([long]$buffer.Length, $remaining)
                    $read = $inputStream.Read($buffer, 0, $toRead)
                    if ($read -le 0) { break }
                    $outputStream.Write($buffer, 0, $read)
                    $remaining -= $read
                }
            } finally {
                $outputStream.Dispose()
            }
            $splitParts += $partPath
            $partIndex++
        }
    } finally {
        $inputStream.Dispose()
    }
}

Write-Host ""
Write-Host "YunKao Desktop $version release bundle built" -ForegroundColor Green
Write-Host "Artifact directory: $artifactDir"
Write-Host "Archive: $zipPath ($([Math]::Round($zipSize / 1MB, 1)) MB)"
Write-Host "Checksums: $checksumsPath ($zipHash)"
if ($splitParts.Count -gt 0) {
    Write-Host "Gitee split parts ($($splitParts.Count)):"
    foreach ($part in $splitParts) {
        $mb = [Math]::Round((Get-Item -LiteralPath $part).Length / 1MB, 1)
        Write-Host "  - $part ($mb MB)"
    }
}
