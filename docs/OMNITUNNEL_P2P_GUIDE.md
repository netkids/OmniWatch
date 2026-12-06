# OmniTunnel — Cloudflare Workers + DO 雲端信令 P2P 穿透部署手冊

**OmniTunnel** 是 OmniWatch 原生內建的跨品牌零開埠 P2P 穿透系統，專為 **4G / 5G 行動網路、雙層 NAT、無固定公網 IP 的監視器案場** 設計，無需購買任何原廠雲端 P2P 授權，也不用讓觀看端電腦安裝任何第三方 VPN 軟體。

---

## 架構原理（玩法 B：DO 休眠信令 ＋ UDP 打洞點對點直連 ＋ E2EE 自動備援）

```text
[步驟 1：極輕量信令握手（Cloudflare Durable Objects Hibernation）]
  現場 OmniWatch.Agent ──(待機休眠 ≈ $0)──▶ Cloudflare Workers + DO ◀── OmniWatch 桌面端
  • 驗證 token = SHA-256(siteCode + ":" + siteSecret)（明文密鑰永不上雲）
  • 雙方交換 RFC 5389 STUN 公網位址 + 區網候選位址 + 隨機 Nonce
  • 本地以 HKDF-SHA256 派生單次 AES-256-GCM 端對端加密金鑰

[步驟 2：開始傳輸影音（全品牌 9 大協定透明映射 127.0.0.1:<port>）]
  ├─ 🟢 打洞成功（預設 2.6 秒內，約 70%~80% 網路）：
  │     現場 Agent ═════ AES-256-GCM 可靠多路複用 UDP 點對點直連 ═════▶ OmniWatch
  │     （立刻關閉 DO WebSocket → 0 Cloudflare 流量費、最低延遲！）
  └─ 🟡 嚴格對稱式 NAT / 4G 打洞受阻：
        2.6 秒後自動無縫切換至 E2EE DO WebSocket 二進位中繼（24KB 批次合併，Cloudflare 僅見密文）
```

### 支援品牌
透過 `OmniTunnelStreamClientWrapper` 本機迴路透明映射，**無需改動任何協定客戶端**，一次支援：
- 海康威視（TCP `8000` / RTSP `554`）
- 大華 / IMOU（TCP `37777` / RTSP `554`）
- 雄邁 XMeye / iCSee（純 C# TCP `34567` 免 DLL）
- iCatch / 小可取（HTTP `80` / 自訂埠）
- ONVIF Profile S/G、宇視 UNV、標準 RTSP（含即時、遠端回放、聲音與 AI 車牌辨識）

---

## 步驟 1：部署 Cloudflare Workers + Durable Objects 信令伺服器（3 分鐘）

> 需先安裝 Node.js 18+ 與登入 Cloudflare 帳號（Durable Objects 需啟用 Workers Paid 方案 US\$5/月；開啟 Hibernation 後待機幾乎零額外計費）。

```powershell
cd relay/cloudflare-worker
npm install
npx wrangler login
npx wrangler deploy
```

部署成功後會取得專屬網址（例如 `https://omniwatch-relay.your-subdomain.workers.dev`），可先驗證健康狀態：
```powershell
curl https://omniwatch-relay.your-subdomain.workers.dev/health
# 回傳：{"ok":true,"service":"omniwatch-relay","protocol":"OmniTunnel/1.0",...}
```

（選配）若希望限制僅自家團隊可連線此 Worker，可加上全域總密鑰：
```powershell
npx wrangler secret put RELAY_MASTER_SECRET
```

---

## 步驟 2：在無固定 IP 的監視器現場啟動 `OmniWatch.Agent`

### 方式 A：現場有 Windows 電腦
1. 編譯單檔執行檔（或直接執行 `dotnet run --project src/OmniWatch.Agent`）：
   ```powershell
   dotnet publish src/OmniWatch.Agent/OmniWatch.Agent.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/agent-win-x64
   ```
2. 在同資料夾建立 `agent.json`（參考 `src/OmniWatch.Agent/agent.sample.json`）：
   ```json
   {
     "signalUrl": "wss://omniwatch-relay.your-subdomain.workers.dev",
     "siteCode": "FARM-01",
     "siteSecret": "請改為32字元以上高強度隨機密鑰",
     "allowPrivateLan": true,
     "allowedTargets": [
       "192.168.1.10:8000",
       "192.168.1.20:37777"
     ]
   }
   ```
3. 執行 `OmniWatch.Agent.exe` 即可看到 `✅ 案場代理已上線：FARM-01`。

### 方式 B：現場有 Linux / 樹莓派 / ARM 盒子 / NAS（Docker 一行啟動）
```bash
# 建置映像（支援 linux/amd64 與 linux/arm64）
docker build -f src/OmniWatch.Agent/Dockerfile -t omniwatch-agent:latest .

# 啟動（使用 --network host 確保 STUN UDP 打洞成功率最高！）
docker run -d --name omniwatch-agent \
  --restart always \
  --network host \
  -e OMNIWATCH_RELAY_URL="wss://omniwatch-relay.your-subdomain.workers.dev" \
  -e OMNIWATCH_SITE_CODE="FARM-01" \
  -e OMNIWATCH_SITE_SECRET="請改為32字元以上高強度隨機密鑰" \
  -e OMNIWATCH_ALLOWED_TARGETS="192.168.1.10:8000,192.168.1.20:37777" \
  omniwatch-agent:latest
```

---

## 步驟 3：在 OmniWatch 桌面端新增穿透站點

1. 點擊左側 **`+ 新增端點`**，照常選擇協定（如海康 `8000`、大華 `37777`、雄邁 `34567`、iCatch `80`）。
2. **`主機 / IP`** 填寫該監視器在**遠端案場內的區網 IP**（例如 `192.168.1.10`），**`Port`** 填寫原生埠（如 `8000`）。
3. 勾選 **`🌐 透過 OmniTunnel 自建雲端信令 P2P 穿透`**，填入：
   - **信令網址**：`wss://omniwatch-relay.your-subdomain.workers.dev`
   - **案場碼**：`FARM-01`
   - **案場金鑰**：與現場 `agent.json` 相同的 `siteSecret`
4. 儲存並開啟畫面！頂部狀態列會即時顯示連線模式：
   - `OmniTunnel P2P 直連 (UDP x.x.x.x:xxxx)` → **100% 點對點直連，0 DO 流量！**
   - `OmniTunnel 雲端備援中繼 (E2EE DO Relay)` → 嚴格 NAT 自動備援中繼（仍為端對端 AES-256-GCM 加密）。

---

## 安全設計總覽
- **零明文上雲**：`siteSecret` 永不傳給 Cloudflare；連線驗證僅傳送單向雜湊 `SHA-256(siteCode:siteSecret)`。
- **端對端加密 (E2EE)**：每次連線以 `HKDF-SHA256(siteSecret, clientNonce, agentNonce)` 派生獨立 256-bit 金鑰，所有 UDP 封包與備援 WebSocket 二進位框均採 **AES-256-GCM** 加密與防竄改驗證。
- **最小權限白名單**：現場 `OmniWatch.Agent` 強制檢查 `allowedTargets`（或僅限 RFC 1918 私有區網 IP），杜絕被濫用為公網跳板。
- **三層「零 DO 影音流量」鎖定開關（預設全面開啟：僅 P2P 直連）**：
  - **OmniWatch 端點設定**：預設勾選「僅允許 P2P 點對點直連（禁止走 DO 備援中繼）」；
  - **現場 Agent**：預設 `"allowRelayFallback": false`（如需對嚴格 4G NAT 開放備援中繼，請改為 `true`、加 `--allow-relay` 或設 `OMNIWATCH_ALLOW_RELAY=true`）；
  - **Cloudflare Worker 全域預設**：`wrangler.toml` 預設 `ALLOW_RELAY_FALLBACK = "false"`，從雲端邊緣層直接拒絕所有二進位中繼封包（如需開放請改 `"true"`）。
