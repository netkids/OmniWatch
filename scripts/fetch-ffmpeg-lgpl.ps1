# Downloads the LGPL-only FFmpeg 8.1 shared DLLs (no GPL codecs) for commercial-safe dynamic linking.
param(
    [string]$TargetDir = "$PSScriptRoot\..\src\OmniWatch.App\bin\Debug\net10.0\ffmpeg"
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$preferredUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip"
$downloadUrl = $null

try {
    Write-Host "Querying BtbN/FFmpeg-Builds latest release for FFmpeg 8.1 LGPL shared..." -ForegroundColor Cyan
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/tags/latest" -Headers @{ "User-Agent" = "OmniWatch" }
    $asset = $release.assets | Where-Object { $_.name -like "ffmpeg-n8.1*win64-lgpl-shared*.zip" } | Select-Object -First 1
    if ($null -ne $asset) {
        $downloadUrl = $asset.browser_download_url
        Write-Host "Found asset: $($asset.name)" -ForegroundColor Green
    }
} catch {
    Write-Warning "GitHub API lookup failed ($($_.Exception.Message)); falling back to direct URL."
}

if ([string]::IsNullOrWhiteSpace($downloadUrl)) {
    $downloadUrl = $preferredUrl
}

$tempZip = Join-Path $env:TEMP "ffmpeg-n8.1-lgpl-shared.zip"
$tempExtract = Join-Path $env:TEMP "ffmpeg-n8.1-lgpl-extract"

Write-Host "Downloading: $downloadUrl" -ForegroundColor Cyan
Invoke-WebRequest -Uri $downloadUrl -OutFile $tempZip -UseBasicParsing

if (Test-Path $tempExtract) { Remove-Item -Recurse -Force $tempExtract }
Expand-Archive -Path $tempZip -DestinationPath $tempExtract -Force

$binDir = Get-ChildItem -Path $tempExtract -Directory | Select-Object -First 1 | ForEach-Object { Join-Path $_.FullName "bin" }
if (-not (Test-Path $binDir)) {
    throw "Failed to locate bin directory inside FFmpeg archive."
}

New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
Copy-Item -Path (Join-Path $binDir "*.dll") -Destination $TargetDir -Force

Remove-Item -Force $tempZip -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force $tempExtract -ErrorAction SilentlyContinue

Write-Host "LGPL FFmpeg 8.1 DLLs installed to: $TargetDir" -ForegroundColor Green
Get-ChildItem -Path $TargetDir -Filter "*.dll" | Select-Object -ExpandProperty Name
