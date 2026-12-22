using System.Runtime.InteropServices;

namespace OmniWatch.Protocols.Hikvision;

/// <summary>
/// Dynamic runtime loader and C-ABI binder for the official Hikvision Windows x64 HCNetSDK (port 8000).
/// Uses NativeLibrary.TryLoad so OmniWatch compiles and runs cleanly with zero proprietary binary dependencies;
/// users who need port-8000 direct access simply drop Hikvision's free official x64 HCNetSDK files into
/// the "hikvision" subfolder next to OmniWatch.exe (or %APPDATA%\OmniWatch\hikvision\).
/// </summary>
public static class HikvisionSdkNative
{
    public const string SdkDirEnvVar = "OMNIWATCH_HIKSDK_DIR";
    public const uint NetDvrSysHead = 1;
    public const uint NetDvrStreamData = 2;
    public const uint NetDvrPlayStart = 1;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RealDataCallBack(int lPlayHandle, uint dwDataType, IntPtr pBuffer, uint dwBufSize, IntPtr pUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrSetSdkInitCfgDelegate(int enumType, IntPtr lpInBuff);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrCleanupDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrSetConnectTimeDelegate(uint dwWaitTime, uint dwTryTimes);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrSetReconnectDelegate(uint dwInterval, int bEnableRecon);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint NetDvrGetLastErrorDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrLoginV30Delegate(
        [MarshalAs(UnmanagedType.LPStr)] string sDVRIP,
        ushort wDVRPort,
        [MarshalAs(UnmanagedType.LPStr)] string sUserName,
        [MarshalAs(UnmanagedType.LPStr)] string sPassword,
        ref NetDvrDeviceInfoV30 lpDeviceInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrLogoutDelegate(int lUserID);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrCreateOpenEzvizUserDelegate(
        ref NetDvrOpenEzvizUserLoginInfo pLoginInfo,
        ref NetDvrDeviceInfoV40 pDeviceInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrDeleteOpenEzvizUserDelegate(int iUserID);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrRealPlayV40Delegate(
        int lUserID,
        ref NetDvrPreviewInfo lpPreviewInfo,
        RealDataCallBack? fRealDataCallBack,
        IntPtr pUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrStopRealPlayDelegate(int lRealHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrPlayBackByTimeV40Delegate(
        int lUserID,
        ref NetDvrVodPara pVodPara);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrSetPlayDataCallBackV40Delegate(
        int lPlayHandle,
        RealDataCallBack? fPlayDataCallBack,
        IntPtr pUser);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrPlayBackControlV40Delegate(
        int lPlayHandle,
        uint dwControlCode,
        IntPtr lpInBuffer,
        uint dwInLen,
        IntPtr lpOutBuffer,
        ref uint lpOutLen);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrStopPlayBackDelegate(int lPlayHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrGetFileByTimeV40Delegate(
        int lUserID,
        [MarshalAs(UnmanagedType.LPStr)] string sSavedFileName,
        ref NetDvrPlayCond pDownloadCond);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrGetFileByTimeDelegate(
        int lUserID,
        int lChannel,
        ref NetDvrTime lpStartTime,
        ref NetDvrTime lpStopTime,
        [MarshalAs(UnmanagedType.LPStr)] string sSavedFileName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NetDvrGetDownloadPosDelegate(int lFileHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate bool NetDvrStopGetFileDelegate(int lFileHandle);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NetDvrDeviceInfoV30
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] sSerialNumber;
        public byte byAlarmInPortNum;
        public byte byAlarmOutPortNum;
        public byte byDiskNum;
        public byte byDVRType;
        public byte byChanNum;
        public byte byStartChan;
        public byte byAudioChanNum;
        public byte byIPChanNum;
        public byte byZeroChanNum;
        public byte byMainProto;
        public byte bySubProto;
        public byte bySupport;
        public byte bySupport1;
        public byte bySupport2;
        public ushort wDevType;
        public byte bySupport3;
        public byte byMultiStreamProto;
        public byte byStartDChan;
        public byte byStartDTalkChan;
        public byte byHighDChanNum;
        public byte bySupport4;
        public byte byLanguageType;
        public byte byVoiceInChanNum;
        public byte byStartVoiceInChanNo;
        public byte bySupport5;
        public byte bySupport6;
        public byte byMirrorChanNum;
        public ushort wStartMirrorChanNo;
        public byte bySupport7;
        public byte byRes2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NetDvrDeviceInfoV40
    {
        public NetDvrDeviceInfoV30 struDeviceV30;
        public byte bySupportLock;
        public byte byRetryLoginTime;
        public byte byPasswordLevel;
        public byte byProxyType;
        public uint dwSurplusLockTime;
        public byte byCharEncodeType;
        public byte bySupportDev5;
        public byte bySupport;
        public byte byLoginMode;
        public uint dwOEMCode;
        public int iResidualValidity;
        public byte byResidualValidity;
        public byte bySingleStartDTalkChan;
        public byte bySingleDTalkChanNums;
        public byte byPassWordResetLevel;
        public byte bySupportStreamEncrypt;
        public byte byMarketType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 238)]
        public byte[] byRes2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NetDvrOpenEzvizUserLoginInfo
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 129)]
        public byte[] sEzvizServerAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] byRes1;
        public ushort wPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)]
        public byte[] byRes2;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] sUrl;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] sAccessToken;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] sDeviceID;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] sClientType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] sFeatureCode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] sOsVersion;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] sNetType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] sSdkVersion;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] sAppID;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 512)]
        public byte[] byRes3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetDvrPreviewInfo
    {
        public int lChannel;
        public uint dwStreamType;       // 0 = Main, 1 = Sub
        public uint dwLinkMode;         // 0 = TCP
        public IntPtr hPlayWnd;         // IntPtr.Zero = callback only
        public uint bBlocked;           // 1 = blocking connect
        public uint bPassbackRecord;
        public byte byPreviewMode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] byStreamID;
        public byte byProtoType;
        public byte byRes1;
        public byte byVideoCodingType;
        public uint dwDisplayBufNum;
        public byte byNPQMode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 215)]
        public byte[] byRes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetDvrTime
    {
        public uint dwYear;
        public uint dwMonth;
        public uint dwDay;
        public uint dwHour;
        public uint dwMinute;
        public uint dwSecond;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetDvrStreamInfo
    {
        public uint dwSize;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] byID;
        public uint dwChannel;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] byRes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NetDvrVodPara
    {
        public uint dwSize;
        public NetDvrStreamInfo struIDInfo;
        public NetDvrTime struBeginTime;
        public NetDvrTime struEndTime;
        public IntPtr hWnd;
        public byte byDrawFrame;
        public byte byVolumeType;
        public byte byVolumeNum;
        public byte byStreamType;       // 0 = Main, 1 = Sub
        public uint dwFileIndex;
        public byte byAudioFile;
        public byte byCourseFile;
        public byte byDownload;
        public byte byOptimalStreamType;
        public byte byUseAsyn;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 19)]
        public byte[] byRes2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NetDvrPlayCond
    {
        public uint dwChannel;
        public NetDvrTime struStartTime;
        public NetDvrTime struStopTime;
        public byte byDrawFrame;
        public byte byStreamType;       // 0 = Main, 1 = Sub
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] byStreamID;
        public byte byCourseFile;
        public byte byDownload;         // 1 = download
        public byte byOptimalStreamType;
        public byte byVODFileType;      // 0 = PS
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 26)]
        public byte[] byRes;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NetDvrLocalSdkPath
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public byte[] sPath;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] byRes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string newDirectory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    private static readonly Lock SyncLock = new();
    private static IntPtr _sdkHandle;
    private static bool _initialized;
    private static string? _cloudEzvizAccessToken;
    private static string? _cloudEzvizServerAddress;
    private static string? _cloudEzvizAppId;

    private static NetDvrInitDelegate? _init;
    private static NetDvrCleanupDelegate? _cleanup;
    private static NetDvrSetConnectTimeDelegate? _setConnectTime;
    private static NetDvrSetReconnectDelegate? _setReconnect;
    private static NetDvrGetLastErrorDelegate? _getLastError;
    private static NetDvrLoginV30Delegate? _loginV30;
    private static NetDvrLogoutDelegate? _logout;
    private static NetDvrCreateOpenEzvizUserDelegate? _createOpenEzvizUser;
    private static NetDvrDeleteOpenEzvizUserDelegate? _deleteOpenEzvizUser;
    private static NetDvrRealPlayV40Delegate? _realPlayV40;
    private static NetDvrStopRealPlayDelegate? _stopRealPlay;
    private static NetDvrPlayBackByTimeV40Delegate? _playBackByTimeV40;
    private static NetDvrSetPlayDataCallBackV40Delegate? _setPlayDataCallBackV40;
    private static NetDvrPlayBackControlV40Delegate? _playBackControlV40;
    private static NetDvrStopPlayBackDelegate? _stopPlayBack;
    private static NetDvrGetFileByTimeV40Delegate? _getFileByTimeV40;
    private static NetDvrGetFileByTimeDelegate? _getFileByTime;
    private static NetDvrGetDownloadPosDelegate? _getDownloadPos;
    private static NetDvrStopGetFileDelegate? _stopGetFile;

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
                    "尚未安裝海康威視免費官方 HCNetSDK (Windows x64) 動態庫（找不到 HCNetSDK.dll）。" +
                    "請從海康開放平台下載 x64 設備網路 SDK，將 HCNetSDK.dll、HCCore.dll 及 HCNetSDKCom 資料夾放入程式目錄的 hikvision\\ 資料夾（或 %APPDATA%\\OmniWatch\\hikvision\\）；" +
                    "若不放 SDK，亦可於現場路由器多轉發 RTSP 554 埠並填於「RTSP 埠」欄位。";
                return false;
            }

            LoadedDirectory = foundDir;
            _init = Bind<NetDvrInitDelegate>("NET_DVR_Init");
            var setSdkInitCfg = Bind<NetDvrSetSdkInitCfgDelegate>("NET_DVR_SetSDKInitCfg");
            _cleanup = Bind<NetDvrCleanupDelegate>("NET_DVR_Cleanup");
            _setConnectTime = Bind<NetDvrSetConnectTimeDelegate>("NET_DVR_SetConnectTime");
            _setReconnect = Bind<NetDvrSetReconnectDelegate>("NET_DVR_SetReconnect");
            _getLastError = Bind<NetDvrGetLastErrorDelegate>("NET_DVR_GetLastError");
            _loginV30 = Bind<NetDvrLoginV30Delegate>("NET_DVR_Login_V30");
            _logout = Bind<NetDvrLogoutDelegate>("NET_DVR_Logout");
            _createOpenEzvizUser = Bind<NetDvrCreateOpenEzvizUserDelegate>("NET_DVR_CreateOpenEzvizUser");
            _deleteOpenEzvizUser = Bind<NetDvrDeleteOpenEzvizUserDelegate>("NET_DVR_DeleteOpenEzvizUser");
            _realPlayV40 = Bind<NetDvrRealPlayV40Delegate>("NET_DVR_RealPlay_V40");
            _stopRealPlay = Bind<NetDvrStopRealPlayDelegate>("NET_DVR_StopRealPlay");
            _playBackByTimeV40 = Bind<NetDvrPlayBackByTimeV40Delegate>("NET_DVR_PlayBackByTime_V40");
            _setPlayDataCallBackV40 = Bind<NetDvrSetPlayDataCallBackV40Delegate>("NET_DVR_SetPlayDataCallBack_V40");
            _playBackControlV40 = Bind<NetDvrPlayBackControlV40Delegate>("NET_DVR_PlayBackControl_V40");
            _stopPlayBack = Bind<NetDvrStopPlayBackDelegate>("NET_DVR_StopPlayBack");
            _getFileByTimeV40 = Bind<NetDvrGetFileByTimeV40Delegate>("NET_DVR_GetFileByTime_V40");
            _getFileByTime = Bind<NetDvrGetFileByTimeDelegate>("NET_DVR_GetFileByTime");
            _getDownloadPos = Bind<NetDvrGetDownloadPosDelegate>("NET_DVR_GetDownloadPos");
            _stopGetFile = Bind<NetDvrStopGetFileDelegate>("NET_DVR_StopGetFile");

            if (_init is null || _loginV30 is null || _logout is null || _realPlayV40 is null || _stopRealPlay is null)
            {
                errorMessage = "載入的 HCNetSDK.dll 缺少必要匯出函式，請確認為海康官方 Windows x64 版本。";
                return false;
            }

            // Tell HCNetSDK where HCNetSDKCom\ and OpenSSL DLLs live before NET_DVR_Init()
            if (setSdkInitCfg is not null && !string.IsNullOrWhiteSpace(foundDir))
            {
                ConfigureSdkPaths(setSdkInitCfg, foundDir);
            }

            if (!_init())
            {
                errorMessage = $"HCNetSDK NET_DVR_Init 初始化失敗 (錯誤碼 {GetLastError()})";
                return false;
            }

            _setConnectTime?.Invoke(6000, 1);
            _setReconnect?.Invoke(10000, 1);
            _initialized = true;
            errorMessage = string.Empty;
            return true;
        }
    }

    public static int LoginV30(string host, ushort port, string user, string pass, out NetDvrDeviceInfoV30 info)
    {
        info = new NetDvrDeviceInfoV30 { sSerialNumber = new byte[48] };
        return _loginV30 is not null ? _loginV30(host, port, user, pass, ref info) : -1;
    }

    public static void Logout(int userId)
    {
        try
        {
            if (userId >= 0) _logout?.Invoke(userId);
        }
        catch { }
    }

    public static bool SupportsOpenEzviz => _createOpenEzvizUser is not null && _deleteOpenEzvizUser is not null;

    /// <summary>
    /// Injects (or clears when accessToken is null) cloud-provisioned Hikvision EZVIZ / Hik-Connect credentials
    /// in memory only (never written to plaintext config files).
    /// </summary>
    public static void SetCloudProvisionedEzviz(string? accessToken, string? serverAddress = null, string? appId = null)
    {
        lock (SyncLock)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                _cloudEzvizAccessToken = null;
                _cloudEzvizServerAddress = null;
                _cloudEzvizAppId = null;
            }
            else
            {
                _cloudEzvizAccessToken = accessToken.Trim();
                _cloudEzvizServerAddress = string.IsNullOrWhiteSpace(serverAddress) ? null : serverAddress.Trim();
                _cloudEzvizAppId = string.IsNullOrWhiteSpace(appId) ? null : appId.Trim();
            }
        }
    }

    public static (string? AccessToken, string? ServerAddress, string? AppId) GetCloudProvisionedEzviz()
    {
        lock (SyncLock)
            return (_cloudEzvizAccessToken, _cloudEzvizServerAddress, _cloudEzvizAppId);
    }

    public static int CreateOpenEzvizUser(
        string serverAddress,
        ushort port,
        string deviceSerial,
        string accessToken,
        string? appId,
        out NetDvrDeviceInfoV40 info)
    {
        info = new NetDvrDeviceInfoV40
        {
            struDeviceV30 = new NetDvrDeviceInfoV30 { sSerialNumber = new byte[48] },
            byRes2 = new byte[238]
        };

        if (_createOpenEzvizUser is null)
            return -1;

        var loginInfo = new NetDvrOpenEzvizUserLoginInfo
        {
            sEzvizServerAddress = ToFixedAscii(string.IsNullOrWhiteSpace(serverAddress) ? "open.ys7.com" : serverAddress.Trim(), 129),
            byRes1 = new byte[3],
            wPort = port > 0 ? port : (ushort)443,
            byRes2 = new byte[2],
            sUrl = ToFixedAscii("/api/device/transmission", 64),
            sAccessToken = ToFixedAscii(accessToken.Trim(), 128),
            sDeviceID = ToFixedAscii(deviceSerial.Trim().ToUpperInvariant(), 32),
            sClientType = ToFixedAscii("0", 32),
            sFeatureCode = ToFixedAscii("12345678901234567890123456789012", 64),
            sOsVersion = ToFixedAscii("0", 32),
            sNetType = ToFixedAscii("WIFI", 32),
            sSdkVersion = ToFixedAscii("v.6.1.9", 32),
            sAppID = ToFixedAscii(string.IsNullOrWhiteSpace(appId) ? "OmniWatch" : appId.Trim(), 64),
            byRes3 = new byte[512]
        };

        return _createOpenEzvizUser(ref loginInfo, ref info);
    }

    public static void DeleteOpenEzvizUser(int userId)
    {
        try
        {
            if (userId >= 0) _deleteOpenEzvizUser?.Invoke(userId);
        }
        catch { }
    }

    private static byte[] ToFixedAscii(string value, int size)
    {
        var buf = new byte[size];
        if (!string.IsNullOrEmpty(value))
        {
            var src = System.Text.Encoding.ASCII.GetBytes(value);
            Array.Copy(src, buf, Math.Min(src.Length, size - 1));
        }
        return buf;
    }

    public static int RealPlayV40(int userId, int channel, uint streamType, RealDataCallBack callback)
    {
        if (_realPlayV40 is null) return -1;
        var info = new NetDvrPreviewInfo
        {
            lChannel = channel,
            dwStreamType = streamType,
            dwLinkMode = 0, // TCP
            hPlayWnd = IntPtr.Zero,
            bBlocked = 1,
            byStreamID = new byte[32],
            byRes = new byte[215]
        };
        return _realPlayV40(userId, ref info, callback, IntPtr.Zero);
    }

    public static void StopRealPlay(int handle)
    {
        try
        {
            if (handle >= 0) _stopRealPlay?.Invoke(handle);
        }
        catch { }
    }

    public static int StartPlayBackByTime(
        int userId, int channel, uint streamType, DateTime startLocal, DateTime endLocal, RealDataCallBack callback)
    {
        if (_playBackByTimeV40 is null || _setPlayDataCallBackV40 is null || _playBackControlV40 is null)
            return -1;

        var para = new NetDvrVodPara
        {
            dwSize = (uint)Marshal.SizeOf<NetDvrVodPara>(),
            struIDInfo = new NetDvrStreamInfo
            {
                dwSize = (uint)Marshal.SizeOf<NetDvrStreamInfo>(),
                byID = new byte[32],
                dwChannel = (uint)channel,
                byRes = new byte[32]
            },
            struBeginTime = ToNetDvrTime(startLocal),
            struEndTime = ToNetDvrTime(endLocal),
            hWnd = IntPtr.Zero,
            byStreamType = (byte)streamType,
            byRes2 = new byte[19]
        };

        int handle = _playBackByTimeV40(userId, ref para);
        if (handle < 0)
            return -1;

        if (!_setPlayDataCallBackV40(handle, callback, IntPtr.Zero))
        {
            StopPlayBack(handle);
            return -1;
        }

        uint outLen = 0;
        if (!_playBackControlV40(handle, NetDvrPlayStart, IntPtr.Zero, 0, IntPtr.Zero, ref outLen))
        {
            StopPlayBack(handle);
            return -1;
        }

        return handle;
    }

    public static void StopPlayBack(int handle)
    {
        try
        {
            if (handle >= 0) _stopPlayBack?.Invoke(handle);
        }
        catch { }
    }

    public static bool SupportsDownloadByTime =>
        (_getFileByTimeV40 is not null || _getFileByTime is not null) &&
        _playBackControlV40 is not null &&
        _getDownloadPos is not null &&
        _stopGetFile is not null;

    public static int StartDownloadByTime(
        int userId, int channel, uint streamType, DateTime startLocal, DateTime endLocal, string savedFilePath)
    {
        if (!SupportsDownloadByTime)
            return -1;

        int handle = -1;
        if (_getFileByTimeV40 is not null)
        {
            var cond = new NetDvrPlayCond
            {
                dwChannel = (uint)channel,
                struStartTime = ToNetDvrTime(startLocal),
                struStopTime = ToNetDvrTime(endLocal),
                byDrawFrame = 0,
                byStreamType = (byte)streamType,
                byStreamID = new byte[32],
                byCourseFile = 0,
                byDownload = 1,
                byOptimalStreamType = 0,
                byVODFileType = 0, // PS container (universal across all Hikvision models)
                byRes = new byte[26]
            };
            handle = _getFileByTimeV40(userId, savedFilePath, ref cond);
            if (handle < 0 && streamType == 1)
            {
                cond.byStreamType = 0;
                handle = _getFileByTimeV40(userId, savedFilePath, ref cond);
            }
        }

        if (handle < 0 && _getFileByTime is not null)
        {
            var start = ToNetDvrTime(startLocal);
            var stop = ToNetDvrTime(endLocal);
            handle = _getFileByTime(userId, channel, ref start, ref stop, savedFilePath);
        }

        if (handle < 0)
            return -1;

        uint outLen = 0;
        if (!_playBackControlV40!(handle, NetDvrPlayStart, IntPtr.Zero, 0, IntPtr.Zero, ref outLen))
        {
            StopDownload(handle);
            return -1;
        }

        return handle;
    }

    public static int GetDownloadPos(int handle)
    {
        try
        {
            return handle >= 0 && _getDownloadPos is not null ? _getDownloadPos(handle) : -1;
        }
        catch
        {
            return -1;
        }
    }

    public static void StopDownload(int handle)
    {
        try
        {
            if (handle >= 0) _stopGetFile?.Invoke(handle);
        }
        catch { }
    }

    public static uint GetLastError()
    {
        try { return _getLastError?.Invoke() ?? 0; }
        catch { return 0; }
    }

    public static string FormatError(uint code) => code switch
    {
        1 => "帳號或密碼錯誤 (1)",
        2 => "權限不足 (2)",
        7 => "無法連線至海康主機 8000 埠 (7)",
        8 => "傳送資料失敗 (8)",
        9 => "接收資料逾時 (9)",
        10 => "操作逾時 (10)",
        17 => "通道號無效或未啟用 (17)",
        29 => "設備操作失敗 (29)",
        47 => "使用者不存在 (47)",
        152 => "此時間區段查無錄影檔案 (152)",
        153 => "帳號已遭主機鎖定 (153，密碼錯誤過多，請稍候 30 分鐘或重開 NVR)",
        2189 => "螢石雲／Hik-Connect AccessToken 或安全金鑰無效 (2189)",
        _ => $"HCNetSDK 錯誤碼 {code}"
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

    private static NetDvrTime ToNetDvrTime(DateTime dt) => new()
    {
        dwYear = (uint)dt.Year,
        dwMonth = (uint)dt.Month,
        dwDay = (uint)dt.Day,
        dwHour = (uint)dt.Hour,
        dwMinute = (uint)dt.Minute,
        dwSecond = (uint)dt.Second
    };

    private static void ConfigureSdkPaths(NetDvrSetSdkInitCfgDelegate setSdkInitCfg, string sdkDir)
    {
        try
        {
            // NET_SDK_INIT_CFG_SDK_PATH = 2 (directory containing HCNetSDKCom\)
            var pathBytes = System.Text.Encoding.Default.GetBytes(sdkDir);
            var localPath = new NetDvrLocalSdkPath
            {
                sPath = new byte[256],
                byRes = new byte[128]
            };
            Array.Copy(pathBytes, localPath.sPath, Math.Min(pathBytes.Length, 255));
            var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<NetDvrLocalSdkPath>());
            try
            {
                Marshal.StructureToPtr(localPath, ptr, false);
                setSdkInitCfg(2, ptr);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            // NET_SDK_INIT_CFG_LIBEAY_PATH = 3, NET_SDK_INIT_CFG_SSLEAY_PATH = 4
            var crypto = Path.Combine(sdkDir, "libcrypto-1_1-x64.dll");
            if (File.Exists(crypto))
            {
                var p = Marshal.StringToHGlobalAnsi(crypto);
                try { setSdkInitCfg(3, p); } finally { Marshal.FreeHGlobal(p); }
            }

            var ssl = Path.Combine(sdkDir, "libssl-1_1-x64.dll");
            if (File.Exists(ssl))
            {
                var p = Marshal.StringToHGlobalAnsi(ssl);
                try { setSdkInitCfg(4, p); } finally { Marshal.FreeHGlobal(p); }
            }
        }
        catch
        {
        }
    }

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
            return Path.Combine(envDataDir.Trim(), "hikvision");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OmniWatch",
            "hikvision");
    }

    /// <summary>
    /// Lightweight file-system probe to check whether Hikvision HCNetSDK.dll is present in any
    /// supported SDK directory without loading or initializing native libraries on the UI thread.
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

        foreach (var dir in GetSearchDirectories())
        {
            if (File.Exists(Path.Combine(dir, "HCNetSDK.dll")))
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

        AddDir(Environment.GetEnvironmentVariable(SdkDirEnvVar));
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(exeDir))
        {
            AddDir(Path.Combine(exeDir, "hikvision"));
            AddDir(exeDir);
        }
        AddDir(Path.Combine(AppContext.BaseDirectory, "hikvision"));
        AddDir(Path.Combine(AppContext.BaseDirectory, "Native", "hikvision-win-x64"));
        AddDir(AppContext.BaseDirectory);

        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envDataDir))
            AddDir(Path.Combine(envDataDir, "hikvision"));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmniWatch", "hikvision"));
        return dirs;
    }

    private static bool TryLoadSdk(out IntPtr handle, out string? loadedDir)
    {
        foreach (var dir in GetSearchDirectories())
        {
            var dllPath = Path.Combine(dir, "HCNetSDK.dll");
            if (!File.Exists(dllPath))
                continue;

            try
            {
                // Register directory + HCNetSDKCom so dependent DLLs (HCCore.dll, hpr.dll, OpenSSL, etc.) resolve cleanly
                SetDefaultDllDirectories(0x00001000); // LOAD_LIBRARY_SEARCH_DEFAULT_DIRS
                AddDllDirectory(dir);
                var comDir = Path.Combine(dir, "HCNetSDKCom");
                if (Directory.Exists(comDir))
                    AddDllDirectory(comDir);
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

        handle = IntPtr.Zero;
        loadedDir = null;
        return false;
    }
}
