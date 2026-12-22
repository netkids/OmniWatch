using System.Runtime.InteropServices;

namespace OmniWatch.Protocols.Dahua;

/// <summary>
/// Dynamic runtime loader and 64-bit C-ABI binder for the official Dahua Windows x64 NetSDK (port 37777, dhnetsdk.dll).
/// Uses NativeLibrary.TryLoad so OmniWatch compiles cleanly without bundling proprietary binaries;
/// users who need direct port-37777 access drop Dahua's free official x64 NetSDK DLLs into
/// the "dahua" folder next to OmniWatch.exe (or %APPDATA%\OmniWatch\dahua\).
/// </summary>
public static class DahuaSdkNative
{
    public const string SdkDirEnvVar = "OMNIWATCH_DAHUASDK_DIR";

    // DH_RealPlayType values
    public const int RealPlayMainStream = 0; // DH_RType_Realplay_0
    public const int RealPlaySubStream = 3;  // DH_RType_Realplay_1

    // REALDATA_FLAG_RAW_DATA
    public const uint RealDataFlagRawData = 0x00000001;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RealDataCallBackEx(
        IntPtr lRealHandle, uint dwDataType, IntPtr pBuffer, uint dwBufSize, int param, IntPtr dwUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int PlaybackDataCallBack(
        IntPtr lRealHandle, uint dwDataType, IntPtr pBuffer, uint dwBufSize, IntPtr dwUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientInitDelegate(IntPtr cbDisConnect, IntPtr dwUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClientCleanupDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClientSetConnectTimeDelegate(int nWaitTime, int nTryTimes);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ClientGetLastErrorDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr ClientLoginEx2Delegate(
        [MarshalAs(UnmanagedType.LPStr)] string pchDVRIP,
        ushort wDVRPort,
        [MarshalAs(UnmanagedType.LPStr)] string pchUserName,
        [MarshalAs(UnmanagedType.LPStr)] string pchPassword,
        int emSpecCap,
        IntPtr pCapParam,
        ref NetDeviceInfoEx lpDeviceInfo,
        ref int error);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientLogoutDelegate(IntPtr lLoginID);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr ClientRealPlayExDelegate(
        IntPtr lLoginID,
        int nChannelID,
        IntPtr hWnd,
        int rType);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientSetRealDataCallBackExDelegate(
        IntPtr lRealHandle,
        RealDataCallBackEx? cbRealData,
        IntPtr dwUser,
        uint dwFlag);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientStopRealPlayExDelegate(IntPtr lRealHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr ClientPlayBackByTimeExDelegate(
        IntPtr lLoginID,
        int nChannelID,
        ref NetTime lpStartTime,
        ref NetTime lpStopTime,
        IntPtr hWnd,
        IntPtr cbDownLoadPos,
        IntPtr dwPosUser,
        PlaybackDataCallBack? fDownLoadDataCallBack,
        IntPtr dwDataUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientStopPlayBackDelegate(IntPtr lPlayHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr ClientDownloadByTimeExDelegate(
        IntPtr lLoginID,
        int nChannelId,
        int nRecordFileType,
        ref NetTime tmStart,
        ref NetTime tmEnd,
        IntPtr sSavedFileName,
        IntPtr cbTimeDownLoadPos,
        IntPtr dwUserData,
        PlaybackDataCallBack? fDownLoadDataCallBack,
        IntPtr dwDataUser,
        IntPtr pReserved);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientGetDownloadPosDelegate(
        IntPtr lFileHandle,
        out int nTotalSize,
        out int nDownLoadSize);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool ClientStopDownloadDelegate(IntPtr lFileHandle);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NetDeviceInfoEx
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] sSerialNumber;
        public int nAlarmInPortNum;
        public int nAlarmOutPortNum;
        public int nDiskNum;
        public int nDVRType;
        public int nChanNum;
        public byte byLimitLoginTime;
        public byte byLeftLogTimes;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public byte[] bReserved;
        public int nLockLeftTime;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[] Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetTime
    {
        public uint dwYear;
        public uint dwMonth;
        public uint dwDay;
        public uint dwHour;
        public uint dwMinute;
        public uint dwSecond;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string newDirectory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    private static readonly Lock SyncLock = new();
    private static IntPtr _sdkHandle;
    private static bool _initialized;

    private static ClientInitDelegate? _init;
    private static ClientCleanupDelegate? _cleanup;
    private static ClientSetConnectTimeDelegate? _setConnectTime;
    private static ClientGetLastErrorDelegate? _getLastError;
    private static ClientLoginEx2Delegate? _loginEx2;
    private static ClientLogoutDelegate? _logout;
    private static ClientRealPlayExDelegate? _realPlayEx;
    private static ClientSetRealDataCallBackExDelegate? _setRealDataCallBackEx;
    private static ClientStopRealPlayExDelegate? _stopRealPlayEx;
    private static ClientPlayBackByTimeExDelegate? _playBackByTimeEx;
    private static ClientStopPlayBackDelegate? _stopPlayBack;
    private static ClientDownloadByTimeExDelegate? _downloadByTimeEx;
    private static ClientGetDownloadPosDelegate? _getDownloadPos;
    private static ClientStopDownloadDelegate? _stopDownload;

    public static bool IsAvailable
    {
        get
        {
            lock (SyncLock)
                return _initialized && _sdkHandle != IntPtr.Zero;
        }
    }

    public static string? LoadedDirectory { get; private set; }

    public static bool EnsureInitialized(out string errorMessage)
    {
        lock (SyncLock)
        {
            if (_initialized && _sdkHandle != IntPtr.Zero)
            {
                errorMessage = string.Empty;
                return true;
            }

            if (!TryLoadSdk(out _sdkHandle, out var foundDir))
            {
                errorMessage =
                    "尚未安裝大華免費官方 NetSDK (Windows x64) 動態庫（找不到 dhnetsdk.dll 或 netsdk.dll）。" +
                    "請至大華開發者平台下載 x64 NetSDK 或 DPSDK，將 dhnetsdk.dll / netsdk.dll 及同目錄相依 DLL 放入程式目錄的 dahua\\ 資料夾（或 %APPDATA%\\OmniWatch\\dahua\\）；" +
                    "若不放 SDK，亦可於現場路由器增開 RTSP 554 埠並填於「RTSP 埠」欄位。";
                return false;
            }

            LoadedDirectory = foundDir;
            _init = Bind<ClientInitDelegate>("CLIENT_Init");
            _cleanup = Bind<ClientCleanupDelegate>("CLIENT_Cleanup");
            _setConnectTime = Bind<ClientSetConnectTimeDelegate>("CLIENT_SetConnectTime");
            _getLastError = Bind<ClientGetLastErrorDelegate>("CLIENT_GetLastError");
            _loginEx2 = Bind<ClientLoginEx2Delegate>("CLIENT_LoginEx2");
            _logout = Bind<ClientLogoutDelegate>("CLIENT_Logout");
            _realPlayEx = Bind<ClientRealPlayExDelegate>("CLIENT_RealPlayEx");
            _setRealDataCallBackEx = Bind<ClientSetRealDataCallBackExDelegate>("CLIENT_SetRealDataCallBackEx");
            _stopRealPlayEx = Bind<ClientStopRealPlayExDelegate>("CLIENT_StopRealPlayEx");
            _playBackByTimeEx = Bind<ClientPlayBackByTimeExDelegate>("CLIENT_PlayBackByTimeEx");
            _stopPlayBack = Bind<ClientStopPlayBackDelegate>("CLIENT_StopPlayBack");
            _downloadByTimeEx = Bind<ClientDownloadByTimeExDelegate>("CLIENT_DownloadByTimeEx");
            _getDownloadPos = Bind<ClientGetDownloadPosDelegate>("CLIENT_GetDownloadPos");
            _stopDownload = Bind<ClientStopDownloadDelegate>("CLIENT_StopDownload");

            if (_init is null || _loginEx2 is null || _logout is null ||
                _realPlayEx is null || _setRealDataCallBackEx is null || _stopRealPlayEx is null)
            {
                errorMessage = "載入的 dhnetsdk.dll 缺少必要匯出函式，請確認為大華官方 Windows x64 NetSDK。";
                return false;
            }

            if (!_init(IntPtr.Zero, IntPtr.Zero))
            {
                errorMessage = $"大華 NetSDK CLIENT_Init 初始化失敗 (錯誤碼 {GetLastError()})";
                return false;
            }

            _setConnectTime?.Invoke(6000, 1);
            _initialized = true;
            errorMessage = string.Empty;
            return true;
        }
    }

    public static IntPtr Login(string host, ushort port, string user, string pass, out NetDeviceInfoEx info, out int loginError)
    {
        info = new NetDeviceInfoEx
        {
            sSerialNumber = new byte[48],
            bReserved = new byte[2],
            Reserved = new byte[24]
        };
        loginError = 0;
        return _loginEx2 is not null
            ? _loginEx2(host, port, user, pass, 0, IntPtr.Zero, ref info, ref loginError)
            : IntPtr.Zero;
    }

    public static void Logout(IntPtr loginId)
    {
        try
        {
            if (loginId != IntPtr.Zero) _logout?.Invoke(loginId);
        }
        catch { }
    }

    public static IntPtr StartRealPlay(IntPtr loginId, int channelIndexZeroBased, int rType, RealDataCallBackEx callback)
    {
        if (_realPlayEx is null || _setRealDataCallBackEx is null)
            return IntPtr.Zero;

        var handle = _realPlayEx(loginId, channelIndexZeroBased, IntPtr.Zero, rType);
        if (handle == IntPtr.Zero)
            return IntPtr.Zero;

        if (!_setRealDataCallBackEx(handle, callback, IntPtr.Zero, RealDataFlagRawData))
        {
            StopRealPlay(handle);
            return IntPtr.Zero;
        }

        return handle;
    }

    public static void StopRealPlay(IntPtr handle)
    {
        try
        {
            if (handle != IntPtr.Zero) _stopRealPlayEx?.Invoke(handle);
        }
        catch { }
    }

    public static IntPtr StartPlayBackByTime(
        IntPtr loginId, int channelIndexZeroBased, DateTime startLocal, DateTime endLocal, PlaybackDataCallBack callback)
    {
        if (_playBackByTimeEx is null)
            return IntPtr.Zero;

        var start = ToNetTime(startLocal);
        var stop = ToNetTime(endLocal);
        return _playBackByTimeEx(
            loginId,
            channelIndexZeroBased,
            ref start,
            ref stop,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero,
            callback,
            IntPtr.Zero);
    }

    public static void StopPlayBack(IntPtr handle)
    {
        try
        {
            if (handle != IntPtr.Zero) _stopPlayBack?.Invoke(handle);
        }
        catch { }
    }

    public static bool SupportsDownloadByTime =>
        _downloadByTimeEx is not null && _getDownloadPos is not null && _stopDownload is not null;

    public static IntPtr StartDownloadByTime(
        IntPtr loginId, int channelIndexZeroBased, DateTime startLocal, DateTime endLocal, PlaybackDataCallBack callback)
    {
        if (_downloadByTimeEx is null)
            return IntPtr.Zero;

        var start = ToNetTime(startLocal);
        var stop = ToNetTime(endLocal);
        // nRecordFileType = 0 (all records), sSavedFileName = NULL -> stream raw DHAV directly via callback
        return _downloadByTimeEx(
            loginId,
            channelIndexZeroBased,
            0,
            ref start,
            ref stop,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero,
            callback,
            IntPtr.Zero,
            IntPtr.Zero);
    }

    public static bool GetDownloadPos(IntPtr handle, out int totalKb, out int downloadedKb)
    {
        totalKb = 0;
        downloadedKb = 0;
        if (handle == IntPtr.Zero || _getDownloadPos is null)
            return false;
        try
        {
            return _getDownloadPos(handle, out totalKb, out downloadedKb);
        }
        catch
        {
            return false;
        }
    }

    public static void StopDownload(IntPtr handle)
    {
        try
        {
            if (handle != IntPtr.Zero) _stopDownload?.Invoke(handle);
        }
        catch { }
    }

    public static uint GetLastError()
    {
        try { return (_getLastError?.Invoke() ?? 0) & 0x7FFFFFFFu; }
        catch { return 0; }
    }

    public static string FormatLoginError(int err) => err switch
    {
        1 => "密碼錯誤 (1)",
        2 => "帳號不存在 (2)",
        3 => "登入等待逾時 (3)",
        4 => "帳號重複登入 (4)",
        5 => "帳號已被鎖定 (5)",
        6 => "帳號列入黑名單 (6)",
        7 => "系統忙碌或連線數已滿 (7)",
        8 or 9 or 10 => "無法連線至大華 37777 埠",
        _ => $"登入失敗 (錯誤碼 {err} / SDK={GetLastError()})"
    };

    public static void Shutdown()
    {
        lock (SyncLock)
        {
            if (_initialized)
            {
                try { _cleanup?.Invoke(); } catch { }
                _initialized = false;
            }
        }
    }

    private static NetTime ToNetTime(DateTime dt) => new()
    {
        dwYear = (uint)dt.Year,
        dwMonth = (uint)dt.Month,
        dwDay = (uint)dt.Day,
        dwHour = (uint)dt.Hour,
        dwMinute = (uint)dt.Minute,
        dwSecond = (uint)dt.Second
    };

    private static T? Bind<T>(string exportName) where T : Delegate
    {
        return NativeLibrary.TryGetExport(_sdkHandle, exportName, out var sym)
            ? Marshal.GetDelegateForFunctionPointer<T>(sym)
            : null;
    }

    public static string GetRecommendedInstallDirectory()
    {
        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir))
            return Path.Combine(envDataDir.Trim(), "dahua");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OmniWatch",
            "dahua");
    }

    /// <summary>
    /// Lightweight file-system probe to check whether Dahua dhnetsdk.dll / netsdk.dll is present
    /// in any supported SDK directory without loading or initializing native libraries on the UI thread.
    /// </summary>
    public static bool DetectInstalledSdk(out string? detectedDir)
    {
        lock (SyncLock)
        {
            if (_initialized && _sdkHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(LoadedDirectory))
            {
                detectedDir = LoadedDirectory;
                return true;
            }
        }

        string[] candidateNames = ["dhnetsdk.dll", "netsdk.dll"];
        foreach (var dir in GetSearchDirectories())
        {
            foreach (var fileName in candidateNames)
            {
                if (File.Exists(Path.Combine(dir, fileName)))
                {
                    detectedDir = dir;
                    return true;
                }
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

        AddDir(Environment.GetEnvironmentVariable(SdkDirEnvVar));
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(exeDir))
        {
            AddDir(Path.Combine(exeDir, "dahua"));
            AddDir(exeDir);
        }
        AddDir(Path.Combine(AppContext.BaseDirectory, "dahua"));
        AddDir(Path.Combine(AppContext.BaseDirectory, "Native", "dahua-win-x64"));
        AddDir(AppContext.BaseDirectory);

        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir))
            AddDir(Path.Combine(envDataDir, "dahua"));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmniWatch", "dahua"));
        return dirs;
    }

    private static bool TryLoadSdk(out IntPtr handle, out string? loadedDir)
    {
        string[] candidateNames = ["dhnetsdk.dll", "netsdk.dll"];
        foreach (var dir in GetSearchDirectories())
        {
            foreach (var fileName in candidateNames)
            {
                var dllPath = Path.Combine(dir, fileName);
                if (!File.Exists(dllPath))
                    continue;

                try
                {
                    SetDefaultDllDirectories(0x00001000);
                    AddDllDirectory(dir);
                }
                catch
                {
                }

                if (NativeLibrary.TryLoad(dllPath, out handle))
                {
                    loadedDir = dir;
                    return true;
                }
            }
        }

        handle = IntPtr.Zero;
        loadedDir = null;
        return false;
    }
}
