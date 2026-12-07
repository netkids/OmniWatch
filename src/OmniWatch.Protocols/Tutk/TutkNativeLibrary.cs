using System.Runtime.InteropServices;
using System.Text;

namespace OmniWatch.Protocols.Tutk;

/// <summary>
/// Dynamic runtime loader and C-ABI binder for the official ThroughTek (TUTK) Kalay P2PTunnel SDK.
/// Uses NativeLibrary.TryLoad so OmniWatch compiles and runs cleanly even before official licensed
/// DLLs (IOTCAPIs.dll, P2PTunnelAPIs.dll, optional TUTKGlobalAPIs.dll) and License Key are dropped in.
/// </summary>
public static class TutkNativeLibrary
{
    public const string LicenseKeyEnvVar = "OMNIWATCH_TUTK_LICENSE_KEY";
    public const int DefaultMaxConnections = 36;

    // Standard TUTK Kalay C-ABI delegates (Cdecl)
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TutkSetLicenseKeyDelegate([MarshalAs(UnmanagedType.LPStr)] string key);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelAgentInitializeDelegate(int nMaxConnectionAllowed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelAgentDeInitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelAgentConnectDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string cszUID,
        IntPtr cpAuthData,
        int nAuthDataSize,
        out int pnErrFromDeviceCB);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelAgentDisconnectDelegate(int nSessionID);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelAgentPortMappingDelegate(int nSessionID, ushort nLocalPort, ushort nRemotePort);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void P2PTunnelAgentStopPortMappingDelegate(int nIndex);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int P2PTunnelLastIotcErrorDelegate();

    private static readonly Lock SyncLock = new();

    private static IntPtr _globalLibHandle;
    private static IntPtr _iotcLibHandle;
    private static IntPtr _tunnelLibHandle;

    private static TutkSetLicenseKeyDelegate? _setLicenseKey;
    private static P2PTunnelAgentInitializeDelegate? _agentInit;
    private static P2PTunnelAgentDeInitializeDelegate? _agentDeInit;
    private static P2PTunnelAgentConnectDelegate? _agentConnect;
    private static P2PTunnelAgentDisconnectDelegate? _agentDisconnect;
    private static P2PTunnelAgentPortMappingDelegate? _portMapping;
    private static P2PTunnelAgentStopPortMappingDelegate? _stopPortMapping;
    private static P2PTunnelVersionDelegate? _version;
    private static P2PTunnelLastIotcErrorDelegate? _lastIotcError;

    private static string? _configuredLicenseKey;
    private static string? _cloudProvisionedKey;
    private static bool _isAgentInitialized;

    public static bool IsSdkAvailable
    {
        get
        {
            lock (SyncLock)
                return _tunnelLibHandle != IntPtr.Zero && _isAgentInitialized;
        }
    }

    public static string StatusMessage { get; private set; } = "TUTK P2P SDK 待命（尚未載入）";

    /// <summary>
    /// Supplies an optional fallback license key from application config.
    /// Precedence: OMNIWATCH_TUTK_LICENSE_KEY env var &gt; tutk.lic files &gt; configured key.
    /// </summary>
    public static void ConfigureLicenseKey(string? licenseKey)
    {
        lock (SyncLock)
        {
            _configuredLicenseKey = string.IsNullOrWhiteSpace(licenseKey) ? null : licenseKey.Trim();
        }
    }

    /// <summary>
    /// Injects or revokes a TUTK License Key dynamically provisioned by the official Cloud License API.
    /// </summary>
    public static void SetCloudProvisionedKey(string? licenseKey)
    {
        lock (SyncLock)
        {
            var normalized = string.IsNullOrWhiteSpace(licenseKey) ? null : licenseKey.Trim();
            if (string.Equals(_cloudProvisionedKey, normalized, StringComparison.Ordinal))
                return;

            _cloudProvisionedKey = normalized;
            // If key was revoked or rotated while initialized, tear down so next connect re-validates cleanly
            if (_isAgentInitialized && normalized is null)
            {
                try { _agentDeInit?.Invoke(); } catch { }
                _isAgentInitialized = false;
                StatusMessage = "雲端 TUTK 授權已撤銷或停用";
            }
        }
    }

    /// <summary>
    /// Resolves the official TUTK License Key using the following precedence:
    ///   1. OMNIWATCH_TUTK_LICENSE_KEY environment variable (debug / staging override)
    ///   2. Dynamic key provisioned securely in memory by the official Cloud License API (recommended!)
    ///   3. Compile-time encrypted key embedded inside OmniWatch.Protocols.dll (no .lic shipped!)
    ///   4. Optional local developer tutk.lic file or config.json fallback
    /// </summary>
    public static string? ResolveLicenseKey()
    {
        var envKey = Environment.GetEnvironmentVariable(LicenseKeyEnvVar);
        if (!string.IsNullOrWhiteSpace(envKey))
            return envKey.Trim();

        lock (SyncLock)
        {
            if (!string.IsNullOrWhiteSpace(_cloudProvisionedKey))
                return _cloudProvisionedKey;
        }

        var embeddedKey = TutkEmbeddedLicense.TryGetKey();
        if (!string.IsNullOrWhiteSpace(embeddedKey))
            return embeddedKey.Trim();

        var candidateFiles = new List<string>();
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(exeDir))
            candidateFiles.Add(Path.Combine(exeDir, "tutk.lic"));
        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir))
            candidateFiles.Add(Path.Combine(envDataDir.Trim(), "tutk.lic"));
        candidateFiles.Add(Path.Combine(AppContext.BaseDirectory, "tutk.lic"));
        candidateFiles.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OmniWatch", "tutk.lic"));
        candidateFiles.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmniWatch", "tutk.lic"));

        foreach (var file in candidateFiles)
        {
            try
            {
                if (!File.Exists(file)) continue;
                var text = File.ReadAllText(file, Encoding.UTF8).Trim();
                // Support comments starting with '#' in tutk.lic
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (!string.IsNullOrEmpty(line) && !line.StartsWith('#'))
                        return line;
                }
            }
            catch
            {
                // Ignore unreadable candidate file and continue
            }
        }

        return _configuredLicenseKey;
    }

    /// <summary>
    /// Dynamically loads official TUTK DLLs, injects License Key (if Kalay 3.x+), and initializes P2PTunnelAgent.
    /// </summary>
    public static bool EnsureInitialized(out string errorMessage)
    {
        lock (SyncLock)
        {
            if (_isAgentInitialized && _tunnelLibHandle != IntPtr.Zero)
            {
                errorMessage = string.Empty;
                return true;
            }

            // 1. Load optional TUTKGlobalAPIs.dll (Kalay 3.x+) and required IOTCAPIs.dll + P2PTunnelAPIs.dll
            if (_globalLibHandle == IntPtr.Zero)
                TryLoadFromSearchPaths("TUTKGlobalAPIs.dll", out _globalLibHandle);

            if (_iotcLibHandle == IntPtr.Zero)
                TryLoadFromSearchPaths("IOTCAPIs.dll", out _iotcLibHandle);

            if (_tunnelLibHandle == IntPtr.Zero && !TryLoadFromSearchPaths("P2PTunnelAPIs.dll", out _tunnelLibHandle))
            {
                errorMessage =
                    "尚未安裝官方 TUTK Kalay P2P SDK（找不到 P2PTunnelAPIs.dll / IOTCAPIs.dll）。" +
                    "請將官方授權之 Windows x64 DLL 放入程式目錄或 src\\OmniWatch.Protocols\\Native\\win-x64\\ 後重新建置。";
                StatusMessage = errorMessage;
                return false;
            }

            // 2. Bind required function pointers
            _agentInit = TryBind<P2PTunnelAgentInitializeDelegate>(_tunnelLibHandle, "P2PTunnelAgentInitialize");
            _agentDeInit = TryBind<P2PTunnelAgentDeInitializeDelegate>(_tunnelLibHandle, "P2PTunnelAgentDeInitialize");
            _agentConnect = TryBind<P2PTunnelAgentConnectDelegate>(_tunnelLibHandle, "P2PTunnelAgent_Connect");
            _agentDisconnect = TryBind<P2PTunnelAgentDisconnectDelegate>(_tunnelLibHandle, "P2PTunnelAgent_Disconnect");
            _portMapping = TryBind<P2PTunnelAgentPortMappingDelegate>(_tunnelLibHandle, "P2PTunnelAgent_PortMapping");
            _stopPortMapping = TryBind<P2PTunnelAgentStopPortMappingDelegate>(_tunnelLibHandle, "P2PTunnelAgent_StopPortMapping");
            _version = TryBind<P2PTunnelVersionDelegate>(_tunnelLibHandle, "P2PTunnel_Version");
            _lastIotcError = TryBind<P2PTunnelLastIotcErrorDelegate>(_tunnelLibHandle, "P2PTunnel_LastIoTCError");

            // Bind optional Kalay 3.x+ TUTK_SDK_Set_License_Key from TUTKGlobalAPIs, IOTCAPIs, or P2PTunnelAPIs
            _setLicenseKey =
                (_globalLibHandle != IntPtr.Zero ? TryBind<TutkSetLicenseKeyDelegate>(_globalLibHandle, "TUTK_SDK_Set_License_Key") : null) ??
                (_iotcLibHandle != IntPtr.Zero ? TryBind<TutkSetLicenseKeyDelegate>(_iotcLibHandle, "TUTK_SDK_Set_License_Key") : null) ??
                TryBind<TutkSetLicenseKeyDelegate>(_tunnelLibHandle, "TUTK_SDK_Set_License_Key");

            if (_agentInit is null || _agentDeInit is null || _agentConnect is null ||
                _agentDisconnect is null || _portMapping is null || _stopPortMapping is null)
            {
                errorMessage = "載入的 P2PTunnelAPIs.dll 缺少必要的標準 TUTK 匯出函式，請確認是否為正確的官方 Windows x64 SDK 版本。";
                StatusMessage = errorMessage;
                return false;
            }

            // 3. Inject official TUTK License Key when required by Kalay 3.x+ SDK
            if (_setLicenseKey is not null)
            {
                var key = ResolveLicenseKey();
                if (string.IsNullOrWhiteSpace(key))
                {
                    errorMessage =
                        $"偵測到官方 TUTK Kalay 3.x+ SDK，但尚未提供 License Key。" +
                        $"請設定環境變數 {LicenseKeyEnvVar} 或於程式目錄建立 tutk.lic 放入官方授權金鑰。";
                    StatusMessage = errorMessage;
                    return false;
                }

                int keyRet = _setLicenseKey(key);
                if (keyRet < 0)
                {
                    errorMessage = $"TUTK_SDK_Set_License_Key 驗證失敗 (錯誤碼 {keyRet})，請確認官方授權金鑰是否正確。";
                    StatusMessage = errorMessage;
                    return false;
                }
            }

            // 4. Initialize P2P Tunnel Agent
            int initRet = _agentInit(DefaultMaxConnections);
            // -20004 = TUNNEL_ER_ALREADY_INITIALIZED
            if (initRet < 0 && initRet != -20004)
            {
                errorMessage = $"P2PTunnelAgentInitialize 初始化失敗 ({FormatError(initRet)})";
                StatusMessage = errorMessage;
                return false;
            }

            _isAgentInitialized = true;
            var verStr = GetVersionStringLocked();
            StatusMessage = $"TUTK P2P SDK 就緒 ({verStr})";
            errorMessage = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Connects a TUTK P2P Tunnel session to a 20-char UID with standard username/password auth payload.
    /// </summary>
    public static int Connect(string uid, string username, string password, out int deviceErrorCode)
    {
        if (!EnsureInitialized(out var err))
            throw new InvalidOperationException(err);

        // Standard 128-byte TUTK/iCatch sAuthData layout: 64-byte UTF8/ASCII username + 64-byte password.
        // If a specific OEM firmware expects a different struct size or format, customize BuildAuthPayload().
        var authBytes = BuildAuthPayload(username, password);
        var ptr = Marshal.AllocHGlobal(authBytes.Length);
        try
        {
            Marshal.Copy(authBytes, 0, ptr, authBytes.Length);
            return _agentConnect!(uid, ptr, authBytes.Length, out deviceErrorCode);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public static int StartPortMapping(int sessionId, ushort localPort, ushort remotePort)
    {
        if (_portMapping is null)
            throw new InvalidOperationException("TUTK P2P SDK 尚未初始化");
        return _portMapping(sessionId, localPort, remotePort);
    }

    public static void StopPortMapping(int mappingIndex)
    {
        try
        {
            if (mappingIndex >= 0)
                _stopPortMapping?.Invoke(mappingIndex);
        }
        catch
        {
        }
    }

    public static void Disconnect(int sessionId)
    {
        try
        {
            if (sessionId >= 0)
                _agentDisconnect?.Invoke(sessionId);
        }
        catch
        {
        }
    }

    public static int GetLastIotcError()
    {
        try { return _lastIotcError?.Invoke() ?? 0; }
        catch { return 0; }
    }

    public static void Shutdown()
    {
        lock (SyncLock)
        {
            if (_isAgentInitialized)
            {
                try { _agentDeInit?.Invoke(); } catch { }
                _isAgentInitialized = false;
            }
        }
    }

    /// <summary>
    /// Builds the standard 128-byte sAuthData payload (char szUsername[64], char szPassword[64]).
    /// </summary>
    private static byte[] BuildAuthPayload(string username, string password)
    {
        const int fieldLen = 64;
        var payload = new byte[fieldLen * 2];

        var uBytes = Encoding.UTF8.GetBytes(username ?? string.Empty);
        var pBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
        Buffer.BlockCopy(uBytes, 0, payload, 0, Math.Min(uBytes.Length, fieldLen - 1));
        Buffer.BlockCopy(pBytes, 0, payload, fieldLen, Math.Min(pBytes.Length, fieldLen - 1));
        return payload;
    }

    private static string GetVersionStringLocked()
    {
        try
        {
            if (_version is null) return "OK";
            int v = _version();
            return $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
        }
        catch
        {
            return "OK";
        }
    }

    public static string GetRecommendedInstallDirectory()
    {
        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir))
            return Path.Combine(envDataDir.Trim(), "tutk");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OmniWatch",
            "tutk");
    }

    /// <summary>
    /// Lightweight file-system probe to check whether official TUTK P2PTunnelAPIs.dll is present
    /// in any supported SDK directory without loading or initializing native libraries on the UI thread.
    /// </summary>
    public static bool DetectInstalledSdk(out string? detectedDir)
    {
        if (IsSdkAvailable)
        {
            detectedDir = GetSearchDirectories().FirstOrDefault(d => File.Exists(Path.Combine(d, "P2PTunnelAPIs.dll")))
                          ?? AppContext.BaseDirectory;
            return true;
        }

        foreach (var dir in GetSearchDirectories())
        {
            if (File.Exists(Path.Combine(dir, "P2PTunnelAPIs.dll")))
            {
                detectedDir = dir;
                return true;
            }
        }

        detectedDir = null;
        return false;
    }

    private static List<string> GetSearchDirectories()
    {
        var dirs = new List<string>();
        void AddDir(string? d)
        {
            if (!string.IsNullOrWhiteSpace(d) && Directory.Exists(d) && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                dirs.Add(d);
        }

        AddDir(Environment.GetEnvironmentVariable("OMNIWATCH_TUTK_DIR"));
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(exeDir))
        {
            AddDir(Path.Combine(exeDir, "tutk"));
            AddDir(exeDir);
        }
        AddDir(Path.Combine(AppContext.BaseDirectory, "tutk"));
        AddDir(Path.Combine(AppContext.BaseDirectory, "Native", "win-x64"));
        AddDir(Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"));
        AddDir(AppContext.BaseDirectory);

        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir))
            AddDir(Path.Combine(envDataDir.Trim(), "tutk"));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmniWatch", "tutk"));
        return dirs;
    }

    private static bool TryLoadFromSearchPaths(string dllName, out IntPtr handle)
    {
        foreach (var dir in GetSearchDirectories())
        {
            var path = Path.Combine(dir, dllName);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out handle))
                return true;
        }

        if (NativeLibrary.TryLoad(dllName, out handle))
            return true;

        handle = IntPtr.Zero;
        return false;
    }

    private static T? TryBind<T>(IntPtr libHandle, string exportName) where T : Delegate
    {
        return NativeLibrary.TryGetExport(libHandle, exportName, out var symbol)
            ? Marshal.GetDelegateForFunctionPointer<T>(symbol)
            : null;
    }

    public static string FormatError(int code) => code switch
    {
        -20001 => "TUNNEL_ER_NOT_INITIALIZED (-20001)",
        -20002 => "TUNNEL_ER_EXCEED_MAX_SERVICE (-20002)",
        -20003 => "TUNNEL_ER_MEM_INSUFFICIENT (-20003)",
        -20004 => "TUNNEL_ER_ALREADY_INITIALIZED (-20004)",
        -20005 => "TUNNEL_ER_UID_UNLICENSE (-20005：UID 未授權或格式錯誤)",
        -20006 => "TUNNEL_ER_UID_NO_PERMISSION (-20006：此 UID 無權限)",
        -20007 => "TUNNEL_ER_UID_NOT_SUPPORT_RELAY (-20007)",
        -20008 => "TUNNEL_ER_DEVICE_NOT_ONLINE (-20008：設備離線或未連網)",
        -20009 => "TUNNEL_ER_DEVICE_NOT_LISTENING (-20009：設備未啟用 P2P 服務)",
        -20010 => "TUNNEL_ER_NETWORK_UNREACHABLE (-20010：無法連線 P2P 伺服器)",
        -20011 => "TUNNEL_ER_FAILED_SETUP_CONNECTION (-20011：P2P 打洞建立失敗)",
        -20012 => "TUNNEL_ER_LOGIN_FAILED (-20012：設備帳密驗證失敗)",
        -20013 => "TUNNEL_ER_EXCEED_MAX_SESSION (-20013：設備 P2P 連線數已滿)",
        -20014 => "TUNNEL_ER_AGENT_NOT_SUPPORT (-20014)",
        -20015 => "TUNNEL_ER_INVALID_ARG (-20015)",
        -20016 => "TUNNEL_ER_DISCONNECTED (-20016：P2P 連線已中斷)",
        -20017 => "TUNNEL_ER_AUTH_FAILED (-20017：P2P 認證遭拒)",
        -20018 => "TUNNEL_ER_CONNECT_TIMEOUT (-20018：P2P 連線逾時)",
        _ => $"錯誤碼 {code} (IOTC={GetLastIotcError()})"
    };
}
