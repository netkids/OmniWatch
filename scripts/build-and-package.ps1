param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$TutkLicenseKey = "",
    [string]$LicenseApiUrl = "",
    [string]$LicenseApiSecret = "",
    [switch]$SkipInstaller,
    [switch]$CreatePortableZip,
    [switch]$CreatePortableExe,
    [switch]$PortableOnly,
    [switch]$IncludeVendorSdks
)

$ErrorActionPreference = "Stop"

$repoRoot     = Split-Path -Parent $PSScriptRoot
$appProj      = Join-Path $repoRoot "src\OmniWatch.App\OmniWatch.App.csproj"
$distRoot     = Join-Path $repoRoot "dist"
$publishDir   = Join-Path $distRoot "OmniWatch-win-x64"
$issPath      = Join-Path $repoRoot "installer\OmniWatch.iss"
$debugBinDir  = Join-Path $repoRoot "src\OmniWatch.App\bin\Debug\net10.0"
$tutkNativeDir = Join-Path $repoRoot "src\OmniWatch.Protocols\Native\win-x64"

if ($PortableOnly) {
    $CreatePortableExe = $true
    $SkipInstaller = $true
}

New-Item -ItemType Directory -Force -Path $distRoot | Out-Null

function Get-SecretPublishArgs {
    $extra = @()
    if (-not [string]::IsNullOrWhiteSpace($TutkLicenseKey)) {
        Write-Host "      [編譯期加密內嵌靜態 TUTK License Key — 發行檔不含明文 .lic]" -ForegroundColor Green
        $extra += "-p:TutkLicenseKey=$TutkLicenseKey"
    }
    if (-not [string]::IsNullOrWhiteSpace($LicenseApiUrl)) {
        $extra += "-p:LicenseApiUrl=$LicenseApiUrl"
    }
    if (-not [string]::IsNullOrWhiteSpace($LicenseApiSecret)) {
        Write-Host "      [編譯期加密內嵌雲端授權 API 驗證密鑰 — 動態下發模式]" -ForegroundColor Green
        $extra += "-p:LicenseApiSecret=$LicenseApiSecret"
    }
    if (-not $IncludeVendorSdks) {
        $extra += "-p:ExcludeVendorSdks=true"
    }
    return $extra
}

function Copy-OrFetchFfmpeg([string]$TargetFfmpegDir) {
    $candidates = @(
        (Join-Path $debugBinDir "ffmpeg"),
        (Join-Path $publishDir "ffmpeg")
    )
    foreach ($src in $candidates) {
        if ((Test-Path $src) -and (Test-Path (Join-Path $src "avcodec-62.dll"))) {
            if ([System.IO.Path]::GetFullPath($src) -ne [System.IO.Path]::GetFullPath($TargetFfmpegDir)) {
                Copy-Item -Recurse -Force $src $TargetFfmpegDir
            }
            return
        }
    }
    & (Join-Path $PSScriptRoot "fetch-ffmpeg-lgpl.ps1") -TargetDir $TargetFfmpegDir
}

function Copy-OrFetchModels([string]$TargetModelsDir) {
    $requiredModels = @(
        "yolox_s.onnx",
        "plate_yolox_tiny_640.onnx",
        "en_ppocr_v3_det.onnx",
        "en_ppocr_v4_rec.onnx",
        "en_dict.txt"
    )
    $candidates = @(
        (Join-Path $debugBinDir "models"),
        (Join-Path $publishDir "models")
    )
    foreach ($src in $candidates) {
        $hasAll = (Test-Path $src)
        if ($hasAll) {
            foreach ($m in $requiredModels) {
                if (-not (Test-Path (Join-Path $src $m))) {
                    $hasAll = $false
                    break
                }
            }
        }
        if ($hasAll) {
            New-Item -ItemType Directory -Force -Path $TargetModelsDir | Out-Null
            if ([System.IO.Path]::GetFullPath($src) -ne [System.IO.Path]::GetFullPath($TargetModelsDir)) {
                foreach ($m in $requiredModels) {
                    Copy-Item -Force (Join-Path $src $m) (Join-Path $TargetModelsDir $m)
                }
            }
            return
        }
    }
    & (Join-Path $PSScriptRoot "fetch-ai-models.ps1") -OutputDir $TargetModelsDir
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " OmniWatch 一鍵編譯、打包與 Windows 發行製作 (v$Version)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

if (-not $PortableOnly) {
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
    ) + (Get-SecretPublishArgs)

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失敗 (結束碼 $LASTEXITCODE)" }

    # Safety guarantee: never leak any stray plaintext .lic file into the user-facing distribution folder
    Get-ChildItem -Path $publishDir -Filter "*.lic" -ErrorAction SilentlyContinue | Remove-Item -Force

    # Safety guarantee: never bundle proprietary third-party vendor SDK DLLs into public open-source releases unless opted in
    if (-not $IncludeVendorSdks) {
        foreach ($vendorDir in @("hikvision", "dahua")) {
            $vp = Join-Path $publishDir $vendorDir
            if (Test-Path $vp) {
                Remove-Item -Recurse -Force $vp
            }
        }
    }

    # 3. Bundle FFmpeg 8.1 LGPL Shared DLLs
    Write-Host "[3/6] 準備 FFmpeg 8.1 LGPL DLL..." -ForegroundColor Yellow
    Copy-OrFetchFfmpeg (Join-Path $publishDir "ffmpeg")

    # 4. Bundle Apache-2.0 AI Models (YOLOX-S + PP-OCRv3)
    Write-Host "[4/6] 準備 Apache-2.0 AI 模型..." -ForegroundColor Yellow
    Copy-OrFetchModels (Join-Path $publishDir "models")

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
}

# Build True Single-File Portable EXE (self-extracting FFmpeg LGPL + AI Models + .NET 10 runtime)
if ($CreatePortableExe) {
    Write-Host ""
    Write-Host "[Portable] 開始製作單檔免安裝可攜版 EXE (OmniWatch-Portable-$Version-win-x64.exe)..." -ForegroundColor Cyan

    $portableWorkRoot = Join-Path $repoRoot "obj\portable-assets"
    $stageDir         = Join-Path $portableWorkRoot "stage"
    $assetsZipPath    = Join-Path $portableWorkRoot "OmniWatch.RuntimeAssets.zip"
    $portableTmpOut   = Join-Path $distRoot "OmniWatch-portable-tmp"
    $portableExePath  = Join-Path $distRoot "OmniWatch-Portable-$Version-win-x64.exe"

    if (Test-Path $portableWorkRoot) { Remove-Item -Recurse -Force $portableWorkRoot }
    if (Test-Path $portableTmpOut)   { Remove-Item -Recurse -Force $portableTmpOut }
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    Write-Host "      [1/3] 壓縮執行期資源包 (FFmpeg LGPL + AI 模型 + 授權聲明)..." -ForegroundColor Yellow
    Copy-OrFetchFfmpeg (Join-Path $stageDir "ffmpeg")
    Copy-OrFetchModels (Join-Path $stageDir "models")
    Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $stageDir "LICENSE.txt")
    Copy-Item -Force (Join-Path $repoRoot "THIRD_PARTY_NOTICES.md") (Join-Path $stageDir "THIRD_PARTY_NOTICES.md")

    # Optionally include official TUTK DLLs if placed in Native\win-x64 (never include *.lic)
    if (Test-Path $tutkNativeDir) {
        $tutkDlls = Get-ChildItem -Path $tutkNativeDir -Filter "*.dll" -ErrorAction SilentlyContinue
        if ($tutkDlls -and $tutkDlls.Count -gt 0) {
            $stageTutk = Join-Path $stageDir "tutk"
            New-Item -ItemType Directory -Force -Path $stageTutk | Out-Null
            foreach ($dll in $tutkDlls) {
                Copy-Item -Force $dll.FullName (Join-Path $stageTutk $dll.Name)
            }
            Write-Host "      [偵測到官方 TUTK DLL ($($tutkDlls.Count) 個)，已併入可攜執行檔資源包]" -ForegroundColor Green
        }
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageDir,
        $assetsZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )
    $zipMb = [Math]::Round((Get-Item $assetsZipPath).Length / 1MB, 2)
    Write-Host "      資源包壓縮完成 ($zipMb MB)" -ForegroundColor DarkGray

    Write-Host "      [2/3] 編譯 .NET 10 Single-File 獨立可攜執行檔..." -ForegroundColor Yellow
    $portableArgs = @(
        "publish", $appProj,
        "-c", $Configuration,
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:Version=$Version",
        "-p:OmniWatchPortable=true",
        "-p:PortableAssetsZip=$assetsZipPath",
        "-o", $portableTmpOut
    ) + (Get-SecretPublishArgs)

    & dotnet @portableArgs
    if ($LASTEXITCODE -ne 0) { throw "Portable EXE dotnet publish 失敗 (結束碼 $LASTEXITCODE)" }

    $builtExe = Join-Path $portableTmpOut "OmniWatch.exe"
    if (-not (Test-Path $builtExe)) {
        throw "找不到編譯後的單檔執行檔：$builtExe"
    }

    Write-Host "      [3/3] 封裝產出並清理暫存檔..." -ForegroundColor Yellow
    Copy-Item -Force $builtExe $portableExePath
    Remove-Item -Recurse -Force $portableTmpOut
    Remove-Item -Recurse -Force $portableWorkRoot

    $portableMb = [Math]::Round((Get-Item $portableExePath).Length / 1MB, 2)
    Write-Host ""
    Write-Host "✅ 單檔免安裝可攜版 EXE 製作完成：${portableExePath} ($portableMb MB)" -ForegroundColor Green
}

Write-Host ""
Write-Host "發行作業完成！輸出目錄：$distRoot" -ForegroundColor Cyan
