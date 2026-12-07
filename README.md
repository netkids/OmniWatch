# OmniWatch

基於 **.NET 10 + Avalonia UI 11.3 + FFmpeg LGPL (`D3D11VA` GPU 硬體解碼) + ONNX Runtime DirectML AI 引擎** 打造的現代化多端點智慧監控視牆客戶端（全商用友善 MIT / Apache-2.0 / LGPL 動態連結架構）。

---

## 核心特色

- **跨多台 DVR 任意混排（最高 36 格，16 種圖像化分割佈局）**：頂部提供常用 **`1` / `4` / `9` / `16`** 快切鍵搭配**向量圖示分割下拉選單**，支援 `1`、`2×2 (4)`、`1+5`、`1+7 (8)`、`3×3 (9)`、`2+8`、`1+9`、`1+12`、`4+9`、`4×4 (16)`、`6+12`、`1+21`、`4+20 (左上／右上)`、`5×5 (25)`、`3+24`、`6×6 (36 格)`（雙擊任一格即自動放大單畫面主碼流），並為各站點獨立記憶上次分割模式與視窗最大化／全螢幕狀態。
- **60fps 動態即時預覽拖曳 ＋ 變更偵測手動儲存**：側欄站點／整合視牆支援浮空卡片＋平滑讓位排序；監控視牆支援即時播放縮圖拖曳互換（按 `Esc` 取消），調整後動態浮現儲存鈕（基本站點記憶畫面順序、混入他站自動另存多點整合視牆）。
- **跨品牌 9 大協定 ＋ 5 協定區網雷達掃描 ＋ 防鎖帳保護**：一鍵同步掃描區網內 **ONVIF (`3702`) / 海康 SADP (`37020`) / 大華 DHIP (`37810`) / 雄邁 DVRIP (`34569`) / SSDP UPnP (`1900`)** 設備；內建 15 大全球與台灣品牌 RTSP 範本，並支援 **海康 `8000` (`HCNetSDK.dll`)**、**大華 `37777` (`dhnetsdk.dll`/`netsdk.dll`)** 外掛直連與 **雄邁 `34567` 純 C# 免 DLL 即時＋回放**；密碼錯誤或帳號鎖定 (`153`) 時自動停止重試避免主機鎖帳。
- **跨電腦站點備份與一鍵匯入**：於 `⚙ 設定` 支援匯出／合併匯入 `.json` 備份檔，以及自動掃描本機原廠與 OEM 版 `iWatchDVR.xml`。
- **智慧主／子碼流無縫切換**：多畫面自動拉取子碼流；雙擊任一畫面聚焦放大時自動無縫切換為主碼流（`hq=1`）。
- **遠端錄影回放與完整傳輸控制**：支援日期與獨立可滾動「時／分／秒」下拉選擇、**⏸ 暫停定格（`Space`）／▶ 繼續**、**⏪ 倒帶（`-2x / -4x / -8x`）**、**⏩ 快進（`2x / 4x / 8x`）** 及 **⏮ `-10s` / ⏭ `+10s`** 微調。
- **GPU 硬體解碼（D3D11VA）＋ 語音降噪**：支援 H.264 / H.265 硬解、語音帶通與自適應底噪抑制 DSP，同步套用於即時監聽與含聲 MP4 錄影。
- **AI 人／車／台灣車牌辨識（Apache-2.0 模型＋DirectML GPU 加速）**：
  - 動態預濾器跳過靜止畫面省算力；採用 `YOLOX-S` 偵測人員與各式車輛，串接 `PP-OCRv3` 與台灣全格式（含新式 7 碼 `ABC-1234` 與舊式混合 6 碼 `7D-4529` 等）車牌校正器即時辨識。
  - 即時畫面疊加色彩偵測框（人員翠綠／車輛亮藍／車牌金黃）。
- **單畫面 8× 數位縮放 ＋ 區域清晰化 ＋ 4 點透視校正鑑識**：
  - 單一畫面支援滑鼠滾輪 `1.0x ～ 8.0x` 數位放大平移；點擊 **`🎯 框選增強`** 自動定格最近最清晰幀，拖曳框選後即時進行雙三次超取樣、去反光 Gamma、降噪銳化與 **1/2/3/4 四角透視拉正（3×3 Homography）**，並依辨識度由高到低列出車牌號碼可能性排行與人臉特寫。
- **10 秒預錄 AI 自動事件錄影**：每路通道背景維持 10 秒零 CPU 壓縮封包環形緩衝，偵測目標時自動從事件發生前 5～10 秒開始錄成含降噪 AAC 聲音的 MP4，並自動與 SQLite 事件索引關聯。
- **🔍 智慧搜尋中心 ＋ 遠端錄影 AI 掃描 ＋ 相似去重**：支援查詢既有事件或主動對 DVR 歷史錄影執行跳躍式 AI 掃描，內建相似車牌自動合併去重、雙擊事件自動隱藏視窗並一鍵跳轉遠端回放前 5 秒、及匯出 UTF-8 BOM CSV 報表。

---

## 解決方案架構

| 專案 | 職責說明 |
| --- | --- |
| `src/OmniWatch.Core` | 端點模型（`DvrEndpoint`）、視牆設定（`OmniWatchConfig`）、串流抽象介面（`IDvrStreamClient`）、多端點協調器（`MultiDvrStreamCoordinator`） |
| `src/OmniWatch.Tunnel` | 自建 **OmniTunnel 雲端信令 P2P 穿透引擎**：純 C# RFC 5389 STUN、AES-256-GCM 端對端加密、UDP 打洞、可靠滑動視窗多路複用（Reliable UDP Mux）、E2EE DO 備援與連線池 |
| `src/OmniWatch.Agent` | 跨平台輕量現場穿透代理程式（Windows / Linux / ARM64 / Docker），無固定 IP／4G 案場一條通道帶出全區網監視器 |
| `relay/cloudflare-worker` | Cloudflare Workers ＋ Durable Objects WebSocket Hibernation 信令伺服器（待機近零計費、防偽雜湊驗證與 E2EE 備援） |
| `src/OmniWatch.Protocols` | 多品牌協定層與 5 協定區網雷達探索（ONVIF 3702 / 海康 SADP 37020 / 大華 DHIP 37810 / 雄邁 34569 / SSDP UPnP）：支援 iCatch / 小可取 HTTP CGI（含回放）、ONVIF Profile S/G（主子碼流與遠端回放，相容晶睿/昇銳/馥鴻/廣佑/環名）、海康威視（RTSP ＋ 8000 埠 HCNetSDK Drop-In，含回放）、大華（RTSP ＋ 37777 埠 NetSDK Drop-In，含回放）、雄邁 XMeye（純 C# 免 DLL TCP 34567 即時串流＋遠端回放，並支援 RTSP）、宇視 UNV（RTSP 含回放）、HLS/HTTP-FLV、與官方 TUTK P2P 擴充層 |
| `src/OmniWatch.Media` | FFmpeg 8.1 LGPL 動態載入、D3D11VA 硬體解碼、語音降噪 DSP、即時音訊播放、雙軌 MP4 錄影與 10 秒預錄緩衝器 |
| `src/OmniWatch.AI` | ONNX Runtime DirectML 推論（YOLOX-S + PP-OCRv3）、台灣車牌解析與排行、4 點 Homography 影像清晰化、遠端回放掃描、SQLite 事件庫與去重引擎 |
| `src/OmniWatch.App` | Avalonia 11.3 桌面 UI（主視牆、遠端回放列、智慧搜尋視窗、區域清晰化鑑識視窗） |

---

## 快速開發啟動

1. 取得合法商用 **LGPL v2.1** FFmpeg 8.1 Shared DLL：
   ```powershell
   .\scripts\fetch-ffmpeg-lgpl.ps1
   ```
2. 取得合法商用 **Apache-2.0** AI 模型（YOLOX-S + PP-OCRv3）：
   ```powershell
   .\scripts\fetch-ai-models.ps1
   ```
3. 建置並執行：
   ```powershell
   dotnet run --project src/OmniWatch.App
   ```

---

## 📦 一鍵編譯與製作 Windows 安裝程式（Setup.exe）與單檔免安裝版（Portable.exe）

專案內建完整自動化發佈、單檔可攜封裝與安裝精靈腳本（[`scripts/build-and-package.ps1`](./scripts/build-and-package.ps1) + [`installer/OmniWatch.iss`](./installer/OmniWatch.iss)），安裝精靈需免費的 [Inno Setup 6](https://jrsoftware.org/isinfo.php)（`winget install JRSoftware.InnoSetup`）：

```powershell
# 一鍵執行 Release 編譯 + 獨立發行 + 打包 FFmpeg LGPL / AI 模型 + 產出 Windows 安裝檔 (Setup.exe)
.\scripts\build-and-package.ps1 -Version 1.0.0

# 同時產出「Windows 安裝檔 (Setup.exe)」與「單檔免安裝可攜版 (Portable.exe)」
.\scripts\build-and-package.ps1 -Version 1.0.0 -CreatePortableExe

# 僅產出單檔免安裝可攜版 (Portable.exe，免安裝 Inno Setup)
.\scripts\build-and-package.ps1 -Version 1.0.0 -PortableOnly

# 如需同時產出免安裝資料夾壓縮包 ZIP
.\scripts\build-and-package.ps1 -Version 1.0.0 -CreatePortableZip
```

完成後於 `dist/` 目錄產出：
- `dist/OmniWatch-Setup-1.0.0-win-x64.exe`：正式繁體中文／英文 Windows 64 位元安裝精靈（含專屬圖示、授權同意頁、桌面與開始功能表捷徑、完整解除安裝）
- `dist/OmniWatch-Portable-1.0.0-win-x64.exe`：**真正單一顆免安裝可攜執行檔**（內含 .NET 10 + DirectML AI 引擎 + FFmpeg 8.1 LGPL 動態庫 + Apache-2.0 模型；首次啟動自動解壓至 `%LOCALAPPDATA%\OmniWatch\portable-runtime\<hash>\` 並符合 LGPL 動態連結規範，第二次起零解壓秒開）
  - **隨身碟全可攜資料模式**：只要在 `OmniWatch-Portable-1.0.0-win-x64.exe` 同層建立 `Data\` 資料夾（或空白檔 `portable.txt`），設定檔 `config.json`、AI 事件庫 `events.db`、事件縮圖與雲端授權快取皆會直接存於同層 `Data\`，隨插即用不留痕跡！
- `dist/OmniWatch-win-x64/`：完整可執行獨立發佈目錄（若官方已於 `src/OmniWatch.Protocols/Native/win-x64/` 放入 TUTK DLL，會自動一併封裝進安裝程式與可攜執行檔）

---

## 🔌 海康（`8000`）／大華（`37777`）／雄邁（`34567`）整合與部署說明

**所有私有協定整合程式碼（純 C# 解封裝器、64-bit C-ABI 動態載入器、RTSP／原生埠智慧混合路由器、子碼流回退主碼流、密碼錯誤防鎖帳保護與可攜版路徑解析）皆已預先建置完成！**

當現場路由器**只開原廠私有埠、未開放 RTSP `554` 或 ONVIF** 時，無需改動現場路由器，亦無需修改任何程式碼：
- **雄邁 XMeye / iCSee（TCP `34567`）**：**100% 純 C# 免任何外部 DLL**，開箱即可直連即時預覽與遠端時間回放。
- **海康（TCP `8000`）／大華（TCP `37777`）**：基於開源合規原則，公開程式碼與 GitHub Release 發行檔**不含原廠專有 DLL**；只需放入原廠免費下載之 Windows x64 SDK 動態庫即可自動啟用。

### 專案內已預先建置完成的模組

| 模組路徑 | 品牌與職責說明 |
| --- | --- |
| `src/OmniWatch.Protocols/Hikvision/HikvisionPsDemuxer.cs` | 純 C# MPEG-PS 解封裝器（支援 H.264 / H.265 與 G.711 / AAC，**無需 `PlayCtrl.dll`**） |
| `src/OmniWatch.Protocols/Hikvision/HikvisionSdkNative.cs` | 動態載入海康 x64 `HCNetSDK.dll`，啟動前自動呼叫 `NET_DVR_SetSDKInitCfg` 指向 `HCNetSDKCom\` 與 OpenSSL 路徑 |
| `src/OmniWatch.Protocols/Hikvision/HikvisionSdkStreamClient.cs` | 共用單一 `lUserID`、自動區分模擬／數位通道偏移（`byStartDChan=33`）、支援 `RealPlay_V40` 即時預覽與 `PlayBackByTime_V40` 遠端回放 |
| `src/OmniWatch.Protocols/Dahua/DahuaDhavDemuxer.cs` | 純 C# 大華 `DHAV` 封裝解封器（支援 H.264 / H.265 與 G.711A/U / AAC / LPCM，**無需 `dhplay.dll`**） |
| `src/OmniWatch.Protocols/Dahua/DahuaSdkNative.cs` | 64-bit `IntPtr` (`LLONG`) 安全繫結，自動同時辨識 `dhnetsdk.dll`（NetSDK）與 `netsdk.dll`（DPSDK） |
| `src/OmniWatch.Protocols/Dahua/DahuaSdkStreamClient.cs` | 共用單一 `lLoginID`，支援主／子碼流即時預覽（`CLIENT_RealPlayEx`）與依起訖時間遠端回放（`CLIENT_PlayBackByTimeEx`） |
| `src/OmniWatch.Protocols/Vendors/XMeyeDvripPlaybackClient.cs` | **免 DLL 純 C#** 雄邁 Sofia DVRIP（TCP `34567`）用戶端：內建 8 碼 MD5 登入、即時串流（`OPMonitor`）與遠端時間回放（`OPPlayBack`） |
| `MainWindowViewModel.cs`（`HikvisionHybrid` / `DahuaHybrid` / `XMeyeHybrid`） | 智慧混合路由：設定原生埠且 SDK 就緒時優先走原廠原生協定，未裝 SDK 時自動探測 RTSP 並提示設定指南；登入失敗（密碼錯誤／鎖帳）立刻停試防鎖帳 |

---

### 各品牌啟用與部署步驟（免改程式碼）

#### ① 海康威視 Hikvision / 螢石（TCP `8000`）
1. 從海康開放平台下載免費官方 **Device Network SDK (Windows x64)**（例如 `EN-HCNetSDKV6.1.x_win64`）。
2. 從解壓後的 `lib\` 複製以下執行期 DLL（`ClientDemoEn.exe`、`*.lib`、`ClientDemoDll\`、`LocalXml.zip` 皆不需複製）：
```text
hikvision/
├── HCNetSDK.dll              # 必要：海康網路 SDK 核心 (x64)
├── HCCore.dll                # 必要：海康核心元件 (x64)
├── hpr.dll / hlog.dll / zlib1.dll / NPQos.dll ...（lib\ 根目錄其餘 *.dll）
├── libcrypto-1_1-x64.dll     # 必要：OpenSSL 1.1 (x64)
├── libssl-1_1-x64.dll        # 必要：OpenSSL 1.1 (x64)
└── HCNetSDKCom/              # 必要子資料夾（僅複製 *.dll，不含 *.lib）
    ├── HCPreview.dll         # 即時預覽元件
    ├── HCPlayBack.dll        # 遠端回放元件
    ├── HCCoreDevCfg.dll / AnalyzeData.dll / StreamTransClient.dll ...
```
3. 於 OmniWatch 新增端點：協定選 **Hikvision 海康威視**、Port 填 **`8000`**（或現場轉發的原生服務埠）、填寫正確帳號密碼與通道數即可（陸版／國際版皆通用）。

#### ② 大華 Dahua / IMOU（TCP `37777`）
1. 從大華官網／開發者平台下載免費官方 **Device Network SDK (Windows x64)**（例如 `General_NetSDK_ChnEng_CSharp_Win64_...` 的 `libs\`，或 `General_DPSDK_..._Win64` 的 `dll\`）。
2. 將該目錄根層的 `*.dll`（純 NetSDK 約 16 個精簡 DLL）複製進 `dahua/`：
```text
dahua/
├── dhnetsdk.dll              # 必要：大華 NetSDK 核心 (x64)；若取自 DPSDK 則為 netsdk.dll（免改名自動辨識）
├── dhconfigsdk.dll           # 相依元件（DPSDK 為 configsdk.dll）
├── avnetsdk.dll              # 音視訊網路核心
├── Infra.dll / StreamConvertor.dll / libeay32.dll / ssleay32.dll ...（同層其餘 *.dll）
```
3. 於 OmniWatch 新增端點：協定選 **Dahua 大華 / IMOU**、Port 填 **`37777`**（即使同時填了 RTSP `554`，只要已安裝 SDK 就會優先直連 `37777`，不需清空 `554`）。

#### ③ 雄邁 XMeye / iCSee / 眾多白牌陸機（TCP `34567`）
- **完全免放任何 DLL！**
- 於 OmniWatch 新增端點：協定選 **XMeye 雄邁 / iCSee**、Port 填 **`34567`**（若現場無開 RTSP `554` 請將「RTSP 埠」留空，或即使填了 `554` 連不通也會自動切回純 C# `34567`），即可直接看即時畫面與遠端錄影回放。

---

### SDK 動態庫自動偵測順序（安裝版與單檔可攜版皆適用）

啟動連線時依序搜尋以下路徑（**推薦放 `%APPDATA%\OmniWatch\`，未來升級新版 OmniWatch 免重放**）：
1. 自訂環境變數：`OMNIWATCH_HIKSDK_DIR` ／ `OMNIWATCH_DAHUASDK_DIR`
2. 執行檔同層目錄：`OmniWatch.exe` 旁的 `hikvision\` ／ `dahua\`（適用於安裝版與單檔 `Portable.exe`）
3. 隨身碟可攜資料目錄：`Data\hikvision\` ／ `Data\dahua\`（當啟用 `Data\` 或 `portable.txt` 模式時）
4. 使用者共用設定目錄：`%APPDATA%\OmniWatch\hikvision\` ／ `%APPDATA%\OmniWatch\dahua\`
5. 開發建置自動複製目錄：`src/OmniWatch.Protocols/Native/hikvision-win-x64/` ／ `dahua-win-x64/`（已列入 `.gitignore` 防誤推）

#### 企業內部自建打包（可選內含原廠 SDK）
預設公開發行腳本為維持開源合規，會自動排除 `hikvision\` 與 `dahua\` 專有 DLL；若為企業內部自用打包，將兩包 DLL 放入上述 `src/OmniWatch.Protocols/Native/` 後加上 `-IncludeVendorSdks` 即可一併封裝：
```powershell
.\scripts\build-and-package.ps1 -Version 1.0.0 -CreatePortableExe -IncludeVendorSdks
```

### 部署與排錯檢查表
- [ ] **必須為 Windows 64-bit (`x64`) DLL**：32 位元 (`x86` / `Win32`) DLL 無法載入至 64 位元 .NET 10 行程
- [ ] **海康 `HCNetSDKCom\` 不可遺漏**：少了 `HCPreview.dll`／`HCPlayBack.dll` 會導致登入成功但無法出畫面
- [ ] **密碼錯誤防鎖帳保護**：海康回報 `1`（帳密錯）／`153`（帳號遭主機鎖定）、大華回報 `1`/`7`、雄邁回報 `203`/`205` 時，OmniWatch 會立即停止自動重試並顯示明確提示（若先前已遭鎖定，更正密碼後請等待 NVR 30 分鐘自動解鎖或重開主機）

---

### 🔑 海康／大華／雄邁 序列號（雲端 P2P）整合與部署說明（交付官方／合作夥伴用）

與 `TUTK Kalay P2P` 相同，**海康、大華、雄邁之「純序列號免開埠 P2P 連線」皆屬於原廠封閉雲端授權體系**，公開免費版 SDK 不附帶雲端中繼伺服器金鑰或商用 P2P 標頭檔。若官方或商業合作團隊已取得對應原廠授權，可依下表規格直接於既有架構擴充啟用（底層解封裝與 GPU 硬解管線皆 100% 複用）：

| 品牌 | 序列號格式 | 原廠序列號連線架構 | 需向原廠申請之授權／檔案 | OmniWatch 程式碼擴充接點 |
| --- | :---: | --- | --- | --- |
| **海康威視 Hikvision** | 9 碼英數 | **✅ 程式已預建完成**：螢石雲／Hik-Connect OpenAPI（`NET_DVR_CreateOpenEzvizUser`）；亦支援企業自架 ISUP 5.0 | 螢石開放平台（陸版 `open.ys7.com`）或 Hik-Connect OpenAPI 之開發者 `AccessToken`（選填 `AppID` 與雲端伺服器）＋ 免費官方 x64 `HCNetSDK.dll` | **免改程式碼**：已內建 `HikvisionSdkNative.CreateOpenEzvizUser`、`EndpointDialog` 雲端欄位與 9 碼序列號自動分流（亦支援環境變數 `OMNIWATCH_EZVIZ_ACCESS_TOKEN`） |
| **大華 Dahua / IMOU** | 15 碼英數<br>（如 `8H05232RAJ08C2A`） | **方式 1**：大華 P2P 代理轉發（`P2PDll.dll` → `127.0.0.1:<port>` ＋ `EM_LOGIN_SPEC_CAP_P2P = 19`）<br>**方式 2**：NetSDK 主動註冊（`AutoRegister`） | 向大華技術支援簽約取得商用 **P2P SDK**（含 `P2PDll.dll` / `proxyclientc.h` 標頭檔與雲端中繼 `svrAddress` / `svrPort` / `svrKey`）；主動註冊則直接內建於純 NetSDK | 參照 `TutkTunnelSessionPool.cs` 封裝 `P2PDll` 本機轉發埠，並於 `DahuaSdkNative.cs` 登入模式傳入 `EM_LOGIN_SPEC_CAP_P2P (19)`，其餘串流與回放 100% 複用 `DahuaSdkStreamClient` 與 `DahuaDhavDemuxer` |
| **雄邁 XMeye / iCSee** | 16 碼英數 | 雄邁開放平台雲端 P2P（`NetSdk` 雲登入） | 向雄邁開放平台申請商用 `UUID`、`AppKey`、`AppSecret`、`MoveCard` 與 Windows x64 雲端 SDK DLL | 取得雲端轉發 Session 後可串接既有 `XMeyeDvripPlaybackClient.cs` 媒體解析器 |

#### 交付前安全與合規原則（比照 TUTK 規範）
1. **禁止明文交付雲端密鑰**：海康 `AppSecret`／大華 `svrKey`／雄邁 `AppSecret` 應比照 TUTK 透過 **雲端授權 API（[`docs/CLOUD_LICENSE_API.md`](./docs/CLOUD_LICENSE_API.md)）** 動態加密下發，或於編譯期以 `GenerateEmbeddedSecretsTask` 加密內嵌，嚴禁於安裝目錄留存明文金鑰檔。
2. **跨品牌免雲端授權替代方案（立即可用）**：
   - **OmniWatch 原生內建 OmniTunnel（推薦・觀看端零安裝）**：使用本專案附帶的 Cloudflare Workers + DO 休眠信令伺服器（`relay/cloudflare-worker`）搭配現場輕量 `OmniWatch.Agent`，優先進行 **UDP 打洞點對點直連（0 DO 流量費）**，嚴格 4G NAT 自動備援 E2EE 中繼，全 9 大品牌免開埠直接進 OmniWatch！完整部署見 **[`docs/OMNITUNNEL_P2P_GUIDE.md`](./docs/OMNITUNNEL_P2P_GUIDE.md)**。
   - 亦可於現場路由器／閘道器建立 **Tailscale / NetBird / WireGuard / FRP** 內網通道帶回 `8000` / `37777` / `34567` / `80`。

---

## 官方 TUTK Kalay P2P SDK 整合與部署說明（交付官方用）

**所有前置程式碼（C-ABI 動態載入器、多來源授權金鑰注入、Reference-Counted Tunnel 連線池、UI 協定選單、20 碼 UID 自動分流及資源釋放）皆已預先整合完成！**

本交付版本基於商用授權合規原則，**不含任何私有 DLL 與授權金鑰**。官方技術團隊取得專案後，**無需修改任何程式碼，只需放入官方 DLL 與 License Key 即可直接編譯發行**：

### 專案內已預先建置完成的模組

| 模組路徑 | 功能說明 |
| --- | --- |
| `src/OmniWatch.Protocols/Native/win-x64/` | 官方 TUTK Windows x64 DLL 放置目錄（`.csproj` 已設自動複製至建置與發行目錄；`.gitignore` 已排除 `.dll` / `.lic` 防外洩） |
| `src/OmniWatch.Protocols/Tutk/TutkNativeLibrary.cs` | 動態載入 `IOTCAPIs.dll`、`P2PTunnelAPIs.dll`、選配 `TUTKGlobalAPIs.dll`；自動執行 `TUTK_SDK_Set_License_Key` 與 `P2PTunnelAgentInitialize` |
| `src/OmniWatch.Protocols/Tutk/TutkTunnelSessionPool.cs` | 執行緒安全 P2P Tunnel 連線池（同台 DVR 之主碼流／子碼流／AI 遠端掃描共用同一條打洞通道與本機轉發埠，關閉時自動釋放） |
| `src/OmniWatch.Protocols/Tutk/TutkP2pTunnelStreamClient.cs` | 實作 `IDvrStreamClient`，將 20 碼 UID 映射至 `127.0.0.1:<localPort>` 並無縫複用 `ICatchHttpStreamClient` 全部功能 |
| `EndpointDialog` / `ICatchHttpStreamClient` | 新增「`TUTK Kalay P2P (20 碼裝置 UID)`」協定選項；由舊版 `iWatchDVR.xml` 匯入之 20 碼序號站點亦會自動分流至 P2P Tunnel |

---

### 官方啟用只需 3 步驟（免改程式碼）

#### 步驟 1：放入官方授權之 Windows x64 TUTK DLL
將官方授權版動態庫複製到 `src/OmniWatch.Protocols/Native/win-x64/`：
```text
src/OmniWatch.Protocols/Native/win-x64/
├── IOTCAPIs.dll          # 必要：TUTK IOTC 核心 (x64)
├── P2PTunnelAPIs.dll     # 必要：TUTK P2P Tunnel 核心 (x64)
└── TUTKGlobalAPIs.dll    # 選配：Kalay 3.x+ 如 SDK 獨立提供 License API 時一併放入
```

#### 步驟 2：選擇官方授權金鑰下發方式（皆免交付明文 `.lic` 給終端用戶！）

OmniWatch 支援兩種高安全官方授權模式，**發行包內皆完全不附帶明文 `tutk.lic`**：

##### 方式 A（最高安全・推薦）：☁️ 雲端 API 動態加密下發（支援停權／綁機／到期／金鑰輪換）
- 終端安裝檔**完全不含任何 TUTK License Key**；App 啟動或於 **`🔑 授權`** 視窗輸入授權啟用碼後，透過 **HMAC-SHA256 請求簽章 ＋ AES-256-GCM 端對端加密** 向官方伺服器動態取得金鑰（僅存記憶體 + Windows DPAPI 短期離線快取，停權即時失效）。
- 完整 API 契約、密碼學規格與 **ASP.NET Core / Node.js / Python** 伺服器實作範例，請參閱 **[`docs/CLOUD_LICENSE_API.md`](./docs/CLOUD_LICENSE_API.md)**。
- 打包指令（將官方 API 位址與加密驗證密鑰編譯期加密內嵌進 DLL）：
  ```powershell
  .\scripts\build-and-package.ps1 -Version 1.0.0 `
    -LicenseApiUrl "https://license.yourcompany.com/api/v1/license/provision" `
    -LicenseApiSecret "<至少 32 字元隨機驗證密鑰>"
  ```

##### 方式 B（離線靜態版）：🔒 編譯期加密內嵌靜態 TUTK License Key
- 每次編譯自動以隨機 32-byte Salt + SHA-256 密鑰流將金鑰加密編入 `OmniWatch.Protocols.dll`（二進位檔無明文金鑰、不產生 `.lic`）：
  ```powershell
  .\scripts\build-and-package.ps1 -Version 1.0.0 -TutkLicenseKey "<官方 TUTK License Key>"
  ```
- 亦支援 CI/CD 環境變數 `OMNIWATCH_TUTK_LICENSE_KEY` 或 MSBuild 參數 `-p:TutkLicenseKey="..."`。

> 💡 **OEM 韌體客製化備註**：預設連線驗證封包為標準 128-byte `sAuthData`（64B `username` + 64B `password`）；若貴司特定 DVR 韌體採用不同驗證結構長度，只需微調 `TutkNativeLibrary.BuildAuthPayload(...)` 即可。

#### 步驟 3：交付前發行目錄檢查表（`dist/OmniWatch-win-x64/`）
- [ ] `OmniWatch.exe`（已內嵌專屬圖示，建議完成企業 Authenticode 程式碼簽章）
- [ ] `IOTCAPIs.dll`、`P2PTunnelAPIs.dll`（及選配 `TUTKGlobalAPIs.dll`）
- [ ] **確認目錄中不含任何 `*.lic` 明文金鑰檔**（金鑰已加密內嵌於 `OmniWatch.Protocols.dll`）
- [ ] `ffmpeg/avcodec-62.dll`、`avformat-62.dll`、`avutil-60.dll`、`swscale-9.dll`、`swresample-6.dll`（確認為 **LGPL** build）
- [ ] `models/yolox_s.onnx`、`plate_yolox_tiny_640.onnx`、`en_ppocr_v3_det.onnx`、`en_ppocr_v4_rec.onnx`、`en_dict.txt`（Apache-2.0）
- [ ] `onnxruntime.dll`（ONNX Runtime DirectML GPU 加速庫）
- [ ] `THIRD_PARTY_NOTICES.md`（請官方於正式發佈前補列 TUTK Kalay SDK 商業授權聲明）
- [ ] 現場網路允許客戶端對外 **UDP 出站連線**（供 P2P 打洞；備援 TCP 443/80 Relay）

---

## 本機資料與檔案儲存路徑

| 用途 | 預設儲存路徑 |
| --- | --- |
| 系統設定與站點清單 | `%APPDATA%\OmniWatch\config.json` |
| 海康 / 大華外掛 x64 SDK 目錄（選用） | `%APPDATA%\OmniWatch\hikvision\`・`%APPDATA%\OmniWatch\dahua\` |
| AI 事件與車牌 SQLite 索引庫 | `%APPDATA%\OmniWatch\events.db` |
| 手動截圖（PNG） | `文件\OmniWatch\Snapshots\` |
| 區域清晰化高清存圖 | `文件\OmniWatch\Snapshots\Enhanced\` |
| 手動含聲 MP4 錄影 | `文件\OmniWatch\Records\` |
| AI 10 秒預錄自動事件 MP4 | `文件\OmniWatch\Records\AI_Events\yyyyMMdd\` |
| AI 事件縮圖（PNG） | `文件\OmniWatch\EventThumbs\yyyyMMdd\` |
| 智慧搜尋匯出 CSV 報表 | `文件\OmniWatch\Reports\` |

---

## 授權條款（雙軌授權 Dual License）

本專案採用 **非商業免費使用 ＋ 商業販售付費授權** 雙軌模式，完整條款請詳閱 [`LICENSE`](./LICENSE)：

| 使用情境 | 是否免費 | 說明 |
| --- | :---: | --- |
| 個人自用、家庭監控、學術研究、技術學習與內部評估 | **✅ 免費** | 須保留著作權聲明、`LICENSE` 與 `THIRD_PARTY_NOTICES.md` |
| 商業販售、隨 DVR/NVR 硬體搭售、OEM 貼牌、收費專案交付或付費監控服務 | **💳 須付費授權** | 請聯繫著作權人取得正式商業授權書（Commercial License） |

- **商業授權洽詢**：`netkids`（`netkids@yahoo.com.tw`）
- **第三方開源合規**：本專案所有內建相依套件與 AI 模型均採商業友善授權（MIT / Apache-2.0 / LGPL 動態連結），詳見 [`THIRD_PARTY_NOTICES.md`](./THIRD_PARTY_NOTICES.md)。整合官方 TUTK Kalay SDK 時，請確保已取得物聯智慧（ThroughTek）正式商業授權並遵守其 SDK 散佈條款。
