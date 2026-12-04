================================================================================
官方 TUTK Kalay P2P SDK 原生動態庫放置目錄 (Windows x64)
================================================================================

請官方團隊將合法取得授權的 Windows x64 原版 TUTK Kalay SDK 動態庫放置於此目錄：

  1. IOTCAPIs.dll          (必要：TUTK IOTC 核心)
  2. P2PTunnelAPIs.dll     (必要：TUTK P2P Tunnel 轉發核心)
  3. TUTKGlobalAPIs.dll    (選配：Kalay 3.x+ 如 SDK 獨立提供 License Key API 時一併放入)

放入後不需修改任何程式碼，直接執行編譯或打包即可自動複製 DLL 至發行目錄。

【安全內嵌官方授權金鑰（推薦 — 免交付明文 .lic 給終端用戶！）】
編譯期間 MSBuild 會自動將金鑰以隨機 32-byte Salt + SHA-256 密鑰流加密後內嵌進
OmniWatch.Protocols.dll（執行時期才於記憶體瞬間還原並抹除），交付用戶之安裝包
內完全不會出現明文 tutk.lic 檔案！

支援以下任一編譯期注入方式（依優先順序）：
  1. 打包腳本參數：.\scripts\build-and-package.ps1 -Version 1.0.0 -TutkLicenseKey "<官方金鑰>"
  2. MSBuild 參數：dotnet publish -c Release -r win-x64 -p:TutkLicenseKey="<官方金鑰>"
  3. 編譯機環境變數：OMNIWATCH_TUTK_LICENSE_KEY="<官方金鑰>"
  4. 本機建置暫存檔：於本目錄暫放 tutk.lic（編譯器僅讀取並加密編入 DLL，絕不複製到發行目錄！）
================================================================================
