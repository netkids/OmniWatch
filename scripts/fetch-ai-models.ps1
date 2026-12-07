param(
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $OutputDir = Join-Path $repoRoot "src\OmniWatch.App\bin\Debug\net10.0\models"
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
Write-Host "AI 模型將下載至：$OutputDir" -ForegroundColor Cyan

$models = @(
    @{
        Name = "yolox_s.onnx"
        Desc = "OpenCV Zoo YOLOX-S 人車物件偵測 (Apache-2.0)"
        Url  = "https://github.com/opencv/opencv_zoo/raw/main/models/object_detection_yolox/object_detection_yolox_2022nov.onnx"
        MinBytes = 10000000
    },
    @{
        Name = "plate_yolox_tiny_640.onnx"
        Desc = "open-lpr YOLOX-Tiny 專用車牌定位模型 (Apache-2.0)"
        Url  = "https://huggingface.co/faisalthaheem/open-lpr-models/resolve/main/onnx/plate_yolox_tiny_640.onnx"
        MinBytes = 15000000
    },
    @{
        Name = "en_ppocr_v3_det.onnx"
        Desc = "RapidOCR PP-OCRv3 文字框偵測備援模型 (Apache-2.0)"
        Url  = "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4/en_PP-OCRv3_det_infer.onnx"
        MinBytes = 500000
    },
    @{
        Name = "en_ppocr_v4_rec.onnx"
        Desc = "PaddleOCR PP-OCRv4 英文/數字文字辨識模型 (Apache-2.0)"
        Url  = "https://huggingface.co/breezedeus/cnocr-ppocr-en_PP-OCRv4/resolve/main/en_PP-OCRv4_rec_infer.onnx"
        MinBytes = 5000000
    },
    @{
        Name = "en_dict.txt"
        Desc = "PaddleOCR 英文/數字標準字元字典 (Apache-2.0)"
        Url  = "https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/main/ppocr/utils/en_dict.txt"
        MinBytes = 100
    }
)

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

foreach ($m in $models) {
    $dest = Join-Path $OutputDir $m.Name
    if ((Test-Path $dest) -and ((Get-Item $dest).Length -ge $m.MinBytes)) {
        Write-Host "[已存在] $($m.Name) ($([Math]::Round((Get-Item $dest).Length / 1MB, 2)) MB)" -ForegroundColor Green
        continue
    }

    Write-Host "[下載中] $($m.Name) - $($m.Desc)..." -ForegroundColor Yellow
    $tmp = "$dest.tmp"
    if (Test-Path $tmp) { Remove-Item $tmp -Force }

    curl.exe -fL --retry 3 --retry-delay 2 -o $tmp $m.Url
    if ($LASTEXITCODE -ne 0) {
        throw "下載 $($m.Name) 失敗，curl 結束碼：$LASTEXITCODE"
    }

    $size = (Get-Item $tmp).Length
    if ($size -lt $m.MinBytes) {
        Remove-Item $tmp -Force
        throw "下載檔案 $($m.Name) 大小異常 ($size bytes)，可能連結有誤"
    }

    Move-Item -Force $tmp $dest
    Write-Host "[完成] $($m.Name) ($([Math]::Round($size / 1MB, 2)) MB)" -ForegroundColor Green
}

Write-Host ""
Write-Host "全部商業友善 (Apache-2.0) AI 模型皆已就緒！" -ForegroundColor Green
