# Third-Party Notices

OmniWatch uses the following open-source libraries and AI models under commercial-friendly licenses:

1. **Avalonia UI** (`Avalonia`, `Avalonia.Desktop`, `Avalonia.Themes.Fluent`, `Avalonia.Fonts.Inter`)
   - License: MIT License
   - Copyright (c) AvaloniaUI OÜ

2. **CommunityToolkit.Mvvm**
   - License: MIT License
   - Copyright (c) .NET Foundation and Contributors

3. **FFmpeg.AutoGen** (Dynamic bindings)
   - License: GNU Lesser General Public License v3.0 (LGPL-3.0)
   - Linked dynamically as a separate assembly.

4. **FFmpeg** (Shared Libraries, LGPL build only — built without `--enable-gpl` and without `--enable-nonfree`)
   - License: GNU Lesser General Public License v2.1 (LGPL-2.1)
   - Dynamically loaded at runtime (`avcodec-*.dll`, `avformat-*.dll`, `avutil-*.dll`, `swscale-*.dll`).
   - Source code available at https://ffmpeg.org/download.html

5. **ONNX Runtime (`Microsoft.ML.OnnxRuntime.DirectML`)**
   - License: MIT License
   - Copyright (c) Microsoft Corporation

6. **Microsoft.Data.Sqlite & SQLitePCLRaw**
   - License: MIT License / Apache License 2.0 (SQLite engine in Public Domain)
   - Copyright (c) .NET Foundation and Contributors

7. **YOLOX-S Object Detection Model (`object_detection_yolox_2022nov.onnx`)**
   - License: Apache License 2.0
   - Source: Megvii YOLOX / OpenCV Zoo (`opencv/opencv_zoo`)

8. **YOLOX-Tiny Dedicated License Plate Detection Model (`plate_yolox_tiny_640.onnx`)**
   - License: Apache License 2.0
   - Source: open-lpr (`faisalthaheem/open-lpr-models`, trained on Megvii YOLOX Apache-2.0 — zero AGPL dependencies)

9. **PP-OCRv3 Detection & PP-OCRv4 English Recognition Models (`en_PP-OCRv3_det_infer.onnx`, `en_PP-OCRv4_rec_infer.onnx`, `en_dict.txt`)**
   - License: Apache License 2.0
   - Source: PaddleOCR / RapidOCR / CnOCR (`PaddlePaddle/PaddleOCR`, `SWHL/RapidOCR`, `breezedeus/cnocr-ppocr-en_PP-OCRv4`)

---

## Optional User / Partner-Provided Vendor SDKs (Not Bundled)

OmniWatch provides clean dynamic runtime loading (`NativeLibrary.TryLoad`) interfaces for the following proprietary vendor SDKs. **No binary DLLs, headers, or license keys from these vendors are included in this repository or in public OmniWatch releases.** Users or authorized commercial partners who drop these DLLs into local plugin directories must obtain them directly from the respective vendors and comply with each vendor's license terms:

10. **ThroughTek (TUTK) Kalay P2P SDK** (`IOTCAPIs.dll`, `P2PTunnelAPIs.dll`, `TUTKGlobalAPIs.dll`)
    - Commercial proprietary SDK by ThroughTek Co., Ltd. (Requires official TUTK license key / cloud provisioning).

11. **Hikvision Device Network SDK (`HCNetSDK.dll`, `HCCore.dll`, `HCNetSDKCom\*.dll`)**
    - Proprietary SDK by Hangzhou Hikvision Digital Technology Co., Ltd.
    - Dynamically loaded at runtime from `hikvision\` or `%APPDATA%\OmniWatch\hikvision\` when direct TCP port 8000 or EZVIZ / Hik-Connect cloud serial-number access is used.

12. **Dahua Device Network SDK (`dhnetsdk.dll` / `netsdk.dll`, `dhconfigsdk.dll`, `avnetsdk.dll`)**
    - Proprietary SDK by Zhejiang Dahua Technology Co., Ltd.
    - Dynamically loaded at runtime from `dahua\` or `%APPDATA%\OmniWatch\dahua\` when direct TCP port 37777 access is used.
