param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$TutkLicenseKey = "",
    [string]$LicenseApiUrl = "",
    [string]$LicenseApiSecret = "",
    [switch]$SkipInstaller,
    [switch]$CreatePortableZip
)

$ErrorActionPreference = "Stop"

$repoRoot    = Split-Path -Parent $PSScriptRoot
$slnPath     = Join-Path $repoRoot "OmniWatch.slnx"
$appProj     = Join-Path $repoRoot "src\OmniWatch.App\OmniWatch.App.csproj"
$distRoot    = Join-Path $repoRoot "dist"
$publishDir  = Join-Path $distRoot "OmniWatch-win-x64"
$issPath     = Join-Path $repoRoot "installer\OmniWatch.iss"
$debugBinDir = Join-Path $repoRoot "src\OmniWatch.App\bin\Debug\net10.0"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " OmniWatch 一鍵編譯、打包與 Windows 安裝檔製作 (v$Version)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# 1. Clean previous publish output
if (Test-Path $publishDir) {
    Write-Host "[1/6] 清理舊的發行目錄..." -ForegroundColor Yellow
    Remove-Item -Recurse -Force $publishDir
}
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

# 2. Release Build + Self-Contained Publish (win-x64)
Write-Host "[2/6] 執行 $Configuration 建置與 Windows x64 獨立發行..." -ForegroundColor Yellow
$publishArgs = @(
    "publish", $appProj,
    "-c", $Configuration,
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:Version=$Version",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-o", $publishDir
)
if (-not [string]::IsNullOrWhiteSpace($TutkLicenseKey)) {
    Write-Host "      [編譯期加密內嵌靜態 TUTK License Key — 發行檔不含明文 .lic]" -ForegroundColor Green
    $publishArgs += "-p:TutkLicenseKey=$TutkLicenseKey"
}
if (-not [string]::IsNullOrWhiteSpace($LicenseApiUrl)) {
    $publishArgs += "-p:LicenseApiUrl=$LicenseApiUrl"
}
if (-not [string]::IsNullOrWhiteSpace($LicenseApiSecret)) {
    Write-Host "      [編譯期加密內嵌雲端授權 API 驗證密鑰 — 動態下發模式]" -ForegroundColor Green
    $publishArgs += "-p:LicenseApiSecret=$LicenseApiSecret"
}
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失敗 (結束碼 $LASTEXITCODE)" }

# Safety guarantee: never leak any stray plaintext .lic file into the user-facing distribution folder
Get-ChildItem -Path $publishDir -Filter "*.lic" -ErrorAction SilentlyContinue | Remove-Item -Force

# 3. Bundle FFmpeg 8.1 LGPL Shared DLLs
$targetFfmpeg = Join-Path $publishDir "ffmpeg"
$cachedFfmpeg = Join-Path $debugBinDir "ffmpeg"
if ((Test-Path $cachedFfmpeg) -and (Test-Path (Join-Path $cachedFfmpeg "avcodec-62.dll"))) {
    Write-Host "[3/6] 複製本機 FFmpeg 8.1 LGPL DLL..." -ForegroundColor Yellow
    Copy-Item -Recurse -Force $cachedFfmpeg $targetFfmpeg
} else {
    Write-Host "[3/6] 下載 FFmpeg 8.1 LGPL DLL..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "fetch-ffmpeg-lgpl.ps1") -TargetDir $targetFfmpeg
}

# 4. Bundle Apache-2.0 AI Models (YOLOX-S + PP-OCRv3)
$targetModels = Join-Path $publishDir "models"
$cachedModels = Join-Path $debugBinDir "models"
if ((Test-Path $cachedModels) -and (Test-Path (Join-Path $cachedModels "yolox_s.onnx"))) {
    Write-Host "[4/6] 複製本機 Apache-2.0 AI 模型..." -ForegroundColor Yellow
    Copy-Item -Recurse -Force $cachedModels $targetModels
} else {
    Write-Host "[4/6] 下載 Apache-2.0 AI 模型..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "fetch-ai-models.ps1") -OutputDir $targetModels
}

# 5. Copy License & Third-Party Notices into package
Write-Host "[5/6] 複製授權書 (LICENSE / THIRD_PARTY_NOTICES.md)..." -ForegroundColor Yellow
Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $publishDir "LICENSE.txt")
Copy-Item -Force (Join-Path $repoRoot "THIRD_PARTY_NOTICES.md") (Join-Path $publishDir "THIRD_PARTY_NOTICES.md")

# Report if official TUTK DLLs were bundled
$hasTutk = (Test-Path (Join-Path $publishDir "P2PTunnelAPIs.dll")) -and (Test-Path (Join-Path $publishDir "IOTCAPIs.dll"))
if ($hasTutk) {
    Write-Host "      [偵測到官方 TUTK Kalay P2P SDK DLL，已一併打包]" -ForegroundColor Green
} else {
    Write-Host "      [標準開源版：未含私有 TUTK DLL（IP/DDNS/RTSP/AI 全功能就緒）]" -ForegroundColor DarkGray
}

# Optional portable ZIP archive
if ($CreatePortableZip) {
    $zipPath = Join-Path $distRoot "OmniWatch-$Version-win-x64-portable.zip"
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Write-Host "      正在建立免安裝壓縮包：$zipPath" -ForegroundColor Yellow
    Compress-Archive -Path "$publishDir\*" -DestinationPath $zipPath -CompressionLevel Optimal
}

# 6. Build Windows Installer via Inno Setup 6 (if installed)
if (-not $SkipInstaller) {
    $iscc = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if ($iscc) {
        Write-Host "[6/6] 使用 Inno Setup 6 編譯正式 Windows 安裝程式..." -ForegroundColor Yellow
        & $iscc "/DAppVersion=$Version" "/DSourceDir=$publishDir" "/DOutputDir=$distRoot" $issPath
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup 編譯失敗 (結束碼 $LASTEXITCODE)" }

        $setupExe = Join-Path $distRoot "OmniWatch-Setup-$Version-win-x64.exe"
        $sizeMb = [Math]::Round((Get-Item $setupExe).Length / 1MB, 2)
        Write-Host ""
        Write-Host "✅ 安裝程式製作完成：$setupExe ($sizeMb MB)" -ForegroundColor Green
    } else {
        Write-Host "[6/6] 未偵測到 Inno Setup 6 (ISCC.exe)，略過 .exe 安裝檔編譯。" -ForegroundColor DarkYellow
        Write-Host "      請安裝 Inno Setup 6 (winget install JRSoftware.InnoSetup) 後重跑即可產出 Setup.exe。" -ForegroundColor DarkYellow
    }
}

Write-Host ""
Write-Host "發行目錄就緒：$publishDir" -ForegroundColor Cyan
