# OmniWatch 官方雲端授權下發 API 規範手冊（Cloud License Provisioning API v1）

本手冊供官方／授權發行團隊建置 **OmniWatch 雲端授權伺服器** 使用。透過本機制，終端安裝包內**完全不含任何 TUTK License Key 或海康螢石雲 AccessToken 明文／靜態 `.lic` 檔**；所有授權判斷（到期日、綁定機台數、停權撤銷、功能開關）與多品牌雲端 P2P 憑證（**TUTK Kalay License Key** 及選配 **海康螢石雲／Hik-Connect OpenAPI `AccessToken`**）皆由官方伺服器透過 **雙向加密通道（HMAC-SHA256 防偽簽章 ＋ AES-256-GCM 端對端加密）** 即時管控與自動續約換證。

---

## 1. 整體架構與通訊流程

```mermaid
sequenceDiagram
    participant App as OmniWatch 用戶端
    participant API as 官方雲端授權 API (HTTPS)
    participant DB as 授權與機台資料庫

    App->>App: 產生本機機器碼 (machineId)<br/>產生 timestamp + 16B 隨機 nonce
    App->>App: 計算 HMAC-SHA256 請求簽章
    App->>API: POST /api/v1/license/provision<br/>(Headers: Timestamp, Nonce, Signature + JSON Body)
    API->>API: 1. 驗證時間差 (<= 300s) 與 Nonce 防重放<br/>2. 驗證 HMAC-SHA256 簽章
    API->>DB: 3. 驗證 activationCode / machineId / 效期 / 停權狀態
    alt 授權有效
        API->>API: 4. 派生單次會話金鑰 SHA-256("OmniWatch.License.Key.v1|" + Secret + "|" + Nonce)<br/>5. 使用 AES-256-GCM (AAD = machineId:nonce) 加密授權內容與 TUTK Key
        API-->>App: HTTP 200 { ok: true, iv, tag, ciphertext }
        App->>App: 6. AES-256-GCM 解密並驗證 AAD 完整性<br/>7. 注入 TUTK Key 至記憶體 & DPAPI 短期離線快取
    else 授權無效 / 過期 / 遭撤銷
        API-->>App: HTTP 401 / 403 / 409 { ok: false, code, message }
        App->>App: 立即抹除記憶體金鑰、清除離線快取並中斷 P2P 連線
    end
```

### 核心安全保證
1. **零靜態金鑰交付**：安裝檔內沒有 `tutk.lic`，也不必內嵌 TUTK License Key；官方隨時可在後端撤銷特定客戶或輪換 TUTK 金鑰。
2. **防抓包竊密（抗 HTTPS MITM）**：即使本機遭安裝抓包代理（Fiddler / Charles），回應內文仍受 **AES-256-GCM 單次會話密鑰** 加密，抓包僅見密文。
3. **防重放與防偽造**：每次請求附帶 `timestamp`（±300 秒窗口）＋ 128-bit 隨機 `nonce` ＋ `HMAC-SHA256` 全文簽章，且回應密文的 **AAD（Additional Authenticated Data）** 強制綁定 `{machineId}:{nonce}`，封包無法移花接木到別台電腦。
4. **即時停權控制**：當官方伺服器回傳 `HTTP 401 / 403 / 409`，App 會**立即清除本機 DPAPI 離線快取、抹除記憶體中的 TUTK Key 並強制中斷進行中的 P2P Tunnel**。

---

## 2. API 端點規格

### 端點
- **Method & Path**：`POST /api/v1/license/provision`（網址路徑可自訂，編譯時透過 `-LicenseApiUrl` 注入完整 URL）
- **Content-Type**：`application/json; charset=utf-8`
- **傳輸層**：正式環境務必使用 **HTTPS (TLS 1.2 / 1.3)**

### 請求 HTTP Headers（必填）

| Header 名稱 | 型別 | 說明 |
| --- | --- | --- |
| `X-OmniWatch-Timestamp` | `long` (字串) | UTC Unix 時間戳（秒），伺服器應檢查 `|serverNow - timestamp| <= 300` |
| `X-OmniWatch-Nonce` | `string` | 32 字元小寫 Hex（16-byte 隨機數），建議於 Redis 記錄 10 分鐘防重放 |
| `X-OmniWatch-Signature` | `string` | Base64 編碼之 `HMAC-SHA256` 請求簽章 |

### 請求 JSON Body（`rawJsonBody`）

```json
{
  "appId": "OmniWatch",
  "appVersion": "1.0.0",
  "machineId": "A1B2-C3D4-E5F6-7890-1234-5678",
  "machineName": "GUARD-PC-01",
  "activationCode": "OW-2026-ABCD-1234",
  "timestamp": 1775275200,
  "nonce": "9f8e7d6c5b4a3210fedcba9876543210"
}
```

---

## 3. 密碼學規範（逐位元組精確定義）

以下所有字串皆採 **UTF-8** 編碼（無 BOM）。雙方共享一組高熵值密鑰 `apiSecret`（建議 32～64 字元隨機字串，編譯時透過 `-LicenseApiSecret` 加密內嵌進 App）。

### 3.1 請求端簽章計算（HMAC-SHA256）
```text
signingInput = "{timestamp}.{nonce}.{rawJsonBody}"
signature    = Base64( HMAC_SHA256( key = UTF8(apiSecret), data = UTF8(signingInput) ) )
```
> 伺服器端請務必直接讀取 **原始 HTTP Request Body 字串**（不可反序列化重排 JSON 欄位後再驗證），並使用常數時間比對（Constant-Time Compare）驗證 `X-OmniWatch-Signature`。

### 3.2 回應端會話金鑰派生（SHA-256）
每次請求使用當次 `nonce` 派生獨立的 32-byte AES-256 金鑰：
```text
sessionKey = SHA256( UTF8("OmniWatch.License.Key.v1|" + apiSecret + "|" + nonce) )
```

### 3.3 回應端加密（AES-256-GCM）
- **演算法**：`AES-256-GCM`
- **Key**：3.2 派生之 `sessionKey`（32 bytes）
- **IV (Nonce)**：每次回應隨機產生 **12 bytes**
- **Tag Length**：**16 bytes**（128-bit）
- **AAD（附加認證資料）**：`UTF8("{machineId}:{nonce}")`（使用請求中的 `machineId` 與 `nonce`）
- **Plaintext**：授權內容 JSON（詳見第 4 節）之 UTF-8 位元組

---

## 4. 回應格式契約

### 4.1 授權成功（`HTTP 200 OK`）

外層回應 JSON：
```json
{
  "ok": true,
  "code": "OK",
  "message": "授權驗證成功",
  "iv": "<Base64 12-byte IV>",
  "tag": "<Base64 16-byte GCM Tag>",
  "ciphertext": "<Base64 AES-256-GCM 密文>"
}
```

`ciphertext` 解密後之明文 JSON（`CloudLicensePayload`）：
```json
{
  "licenseId": "LIC-2026-000188",
  "plan": "Enterprise Pro",
  "customer": "範例科技股份有限公司",
  "machineId": "A1B2-C3D4-E5F6-7890-1234-5678",
  "tutkLicenseKey": "官方TUTK_Kalay_License_Key_放置於此",
  "ezvizAccessToken": "選填_海康螢石雲或HikConnect_OAuth_AccessToken",
  "ezvizServerAddress": "open.ys7.com",
  "ezvizAppId": "選填_開發者AppID",
  "allowP2p": true,
  "allowAi": true,
  "maxChannels": 36,
  "issuedAtUnix": 1775275200,
  "expiresAtUnix": 1806811200,
  "offlineGraceHours": 24,
  "refreshAfterSec": 21600
}
```

| 欄位 | 型別 | 說明 |
| --- | --- | --- |
| `licenseId` | `string` | 官方授權編號（顯示於 App 授權視窗） |
| `plan` | `string` | 授權方案名稱（如 `Standard` / `Enterprise Pro` / `OEM Bundle`） |
| `customer` | `string?` | 授權客戶名稱（選填） |
| `machineId` | `string` | 綁定之目標機器碼（App 解密後會比對與本機一致才套用） |
| `tutkLicenseKey` | `string?` | 官方 TUTK Kalay License Key（僅於記憶體中動態注入，**絕不落地明文**） |
| `ezvizAccessToken` | `string?` | **選填**（向下相容 v1）：海康螢石雲／Hik-Connect OpenAPI `AccessToken`。建議於伺服器端以 `AppKey`/`AppSecret` 換發並隨 `refreshAfterSec`（預設 6 小時）自動輪換，終端完全免手動更新（停權 `401/403` 時同步抹除） |
| `ezvizServerAddress` | `string?` | **選填**：海康雲端節點位址（留空預設 `open.ys7.com`；國際版可填 `api.hik-connect.com`） |
| `ezvizAppId` | `string?` | **選填**：海康螢石雲／Hik-Connect 開發者 `AppID` / `AppKey` |
| `allowP2p` | `bool` | 是否允許啟用雲端 P2P 連線（TUTK 與海康序列號皆受控；設為 `false` 時會清除記憶體金鑰並中斷 P2P） |
| `allowAi` | `bool` | 是否允許 AI 功能（保留供進階商業版權限控管） |
| `maxChannels` | `int` | 授權最大通道數 |
| `issuedAtUnix` | `long` | 本次核發時間（UTC Unix 秒） |
| `expiresAtUnix` | `long` | 授權到期時間（UTC Unix 秒；`0` 代表永久授權） |
| `offlineGraceHours` | `int` | 斷網離線寬限時數（`0` 代表嚴格強制連網不快取；預設 `24` 小時，以 Windows DPAPI 綁定本機使用者加密暫存） |
| `refreshAfterSec` | `int` | 背景定期自動換證續約週期（秒，預設 `21600` = 6 小時，範圍 300～86400） |

### 4.2 授權失敗／撤銷回應（觸發即時停權）

| HTTP Status | `code` 建議值 | App 端行為 |
| --- | --- | --- |
| `401 Unauthorized` | `INVALID_SIGNATURE` / `TIMESTAMP_EXPIRED` | **立即撤銷**本機快取與記憶體金鑰 |
| `403 Forbidden` | `LICENSE_REVOKED` / `LICENSE_EXPIRED` / `INVALID_CODE` | **立即撤銷**本機快取、抹除 TUTK Key 並強制中斷 P2P Tunnel |
| `409 Conflict` | `MAX_MACHINES_EXCEEDED` | **立即撤銷**並提示已達授權機台數上限 |
| `500 / 502 / 503` 或網路逾時 | `SERVER_BUSY` / `NETWORK_ERROR` | 若本機有尚未逾時之 DPAPI 離線寬限快取，允許寬限期內繼續運作 |

失敗回應 JSON 範例：
```json
{
  "ok": false,
  "code": "LICENSE_REVOKED",
  "message": "此授權啟用碼已遭停用或到期，請聯繫客服續約。"
}
```

---

## 5. 官方伺服器參考實作範例

以下提供 **ASP.NET Core (.NET 10)**、**Node.js (Express)** 與 **Python (FastAPI)** 三套完整對接範例，可直接部署測試。

### 5.1 ASP.NET Core (.NET 10 Minimal API)

```csharp
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

string apiSecret = Environment.GetEnvironmentVariable("OMNIWATCH_LICENSE_API_SECRET")
    ?? throw new InvalidOperationException("Missing OMNIWATCH_LICENSE_API_SECRET");
string officialTutkKey = Environment.GetEnvironmentVariable("OFFICIAL_TUTK_LICENSE_KEY")
    ?? throw new InvalidOperationException("Missing OFFICIAL_TUTK_LICENSE_KEY");

app.MapPost("/api/v1/license/provision", async (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body, Encoding.UTF8);
    var rawBody = await reader.ReadToEndAsync();

    var tsStr = request.Headers["X-OmniWatch-Timestamp"].FirstOrDefault();
    var nonce = request.Headers["X-OmniWatch-Nonce"].FirstOrDefault();
    var sig   = request.Headers["X-OmniWatch-Signature"].FirstOrDefault();

    if (!long.TryParse(tsStr, out var ts) || string.IsNullOrWhiteSpace(nonce) || string.IsNullOrWhiteSpace(sig))
        return Results.Json(new { ok = false, code = "MISSING_HEADERS", message = "缺少安全驗證標頭" }, statusCode: 401);

    // 1. 驗證時間戳誤差 (<= 300 秒) + 建議於 Redis 檢查 nonce 是否重複
    if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > 300)
        return Results.Json(new { ok = false, code = "TIMESTAMP_EXPIRED", message = "請求時間戳過期，請校正電腦時間" }, statusCode: 401);

    // 2. 驗證 HMAC-SHA256 請求簽章
    var expectedMac = HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(apiSecret),
        Encoding.UTF8.GetBytes($"{ts}.{nonce}.{rawBody}"));
    byte[] providedMac;
    try { providedMac = Convert.FromBase64String(sig); }
    catch { return Results.Json(new { ok = false, code = "INVALID_SIGNATURE", message = "簽章格式錯誤" }, statusCode: 401); }

    if (!CryptographicOperations.FixedTimeEquals(expectedMac, providedMac))
        return Results.Json(new { ok = false, code = "INVALID_SIGNATURE", message = "HMAC 簽章驗證失敗" }, statusCode: 401);

    // 3. 解析請求並查詢資料庫授權狀態（此處以範例授權碼示範）
    using var doc = JsonDocument.Parse(rawBody);
    var machineId = doc.RootElement.GetProperty("machineId").GetString() ?? "";
    var code      = doc.RootElement.GetProperty("activationCode").GetString() ?? "";

    if (code != "OW-2026-DEMO-0001")
        return Results.Json(new { ok = false, code = "INVALID_CODE", message = "授權啟用碼無效或已停權" }, statusCode: 403);

    // 4. 組合授權內容並以 AES-256-GCM 加密下發
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var payloadJson = JsonSerializer.Serialize(new
    {
        licenseId = "LIC-2026-000001",
        plan = "Enterprise Pro",
        customer = "官方授權客戶",
        machineId,
        tutkLicenseKey = officialTutkKey,
        // 選配：若需同時動態下發海康 9 碼序列號雲端 Token，取消下方註解並由伺服器定時向 open.ys7.com 換發
        // ezvizAccessToken = currentEzvizToken,
        // ezvizServerAddress = "open.ys7.com",
        // ezvizAppId = officialEzvizAppId,
        allowP2p = true,
        allowAi = true,
        maxChannels = 36,
        issuedAtUnix = now,
        expiresAtUnix = now + 365L * 86400,
        offlineGraceHours = 24,
        refreshAfterSec = 21600
    });

    var sessionKey = SHA256.HashData(Encoding.UTF8.GetBytes($"OmniWatch.License.Key.v1|{apiSecret}|{nonce}"));
    var iv  = RandomNumberGenerator.GetBytes(12);
    var aad = Encoding.UTF8.GetBytes($"{machineId}:{nonce}");
    var plainBytes  = Encoding.UTF8.GetBytes(payloadJson);
    var cipherBytes = new byte[plainBytes.Length];
    var tag = new byte[16];

    using (var aes = new AesGcm(sessionKey, 16))
        aes.Encrypt(iv, plainBytes, cipherBytes, tag, aad);

    return Results.Ok(new
    {
        ok = true,
        code = "OK",
        message = "授權驗證成功",
        iv = Convert.ToBase64String(iv),
        tag = Convert.ToBase64String(tag),
        ciphertext = Convert.ToBase64String(cipherBytes)
    });
});

app.Run();
```

---

### 5.2 Node.js (Express + 原生 `crypto`)

```javascript
import express from "express";
import crypto from "crypto";

const app = express();
const API_SECRET = process.env.OMNIWATCH_LICENSE_API_SECRET;
const OFFICIAL_TUTK_KEY = process.env.OFFICIAL_TUTK_LICENSE_KEY;

// 保留原始 rawBody 供 HMAC-SHA256 精確驗證
app.use(express.text({ type: "application/json", limit: "64kb" }));

app.post("/api/v1/license/provision", (req, res) => {
  const rawBody = typeof req.body === "string" ? req.body : "";
  const ts = Number(req.header("X-OmniWatch-Timestamp"));
  const nonce = req.header("X-OmniWatch-Nonce") || "";
  const sig = req.header("X-OmniWatch-Signature") || "";

  if (!Number.isFinite(ts) || !nonce || !sig) {
    return res.status(401).json({ ok: false, code: "MISSING_HEADERS", message: "缺少安全驗證標頭" });
  }

  const now = Math.floor(Date.now() / 1000);
  if (Math.abs(now - ts) > 300) {
    return res.status(401).json({ ok: false, code: "TIMESTAMP_EXPIRED", message: "請求時間戳過期" });
  }

  const expected = crypto.createHmac("sha256", API_SECRET)
    .update(`${ts}.${nonce}.${rawBody}`, "utf8")
    .digest();
  const provided = Buffer.from(sig, "base64");

  if (expected.length !== provided.length || !crypto.timingSafeEqual(expected, provided)) {
    return res.status(401).json({ ok: false, code: "INVALID_SIGNATURE", message: "HMAC 簽章驗證失敗" });
  }

  const body = JSON.parse(rawBody);
  const { machineId = "", activationCode = "" } = body;

  // TODO: 查詢您的資料庫檢查 activationCode、綁定機台上限與到期日
  if (activationCode !== "OW-2026-DEMO-0001") {
    return res.status(403).json({ ok: false, code: "INVALID_CODE", message: "授權啟用碼無效或已撤銷" });
  }

  const payload = JSON.stringify({
    licenseId: "LIC-2026-000001",
    plan: "Enterprise Pro",
    customer: "官方授權客戶",
    machineId,
    tutkLicenseKey: OFFICIAL_TUTK_KEY,
    // 選配：若需動態下發海康 9 碼序列號雲端 Token（免終端每 7 天重貼）
    // ezvizAccessToken: process.env.CURRENT_EZVIZ_ACCESS_TOKEN,
    // ezvizServerAddress: "open.ys7.com",
    // ezvizAppId: process.env.OFFICIAL_EZVIZ_APP_ID,
    allowP2p: true,
    allowAi: true,
    maxChannels: 36,
    issuedAtUnix: now,
    expiresAtUnix: now + 365 * 86400,
    offlineGraceHours: 24,
    refreshAfterSec: 21600
  });

  const sessionKey = crypto.createHash("sha256")
    .update(`OmniWatch.License.Key.v1|${API_SECRET}|${nonce}`, "utf8")
    .digest();
  const iv = crypto.randomBytes(12);
  const cipher = crypto.createCipheriv("aes-256-gcm", sessionKey, iv);
  cipher.setAAD(Buffer.from(`${machineId}:${nonce}`, "utf8"));

  const ciphertext = Buffer.concat([cipher.update(payload, "utf8"), cipher.final()]);
  const tag = cipher.getAuthTag();

  res.json({
    ok: true,
    code: "OK",
    message: "授權驗證成功",
    iv: iv.toString("base64"),
    tag: tag.toString("base64"),
    ciphertext: ciphertext.toString("base64")
  });
});

app.listen(8443, () => console.log("OmniWatch Cloud License API listening on :8443"));
```

---

### 5.3 Python (FastAPI + `cryptography`)

```python
import base64, hashlib, hmac, json, os, time
from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

app = FastAPI()
API_SECRET = os.environ["OMNIWATCH_LICENSE_API_SECRET"]
OFFICIAL_TUTK_KEY = os.environ["OFFICIAL_TUTK_LICENSE_KEY"]


@app.post("/api/v1/license/provision")
async def provision_license(request: Request):
    raw_body = (await request.body()).decode("utf-8")
    ts_str = request.headers.get("X-OmniWatch-Timestamp", "")
    nonce = request.headers.get("X-OmniWatch-Nonce", "")
    sig = request.headers.get("X-OmniWatch-Signature", "")

    try:
        ts = int(ts_str)
    except ValueError:
        return JSONResponse({"ok": False, "code": "MISSING_HEADERS", "message": "缺少驗證標頭"}, status_code=401)

    now = int(time.time())
    if abs(now - ts) > 300:
        return JSONResponse({"ok": False, "code": "TIMESTAMP_EXPIRED", "message": "請求時間戳過期"}, status_code=401)

    expected_sig = base64.b64encode(
        hmac.new(API_SECRET.encode("utf-8"), f"{ts}.{nonce}.{raw_body}".encode("utf-8"), hashlib.sha256).digest()
    ).decode("ascii")
    if not hmac.compare_digest(expected_sig, sig):
        return JSONResponse({"ok": False, "code": "INVALID_SIGNATURE", "message": "簽章驗證失敗"}, status_code=401)

    data = json.loads(raw_body)
    machine_id = data.get("machineId", "")
    activation_code = data.get("activationCode", "")

    # TODO: 改為查詢正式授權資料庫
    if activation_code != "OW-2026-DEMO-0001":
        return JSONResponse({"ok": False, "code": "INVALID_CODE", "message": "授權啟用碼無效或已撤銷"}, status_code=403)

    payload_bytes = json.dumps({
        "licenseId": "LIC-2026-000001",
        "plan": "Enterprise Pro",
        "customer": "官方授權客戶",
        "machineId": machine_id,
        "tutkLicenseKey": OFFICIAL_TUTK_KEY,
        # 選配：若需動態下發海康 9 碼序列號雲端 Token（免終端每 7 天重貼）
        # "ezvizAccessToken": os.environ.get("CURRENT_EZVIZ_ACCESS_TOKEN"),
        # "ezvizServerAddress": "open.ys7.com",
        # "ezvizAppId": os.environ.get("OFFICIAL_EZVIZ_APP_ID"),
        "allowP2p": True,
        "allowAi": True,
        "maxChannels": 36,
        "issuedAtUnix": now,
        "expiresAtUnix": now + 365 * 86400,
        "offlineGraceHours": 24,
        "refreshAfterSec": 21600,
    }, separators=(",", ":")).encode("utf-8")

    session_key = hashlib.sha256(f"OmniWatch.License.Key.v1|{API_SECRET}|{nonce}".encode("utf-8")).digest()
    iv = os.urandom(12)
    aad = f"{machine_id}:{nonce}".encode("utf-8")
    enc_with_tag = AESGCM(session_key).encrypt(iv, payload_bytes, aad)
    ciphertext, tag = enc_with_tag[:-16], enc_with_tag[-16:]

    return {
        "ok": True,
        "code": "OK",
        "message": "授權驗證成功",
        "iv": base64.b64encode(iv).decode("ascii"),
        "tag": base64.b64encode(tag).decode("ascii"),
        "ciphertext": base64.b64encode(ciphertext).decode("ascii"),
    }
```

---

## 6. 官方發行建置指令（將 API 網址與加密密鑰內嵌進安裝檔）

架設好上方雲端 API 後，官方打包發行時只需放入所需的原廠 DLL（如 TUTK 或搭配 `-IncludeVendorSdks` 納入海康／大華 x64 SDK）並傳入 `-LicenseApiUrl` 與 `-LicenseApiSecret`（**無需**提供 `-TutkLicenseKey` 或明文 Token，完全交由雲端動態核發！）：

```powershell
.\scripts\build-and-package.ps1 `
  -Version 1.0.0 `
  -LicenseApiUrl "https://license.yourcompany.com/api/v1/license/provision" `
  -LicenseApiSecret "<至少 32 字元高強度隨機密鑰>"
```

- 編譯時 MSBuild 會將 `LicenseApiUrl` 與 `LicenseApiSecret` 以隨機 32-byte Salt + SHA-256 密鑰流加密內嵌至 `OmniWatch.Protocols.dll`。
- 終端用戶安裝後開啟右上角 **`🔑 授權`**，輸入官方核發的授權啟用碼並點擊 **`🔄 立即連線驗證`**，App 即自動完成加密通訊並於記憶體啟用官方 TUTK P2P 授權。
