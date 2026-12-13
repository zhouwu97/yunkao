# Sync a local dist/ release bundle to Gitee Releases.
# Uploads split parts (*.zip.part01..N) when present (or single .zip if <= 95 MB),
# and always uploads SHA256SUMS.txt LAST so clients only see the checksum file once
# all package files are ready.
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param(
    [string]$Tag = "",
    [string]$DistDir = "",
    [string]$GiteeRepo = "",
    [string]$Token = "",
    [string]$Title = "",
    [string]$Notes = "",
    [string]$NotesFile = "",
    [switch]$Prerelease,
    [switch]$SkipTagPush
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$projectRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

if ([string]::IsNullOrWhiteSpace($GiteeRepo)) {
    $GiteeRepo = if ($env:GITEE_REPO) { $env:GITEE_REPO } else { "chunhezi/yunkao" }
}
if ([string]::IsNullOrWhiteSpace($Token)) { $Token = $env:GITEE_TOKEN }
if ([string]::IsNullOrWhiteSpace($Token)) {
    throw "Missing Gitee token. Pass -Token or set environment variable GITEE_TOKEN."
}
if ([string]::IsNullOrWhiteSpace($DistDir)) { $DistDir = Join-Path $projectRoot "dist" }
if ([string]::IsNullOrWhiteSpace($Tag)) {
    $version = (Get-Content -Raw -LiteralPath (Join-Path $projectRoot "VERSION")).Trim()
    $Tag = "v$version"
}

$plainVersion = $Tag.TrimStart('v', 'V')
if ([string]::IsNullOrWhiteSpace($Title)) { $Title = "YunKao Desktop $plainVersion" }
$isPrerelease = $Prerelease.IsPresent -or ($Tag -like "*-*")
$artifactName = "yunkao-desktop-v$plainVersion-windows-x64"
$zipPath = Join-Path $DistDir "$artifactName.zip"
$checksumsPath = Join-Path $DistDir "SHA256SUMS.txt"

if (-not (Test-Path -LiteralPath $checksumsPath)) {
    if (-not (Test-Path -LiteralPath $zipPath)) {
        throw "Neither SHA256SUMS.txt nor $zipPath found in $DistDir. Run build_unified_bundle.ps1 first."
    }
    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($checksumsPath, "$hash  $artifactName.zip`n", $utf8NoBom)
}

$parts = @(Get-ChildItem -LiteralPath $DistDir -Filter "$artifactName.zip.part*" -File | Sort-Object Name)
$uploadFiles = @()
if ($parts.Count -gt 0) {
    $uploadFiles += $parts.FullName
} elseif (Test-Path -LiteralPath $zipPath) {
    if ((Get-Item -LiteralPath $zipPath).Length -gt 95MB) {
        throw "$zipPath exceeds 95 MB and no .part* files were found. Re-run build_unified_bundle.ps1 to generate split parts."
    }
    $uploadFiles += $zipPath
} else {
    throw "No release package found in $DistDir for $artifactName"
}
# Always upload SHA256SUMS.txt last.
$uploadFiles += $checksumsPath

$tempNotes = $null
if (-not [string]::IsNullOrWhiteSpace($NotesFile)) {
    if (-not (Test-Path -LiteralPath $NotesFile)) { throw "NotesFile not found: $NotesFile" }
    $notesPath = [IO.Path]::GetFullPath($NotesFile)
} else {
    $tempNotes = Join-Path $env:TEMP ("yunkao-release-notes-" + [Guid]::NewGuid().ToString("N") + ".md")
    $bodyText = if (-not [string]::IsNullOrWhiteSpace($Notes)) { $Notes } else { "Release $Tag" }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($tempNotes, $bodyText, $utf8NoBom)
    $notesPath = $tempNotes
}

try {
    $owner = ($GiteeRepo -split '/')[0]
    $commit = (& git -C $projectRoot rev-parse "$Tag^{commit}" 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($commit)) {
        $commit = (& git -C $projectRoot rev-parse "HEAD").Trim()
    } else {
        $commit = $commit.Trim()
    }

    if (-not $SkipTagPush) {
        Write-Host "Pushing tag $Tag ($commit) to Gitee $GiteeRepo..."
        & git -C $projectRoot push "https://${owner}:${Token}@gitee.com/$GiteeRepo.git" "${commit}:refs/tags/$Tag"
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Tag push returned exit code $LASTEXITCODE (tag may already exist); continuing."
        }
    }

    $api = "https://gitee.com/api/v5/repos/$GiteeRepo"
    $releaseId = $null
    $respTemp = Join-Path $env:TEMP ("yunkao-gitee-resp-" + [Guid]::NewGuid().ToString("N") + ".json")
    try {
        & curl.exe -s --fail -o $respTemp "$api/releases/tags/${Tag}?access_token=$Token"
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $respTemp)) {
            $existingRelease = [IO.File]::ReadAllText($respTemp, [Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($existingRelease -and $existingRelease.id) { $releaseId = $existingRelease.id }
        }
    } catch { Write-Warning "Existing release lookup failed: $($_.Exception.Message)" } finally {
        if (Test-Path -LiteralPath $respTemp) { Remove-Item -LiteralPath $respTemp -Force -ErrorAction SilentlyContinue }
    }

    if (-not $releaseId) {
        Write-Host "Creating Gitee release $Tag..."
        $preValue = if ($isPrerelease) { "true" } else { "false" }
        $createJson = & curl.exe -sS --fail-with-body -X POST "$api/releases" `
            --form-string "access_token=$Token" `
            --form-string "tag_name=$Tag" `
            --form-string "name=$Title" `
            -F "body=<$notesPath" `
            --form-string "prerelease=$preValue" `
            --form-string "target_commitish=$commit"
        if ($LASTEXITCODE -ne 0) { throw "Failed to create Gitee release: $createJson" }
        $releaseId = ($createJson | ConvertFrom-Json).id
    }
    Write-Host "Gitee release id: $releaseId"

    $existingAssets = @()
    $attachTemp = Join-Path $env:TEMP ("yunkao-gitee-attach-" + [Guid]::NewGuid().ToString("N") + ".json")
    try {
        & curl.exe -sS --fail -o $attachTemp "$api/releases/$releaseId/attach_files?access_token=$Token&per_page=100" 2>$null
        if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $attachTemp)) {
            $attached = [IO.File]::ReadAllText($attachTemp, [Text.Encoding]::UTF8) | ConvertFrom-Json
            $existingAssets = @($attached | ForEach-Object { $_.name })
        }
    } catch { } finally {
        if (Test-Path -LiteralPath $attachTemp) { Remove-Item -LiteralPath $attachTemp -Force -ErrorAction SilentlyContinue }
    }

    foreach ($file in $uploadFiles) {
        $name = [IO.Path]::GetFileName($file)
        if ($existingAssets -contains $name) {
            Write-Host "Skipping already uploaded asset: $name"
            continue
        }
        $mb = [Math]::Round((Get-Item -LiteralPath $file).Length / 1MB, 1)
        Write-Host "Uploading $name ($mb MB)..."
        & curl.exe -sS --fail-with-body -X POST "$api/releases/$releaseId/attach_files" `
            --form-string "access_token=$Token" `
            -F "file=@$file" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to upload $name to Gitee release $releaseId" }
        $existingAssets += $name
    }

    Write-Host "Synced to https://gitee.com/$GiteeRepo/releases/tag/$Tag" -ForegroundColor Green
} finally {
    if ($tempNotes -and (Test-Path -LiteralPath $tempNotes)) {
        Remove-Item -LiteralPath $tempNotes -Force -ErrorAction SilentlyContinue
    }
}
