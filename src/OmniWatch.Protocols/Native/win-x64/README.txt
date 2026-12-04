================================================================================
官方 TUTK Kalay P2P SDK 原生動態庫放置目錄 (Windows x64)
================================================================================

請官方團隊將合法取得授權的 Windows x64 原版 TUTK Kalay SDK 動態庫放置於此目錄：

  1. IOTCAPIs.dll          (必要：TUTK IOTC 核心)
  2. P2PTunnelAPIs.dll     (必要：TUTK P2P Tunnel 轉發核心)
  3. TUTKGlobalAPIs.dll    (選配：Kalay 3.x+ 如 SDK 獨立提供 License Key API 時一併放入)

放入後不需修改任何程式碼，直接執行 `dotnet build` 或 `dotnet publish` 即可自動複製至輸出目錄。

授權金鑰 (TUTK License Key) 支援以下任一安全注入方式（依優先順序讀取）：
  1. 環境變數：OMNIWATCH_TUTK_LICENSE_KEY
  2. 程式同目錄檔案：tutk.lic (單行純文字金鑰)
  3. 系統共用授權檔：%ProgramData%\OmniWatch\tutk.lic
  4. 使用者授權檔：%APPDATA%\OmniWatch\tutk.lic
  5. 設定檔欄位：%APPDATA%\OmniWatch\config.json -> "TutkLicenseKey"
================================================================================
