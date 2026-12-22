using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmniWatch.AI.Models;
using OmniWatch.AI.Services;
using OmniWatch.AI.Storage;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;
using OmniWatch.Core.Services;
using OmniWatch.Media;
using OmniWatch.Protocols.Dahua;
using OmniWatch.Protocols.Hikvision;
using OmniWatch.Protocols.ICatch;
using OmniWatch.Protocols.Licensing;
using OmniWatch.Protocols.OmniTunnel;
using OmniWatch.Protocols.Onvif;
using OmniWatch.Protocols.Tutk;
using OmniWatch.Protocols.Vendors;
using OmniWatch.Tunnel;

namespace OmniWatch.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxSlots = 36;

    private readonly AppConfigStore _configStore;
    private readonly OmniWatchConfig _config;
    private readonly MultiDvrStreamCoordinator _coordinator;
    private readonly LiveAudioPlaybackEngine _audioEngine = new();
    private readonly EventDatabase _eventDb = new();
    private readonly AiAnalyticsEngine _aiEngine;
    private readonly CloudLicenseClient _cloudLicenseClient = new();

    public EventDatabase EventDatabase => _eventDb;
    public AiAnalyticsEngine AiEngine => _aiEngine;
    public CloudLicenseClient CloudLicense => _cloudLicenseClient;
    public string? ConfiguredLicenseApiUrl => _config.LicenseApiUrl;
    public string? ConfiguredLicenseActivationCode => _config.LicenseActivationCode;
    public bool PreferHardwareDecode => _config.PreferHardwareDecode;
    public string? ConfiguredAiModelsDirectory => _config.AiModelsDirectory;
    public bool WasFullScreenOnLastClose => _config.WasFullScreenOnLastClose;
    public bool WasMaximizedOnLastClose => _config.WasMaximizedOnLastClose;

    public void SetLastMaximizedState(bool isMaximized)
    {
        if (_config.WasMaximizedOnLastClose == isMaximized)
            return;
        _config.WasMaximizedOnLastClose = isMaximized;
        SaveConfigSafe();
    }

    public RemotePlaybackAiScanner CreateRemoteAiScanner() =>
        new(_aiEngine, CreateProtocolClient);

    private GridLayoutMode _layoutBeforeZoom = GridLayoutMode.Quad2x2;
    private int _zoomedSlotIndex = -1;
    private int _audioSlotIndex = -1;

    private string? _activeSourceEndpointId;
    private string? _activeSourcePresetId;
    private readonly (string? EndpointId, int ChannelIndex)[] _savedSlotsSnapshot = new (string?, int)[MaxSlots];
    private long _playbackRequestUnix = -1;
    private long _lastObservedPlaybackUnix = -1;
    private bool _isSyncingPlaybackTime;
    private CancellationTokenSource? _playbackTransportCts;

    public IReadOnlyList<string> HourOptions { get; } = Enumerable.Range(0, 24).Select(i => i.ToString("D2")).ToArray();
    public IReadOnlyList<string> MinuteSecondOptions { get; } = Enumerable.Range(0, 60).Select(i => i.ToString("D2")).ToArray();

    public ObservableCollection<DvrEndpointItemViewModel> Endpoints { get; } = [];
    public ObservableCollection<LayoutPreset> Presets { get; } = [];
    public ObservableCollection<VideoSlotViewModel> AllSlots { get; } = [];

    [ObservableProperty] private GridLayoutMode _currentLayout = GridLayoutMode.Quad2x2;
    [ObservableProperty] private LayoutPreset? _selectedPreset;
    [ObservableProperty] private int _selectedSlotIndex;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isZoomedSingleView;
    [ObservableProperty] private bool _isFullScreen;
    [ObservableProperty] private bool _isFullScreenSidebarVisible;
    [ObservableProperty] private bool _isFullScreenTopBarVisible;
    [ObservableProperty] private bool _allowDragReorder = true;
    [ObservableProperty] private bool _autoPlayOnStartup = true;
    [ObservableProperty] private bool _showOverlayInfo = false;
    [ObservableProperty] private bool _enableAudioNoiseReduction = true;
    [ObservableProperty] private bool _autoCheckUpdatesOnStartup = true;
    [ObservableProperty] private bool _hasAvailableUpdate;
    [ObservableProperty] private string _availableUpdateBadgeText = string.Empty;
    [ObservableProperty] private bool _enableAiDetection;
    [ObservableProperty] private bool _enableAiAutoRecord;
    [ObservableProperty] private string _aiStatusText = "AI：待命";
    [ObservableProperty] private bool _isPlaybackMode;
    [ObservableProperty] private bool _isPlaybackPaused;
    [ObservableProperty] private int _playbackSpeedMultiplier = 1;
    [ObservableProperty] private DateTime? _playbackDate = DateTime.Today;
    [ObservableProperty] private string _playbackTimeText = DateTime.Now.AddMinutes(-10).ToString("HH:mm:ss");
    [ObservableProperty] private int _playbackHour = DateTime.Now.AddMinutes(-10).Hour;
    [ObservableProperty] private int _playbackMinute = DateTime.Now.AddMinutes(-10).Minute;
    [ObservableProperty] private int _playbackSecond = DateTime.Now.AddMinutes(-10).Second;
    [ObservableProperty] private string _currentPlaybackClockText = "--:--:--";
    [ObservableProperty] private VideoStretchMode _stretchMode = VideoStretchMode.Fill;
    [ObservableProperty] private UiFontScale _fontScale = UiFontScale.Medium;
    [ObservableProperty] private SidebarDockPosition _sidebarPosition = SidebarDockPosition.Right;
    [ObservableProperty] private string _activeSiteBanner = "未選擇站點";
    [ObservableProperty] private string _engineStatusText = string.Empty;
    [ObservableProperty] private string _activityStatusText = "就緒 — 雙擊左側站點快速開啟，或點選通道自由混排";
    [ObservableProperty] private bool _isFfmpegReady;
    [ObservableProperty] private bool _hasUnsavedLayoutChanges;
    [ObservableProperty] private string _saveLayoutButtonText = "💾 儲存位置";
    [ObservableProperty] private string _saveLayoutButtonToolTip = "儲存目前調整後的畫面位置配置";
    [ObservableProperty] private bool _isRemoteBackupRunning;
    [ObservableProperty] private double _remoteBackupPercent;
    [ObservableProperty] private bool _isRemoteBackupIndeterminate;
    [ObservableProperty] private string _remoteBackupStatusText = string.Empty;

    public AppUpdateInfo? AvailableUpdateInfo { get; private set; }

    public string AppVersionDisplayText =>
        $"v{AppUpdateService.GetCurrentVersionString()}（{(PortableAssetExtractor.IsPortableSingleFile ? "單檔可攜版" : "安裝版")}）";

    private static readonly AppUpdateService SharedUpdateService = new();

    /// <summary>
    /// True when viewing a basic single DVR endpoint and the user has added channels from other DVR endpoints
    /// (saving must prompt for a new multi-site integrated preset name).
    /// </summary>
    public bool RequiresNewPresetNameOnSave =>
        !string.IsNullOrWhiteSpace(_activeSourceEndpointId) &&
        AllSlots.Any(s => s.IsAssigned &&
            !string.IsNullOrWhiteSpace(s.EndpointId) &&
            !string.Equals(s.EndpointId, _activeSourceEndpointId, StringComparison.OrdinalIgnoreCase));

    public string StretchModeButtonText => StretchMode switch
    {
        VideoStretchMode.Fill => "畫面：填滿",
        VideoStretchMode.Uniform => "畫面：等比例",
        VideoStretchMode.UniformToFill => "畫面：滿版裁切",
        _ => "畫面：填滿"
    };

    public string FontScaleButtonText => FontScale switch
    {
        UiFontScale.Small => "字體：小",
        UiFontScale.Medium => "字體：中",
        UiFontScale.Large => "字體：大",
        _ => "字體：小"
    };

    public string SidebarPositionButtonText => SidebarPosition == SidebarDockPosition.Right
        ? "清單：右"
        : "清單：左";

    public string DragLockStatusText => AllowDragReorder ? "🔓 可拖拉調順序" : "🔒 已鎖定順序";
    public string PlaybackToggleButtonText => IsPlaybackMode ? "🔴 返回即時" : "⏪ 遠端回放";
    public string PauseResumeButtonText => IsPlaybackPaused ? "▶ 繼續" : "⏸ 暫停";
    public string RewindButtonText => PlaybackSpeedMultiplier < 0 ? $"⏪ 倒帶 {-PlaybackSpeedMultiplier}x" : "⏪ 倒帶";
    public string FastForwardButtonText => PlaybackSpeedMultiplier > 1 ? $"⏩ 快進 {PlaybackSpeedMultiplier}x" : "⏩ 快進";
    public bool ShowResetNormalSpeedButton => PlaybackSpeedMultiplier != 1;

    public IBrush PauseButtonBackground => IsPlaybackPaused
        ? new SolidColorBrush(Color.Parse("#D97706"))
        : new SolidColorBrush(Color.Parse("#162032"));
    public IBrush PauseButtonBorder => IsPlaybackPaused
        ? new SolidColorBrush(Color.Parse("#FCD34D"))
        : new SolidColorBrush(Color.Parse("#25344D"));

    public IBrush RewindButtonBackground => PlaybackSpeedMultiplier < 0
        ? new SolidColorBrush(Color.Parse("#C2410C"))
        : new SolidColorBrush(Color.Parse("#162032"));
    public IBrush RewindButtonBorder => PlaybackSpeedMultiplier < 0
        ? new SolidColorBrush(Color.Parse("#FDBA74"))
        : new SolidColorBrush(Color.Parse("#25344D"));

    public IBrush FastForwardButtonBackground => PlaybackSpeedMultiplier > 1
        ? new SolidColorBrush(Color.Parse("#0369A1"))
        : new SolidColorBrush(Color.Parse("#162032"));
    public IBrush FastForwardButtonBorder => PlaybackSpeedMultiplier > 1
        ? new SolidColorBrush(Color.Parse("#38BDF8"))
        : new SolidColorBrush(Color.Parse("#25344D"));

    public string FullScreenButtonText => IsFullScreen ? "✕ 退出全螢幕" : "⛶ 全螢幕";
    public bool ShowChrome => !IsFullScreen;
    public bool ShowTopBar => !IsFullScreen || IsFullScreenTopBarVisible;
    public bool ShowSidebar => !IsFullScreen || IsFullScreenSidebarVisible;
    public bool ShowPlaybackBar => IsPlaybackMode && (!IsFullScreen || IsFullScreenTopBarVisible);

    public string SnapshotDirectory => !string.IsNullOrWhiteSpace(_config.SnapshotDirectory)
        ? _config.SnapshotDirectory
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OmniWatch", "Snapshots");

    public string RecordDirectory => !string.IsNullOrWhiteSpace(_config.RecordDirectory)
        ? _config.RecordDirectory
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OmniWatch", "Records");

    public string AiRecordDirectory => Path.Combine(RecordDirectory, "AI_Events");

    public event Action? LayoutVisualChanged;
    public event Action<bool>? FullScreenChanged;
    public event Action<SidebarDockPosition>? SidebarPositionChanged;

    public MainWindowViewModel()
    {
        _configStore = new AppConfigStore();
        _config = _configStore.Load();

        StretchMode = _config.StretchMode;
        AutoPlayOnStartup = _config.AutoPlayOnStartup;
        ShowOverlayInfo = _config.ShowOverlayInfo;
        EnableAudioNoiseReduction = _config.EnableAudioNoiseReduction;
        AutoCheckUpdatesOnStartup = _config.AutoCheckUpdatesOnStartup;
        _audioEngine.NoiseReductionEnabled = EnableAudioNoiseReduction;
        FontScale = _config.FontScale;
        SidebarPosition = _config.SidebarPosition;
        App.ApplyFontScale(FontScale);

        IsFfmpegReady = FFmpegBootstrap.TryInitialize(_config.FfmpegDirectory);
        EngineStatusText = FFmpegBootstrap.StatusMessage;
        TutkNativeLibrary.ConfigureLicenseKey(_config.TutkLicenseKey);
        _cloudLicenseClient.Configure(_config.LicenseApiUrl, _config.LicenseActivationCode);
        _cloudLicenseClient.LicenseStateChanged += res =>
            Dispatcher.UIThread.Post(() => ActivityStatusText = res.Message);

        _coordinator = new MultiDvrStreamCoordinator(CreateProtocolClient);
        _coordinator.VideoFrameReceived += OnVideoFrameReceived;
        _coordinator.AudioFrameReceived += OnAudioFrameReceived;
        _coordinator.StatusChanged += OnStreamStatusChanged;
        _audioEngine.DiagnosticStatusChanged += msg =>
            Dispatcher.UIThread.Post(() => ActivityStatusText = msg);

        _aiEngine = new AiAnalyticsEngine(_eventDb)
        {
            ConfidenceThreshold = _config.AiConfidenceThreshold
        };
        _aiEngine.FrameAnalyzed += OnAiFrameAnalyzed;
        _aiEngine.EventRecorded += OnAiEventRecorded;

        var initialStretch = ToAvaloniaStretch(StretchMode);
        for (var i = 0; i < MaxSlots; i++)
        {
            var slot = new VideoSlotViewModel(i, _config.PreferHardwareDecode, initialStretch, ShowOverlayInfo)
            {
                ShouldSampleForAi = (epId, ch) => _aiEngine.ShouldSampleChannel(epId, ch),
                SubmitFrameForAi = (epId, epName, ch, bgra, w, h, ts) =>
                    _aiEngine.EnqueueFrame(new FrameAnalysisRequest(epId, epName, ch, bgra, w, h, ts))
            };
            slot.PlaybackTimestampObserved += OnSlotPlaybackTimestampObserved;
            slot.AutoRecordingCompleted += OnAutoRecordingCompleted;
            if (i == 0) slot.IsSelected = true;
            AllSlots.Add(slot);
        }

        ReloadFromConfig();

        if (_config.EnableAiDetection)
            EnableAiDetection = true;
        if (_config.EnableAiAutoRecord)
            EnableAiAutoRecord = true;

        if (AutoCheckUpdatesOnStartup)
            _ = CheckForUpdateInBackgroundAsync();
    }

    partial void OnStretchModeChanged(VideoStretchMode value)
    {
        var stretch = ToAvaloniaStretch(value);
        foreach (var slot in AllSlots)
            slot.ImageStretch = stretch;

        _config.StretchMode = value;
        SaveConfigSafe();
        OnPropertyChanged(nameof(StretchModeButtonText));
    }

    partial void OnShowOverlayInfoChanged(bool value)
    {
        foreach (var slot in AllSlots)
            slot.ShowOverlayInfo = value;

        _config.ShowOverlayInfo = value;
        SaveConfigSafe();
    }

    partial void OnAutoCheckUpdatesOnStartupChanged(bool value)
    {
        _config.AutoCheckUpdatesOnStartup = value;
        SaveConfigSafe();
    }

    public void SaveConfigNow() => SaveConfigSafe();

    public void SkipUpdateVersion(string version)
    {
        _config.SkippedUpdateVersion = version;
        SaveConfigSafe();
        HasAvailableUpdate = false;
        AvailableUpdateBadgeText = string.Empty;
        ActivityStatusText = $"已略過版本 v{version} 的更新提醒（之後有更新版本時仍會通知）。";
    }

    public async Task<AppUpdateInfo> CheckForUpdateAsync(bool silent = false, CancellationToken ct = default)
    {
        var info = await SharedUpdateService
            .CheckForUpdateAsync(PortableAssetExtractor.IsPortableSingleFile, ct: ct)
            .ConfigureAwait(false);

        bool skipped = silent &&
                       !string.IsNullOrWhiteSpace(_config.SkippedUpdateVersion) &&
                       string.Equals(_config.SkippedUpdateVersion, info.LatestVersion, StringComparison.OrdinalIgnoreCase);

        Dispatcher.UIThread.Post(() =>
        {
            if (info.IsUpdateAvailable && !skipped)
            {
                AvailableUpdateInfo = info;
                HasAvailableUpdate = true;
                AvailableUpdateBadgeText = $"✨ 有新版本 v{info.LatestVersion}";
                if (!silent)
                    ActivityStatusText = $"發現 OmniWatch 新版本 v{info.LatestVersion}（目前 v{info.CurrentVersion}）。";
            }
            else if (!silent)
            {
                if (!info.IsUpdateAvailable)
                {
                    HasAvailableUpdate = false;
                    AvailableUpdateBadgeText = string.Empty;
                }
                ActivityStatusText = $"目前已是最新版本 v{info.CurrentVersion}。";
            }
        });

        return info;
    }

    private async Task CheckForUpdateInBackgroundAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            await CheckForUpdateAsync(silent: true).ConfigureAwait(false);
        }
        catch
        {
            // Never surface transient network errors during silent startup update checks
        }
    }

    partial void OnEnableAudioNoiseReductionChanged(bool value)
    {
        _audioEngine.NoiseReductionEnabled = value;
        foreach (var slot in AllSlots)
            slot.UpdateRecorderNoiseReduction(value);

        _config.EnableAudioNoiseReduction = value;
        SaveConfigSafe();
        ActivityStatusText = value
            ? "已開啟語音降噪（過濾交流哼聲、高頻嘶嘶聲與背景底噪）"
            : "已關閉語音降噪（輸出原始聲音）";
    }

    partial void OnEnableAiDetectionChanged(bool value)
    {
        _config.EnableAiDetection = value;
        SaveConfigSafe();

        if (value)
        {
            if (!_aiEngine.IsInitialized)
            {
                AiStatusText = "AI：模型載入中...";
                ActivityStatusText = "正在初始化 AI 人/車/台灣車牌辨識引擎 (DirectML GPU)...";
                _ = Task.Run(() =>
                {
                    var ok = _aiEngine.TryInitialize(_config.AiModelsDirectory);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ok)
                        {
                            _aiEngine.IsEnabled = EnableAiDetection;
                            AiStatusText = _aiEngine.StatusMessage;
                            ActivityStatusText = $"已啟動 {_aiEngine.StatusMessage}";
                        }
                        else
                        {
                            AiStatusText = "AI：模型未安裝";
                            ActivityStatusText = _aiEngine.StatusMessage;
                            EnableAiDetection = false;
                        }
                    });
                });
            }
            else
            {
                _aiEngine.IsEnabled = true;
                AiStatusText = _aiEngine.StatusMessage;
                ActivityStatusText = $"已開啟 {_aiEngine.StatusMessage}";
            }
        }
        else
        {
            _aiEngine.IsEnabled = false;
            AiStatusText = "AI：已關閉";
            foreach (var slot in AllSlots)
                slot.ClearAiDetections();

            if (EnableAiAutoRecord)
                EnableAiAutoRecord = false;
        }
    }

    partial void OnEnableAiAutoRecordChanged(bool value)
    {
        _config.EnableAiAutoRecord = value;
        SaveConfigSafe();

        if (value && !EnableAiDetection)
            EnableAiDetection = true;

        foreach (var slot in AllSlots)
        {
            slot.KeepPreBuffer = value;
            if (!value)
                slot.StopAiAutoRecord();
        }

        ActivityStatusText = value
            ? $"已開啟 AI 自動錄影（偵測人/車/車牌時自動預錄前 10 秒含聲 MP4 至 {AiRecordDirectory}）"
            : "已關閉 AI 自動事件錄影";

        if (IsPlaying)
            _ = SyncStreamsAsync();
    }

    partial void OnAllowDragReorderChanged(bool value) => OnPropertyChanged(nameof(DragLockStatusText));

    partial void OnFontScaleChanged(UiFontScale value)
    {
        App.ApplyFontScale(value);
        _config.FontScale = value;
        SaveConfigSafe();
        OnPropertyChanged(nameof(FontScaleButtonText));
    }

    partial void OnSidebarPositionChanged(SidebarDockPosition value)
    {
        _config.SidebarPosition = value;
        SaveConfigSafe();
        OnPropertyChanged(nameof(SidebarPositionButtonText));
        SidebarPositionChanged?.Invoke(value);
    }

    partial void OnIsFullScreenChanged(bool value)
    {
        if (!value)
        {
            IsFullScreenSidebarVisible = false;
            IsFullScreenTopBarVisible = false;
        }
        _config.WasFullScreenOnLastClose = value;
        SaveConfigSafe();
        OnPropertyChanged(nameof(ShowChrome));
        OnPropertyChanged(nameof(ShowTopBar));
        OnPropertyChanged(nameof(ShowSidebar));
        OnPropertyChanged(nameof(ShowPlaybackBar));
        OnPropertyChanged(nameof(FullScreenButtonText));
        FullScreenChanged?.Invoke(value);
    }

    partial void OnIsFullScreenSidebarVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSidebar));
    }

    partial void OnIsFullScreenTopBarVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTopBar));
        OnPropertyChanged(nameof(ShowPlaybackBar));
    }

    partial void OnIsPlaybackModeChanged(bool value)
    {
        if (!value)
        {
            StopPlaybackTransportLoop();
            IsPlaybackPaused = false;
            PlaybackSpeedMultiplier = 1;
        }
        OnPropertyChanged(nameof(PlaybackToggleButtonText));
        OnPropertyChanged(nameof(ShowPlaybackBar));
    }

    partial void OnIsPlaybackPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseResumeButtonText));
        OnPropertyChanged(nameof(PauseButtonBackground));
        OnPropertyChanged(nameof(PauseButtonBorder));
    }

    partial void OnPlaybackSpeedMultiplierChanged(int value)
    {
        OnPropertyChanged(nameof(RewindButtonText));
        OnPropertyChanged(nameof(RewindButtonBackground));
        OnPropertyChanged(nameof(RewindButtonBorder));
        OnPropertyChanged(nameof(FastForwardButtonText));
        OnPropertyChanged(nameof(FastForwardButtonBackground));
        OnPropertyChanged(nameof(FastForwardButtonBorder));
        OnPropertyChanged(nameof(ShowResetNormalSpeedButton));
    }

    partial void OnPlaybackHourChanged(int value) => SyncTimeTextFromDropdowns();
    partial void OnPlaybackMinuteChanged(int value) => SyncTimeTextFromDropdowns();
    partial void OnPlaybackSecondChanged(int value) => SyncTimeTextFromDropdowns();

    partial void OnPlaybackTimeTextChanged(string value)
    {
        if (_isSyncingPlaybackTime) return;
        if (TimeSpan.TryParse(value?.Trim(), out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
        {
            _isSyncingPlaybackTime = true;
            PlaybackHour = ts.Hours;
            PlaybackMinute = ts.Minutes;
            PlaybackSecond = ts.Seconds;
            _isSyncingPlaybackTime = false;
        }
    }

    private void SyncTimeTextFromDropdowns()
    {
        if (_isSyncingPlaybackTime) return;
        _isSyncingPlaybackTime = true;
        int h = Math.Clamp(PlaybackHour, 0, 23);
        int m = Math.Clamp(PlaybackMinute, 0, 59);
        int s = Math.Clamp(PlaybackSecond, 0, 59);
        PlaybackTimeText = $"{h:D2}:{m:D2}:{s:D2}";
        _isSyncingPlaybackTime = false;
    }

    partial void OnAutoPlayOnStartupChanged(bool value)
    {
        _config.AutoPlayOnStartup = value;
        SaveConfigSafe();
    }

    private static Stretch ToAvaloniaStretch(VideoStretchMode mode) => mode switch
    {
        VideoStretchMode.Uniform => Stretch.Uniform,
        VideoStretchMode.UniformToFill => Stretch.UniformToFill,
        _ => Stretch.Fill
    };

    private static IDvrStreamClient CreateProtocolClient(DvrProtocolType protocol) =>
        new OmniTunnelStreamClientWrapper(CreateBaseProtocolClient(protocol));

    private static IDvrStreamClient CreateBaseProtocolClient(DvrProtocolType protocol) => protocol switch
    {
        DvrProtocolType.ICatchHttp => new ICatchHttpStreamClient(),
        DvrProtocolType.TutkP2p => new TutkP2pTunnelStreamClient(),
        DvrProtocolType.Hikvision => new HikvisionHybridStreamClient(),
        DvrProtocolType.Dahua => new DahuaHybridStreamClient(),
        DvrProtocolType.XMeye => new XMeyeHybridStreamClient(),
        _ => new RtspFFmpegStreamClient(VendorStreamUrlResolver.ResolveUrlAsync)
    };

    /// <summary>
    /// Smart Dahua client: uses official NetSDK (port 37777) when configured with SDK port and no RTSP port,
    /// OR automatically falls back to port 37777 if RTSP port (e.g. 554) is unreachable while port 37777 is configured.
    /// </summary>
    private sealed class DahuaHybridStreamClient : IDvrStreamClient, IDvrHighSpeedBackupClient
    {
        private readonly DahuaSdkStreamClient _sdkClient = new();
        private readonly RtspFFmpegStreamClient _rtspClient = new(VendorStreamUrlResolver.ResolveUrlAsync);

        public async Task StreamAsync(
            DvrEndpoint endpoint,
            IReadOnlyCollection<int> channelIndices,
            IReadOnlyCollection<int> audioChannelIndices,
            StreamQualityProfile quality,
            Action<EncodedVideoFrame> onVideoFrame,
            Action<EncodedAudioFrame>? onAudioFrame,
            Action<StreamStatusUpdate>? onStatus,
            CancellationToken cancellationToken,
            long playbackStartUnix = -1,
            long playbackEndUnix = -1)
        {
            bool hasSdkPort =
                endpoint.Port is > 0 and not (80 or 443 or 554) &&
                string.IsNullOrWhiteSpace(endpoint.RtspMainUrlTemplate);

            if (hasSdkPort)
            {
                if (DahuaSdkNative.EnsureInitialized(out var sdkErr))
                {
                    try
                    {
                        await _sdkClient.StreamAsync(
                            endpoint, channelIndices, audioChannelIndices, quality,
                            onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                            playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex) when (ex is not UnauthorizedAccessException && !cancellationToken.IsCancellationRequested && endpoint.RtspPort.HasValue)
                    {
                        // Native SDK failed while an explicit RTSP port exists -> fall back to RTSP
                    }
                }
                else
                {
                    var rtspPort = endpoint.RtspPort ?? 554;
                    if (!await IsTcpPortReachableAsync(endpoint.Host, rtspPort, cancellationToken).ConfigureAwait(false))
                        throw new InvalidOperationException(sdkErr);
                }
            }

            await _rtspClient.StreamAsync(
                endpoint, channelIndices, audioChannelIndices, quality,
                onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
        }

        public async Task<bool> TryHighSpeedBackupAsync(
            DvrEndpoint endpoint,
            int channelIndex,
            StreamQualityProfile quality,
            long startUnix,
            long endUnix,
            bool includeAudio,
            Action<EncodedVideoFrame> onVideoFrame,
            Action<EncodedAudioFrame>? onAudioFrame,
            Action<double, long, string>? onNativeProgress,
            CancellationToken cancellationToken)
        {
            bool hasSdkPort =
                endpoint.Port is > 0 and not (80 or 443 or 554) &&
                string.IsNullOrWhiteSpace(endpoint.RtspMainUrlTemplate);

            if (hasSdkPort && DahuaSdkNative.EnsureInitialized(out _))
            {
                if (await _sdkClient.TryHighSpeedBackupAsync(
                    endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                    onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false))
                    return true;
            }

            if (endpoint.RtspPort.HasValue || !hasSdkPort)
            {
                return await _rtspClient.TryHighSpeedBackupAsync(
                    endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                    onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }

        private static async Task<bool> IsTcpPortReachableAsync(string host, int port, CancellationToken ct)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _sdkClient.DisposeAsync();
            await _rtspClient.DisposeAsync();
        }
    }

    /// <summary>
    /// Smart Hikvision client: automatically uses official HCNetSDK (port 8000) when endpoint is configured
    /// with an SDK port (e.g. 8000) and HCNetSDK.dll is installed; uses standard RTSP/ISAPI otherwise.
    /// </summary>
    private sealed class HikvisionHybridStreamClient : IDvrStreamClient, IDvrHighSpeedBackupClient
    {
        private readonly HikvisionSdkStreamClient _sdkClient = new();
        private readonly RtspFFmpegStreamClient _rtspClient = new(VendorStreamUrlResolver.ResolveUrlAsync);

        public async Task StreamAsync(
            DvrEndpoint endpoint,
            IReadOnlyCollection<int> channelIndices,
            IReadOnlyCollection<int> audioChannelIndices,
            StreamQualityProfile quality,
            Action<EncodedVideoFrame> onVideoFrame,
            Action<EncodedAudioFrame>? onAudioFrame,
            Action<StreamStatusUpdate>? onStatus,
            CancellationToken cancellationToken,
            long playbackStartUnix = -1,
            long playbackEndUnix = -1)
        {
            if (endpoint.IsHikvisionEzvizSerial)
            {
                if (!HikvisionSdkNative.EnsureInitialized(out var ezErr))
                    throw new NotSupportedException(ezErr);

                await _sdkClient.StreamAsync(
                    endpoint, channelIndices, audioChannelIndices, quality,
                    onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                    playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
                return;
            }

            bool hasSdkPort =
                endpoint.Port is > 0 and not (80 or 443 or 554) &&
                string.IsNullOrWhiteSpace(endpoint.RtspMainUrlTemplate);

            if (hasSdkPort)
            {
                if (HikvisionSdkNative.EnsureInitialized(out var sdkErr))
                {
                    try
                    {
                        await _sdkClient.StreamAsync(
                            endpoint, channelIndices, audioChannelIndices, quality,
                            onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                            playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex) when (ex is not UnauthorizedAccessException && !cancellationToken.IsCancellationRequested && endpoint.RtspPort.HasValue)
                    {
                        // Native SDK failed while an explicit RTSP port exists -> fall back to RTSP
                    }
                }
                else
                {
                    var rtspPort = endpoint.RtspPort ?? 554;
                    if (!await IsTcpPortReachableAsync(endpoint.Host, rtspPort, cancellationToken).ConfigureAwait(false))
                        throw new InvalidOperationException(sdkErr);
                }
            }

            await _rtspClient.StreamAsync(
                endpoint, channelIndices, audioChannelIndices, quality,
                onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
        }

        public async Task<bool> TryHighSpeedBackupAsync(
            DvrEndpoint endpoint,
            int channelIndex,
            StreamQualityProfile quality,
            long startUnix,
            long endUnix,
            bool includeAudio,
            Action<EncodedVideoFrame> onVideoFrame,
            Action<EncodedAudioFrame>? onAudioFrame,
            Action<double, long, string>? onNativeProgress,
            CancellationToken cancellationToken)
        {
            if (endpoint.IsHikvisionEzvizSerial)
            {
                if (!HikvisionSdkNative.EnsureInitialized(out _))
                    return false;
                return await _sdkClient.TryHighSpeedBackupAsync(
                    endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                    onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false);
            }

            bool hasSdkPort =
                endpoint.Port is > 0 and not (80 or 443 or 554) &&
                string.IsNullOrWhiteSpace(endpoint.RtspMainUrlTemplate);

            if (hasSdkPort && HikvisionSdkNative.EnsureInitialized(out _))
            {
                if (await _sdkClient.TryHighSpeedBackupAsync(
                    endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                    onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false))
                    return true;
            }

            if (endpoint.RtspPort.HasValue || !hasSdkPort)
            {
                return await _rtspClient.TryHighSpeedBackupAsync(
                    endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                    onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }

        private static async Task<bool> IsTcpPortReachableAsync(string host, int port, CancellationToken ct)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _sdkClient.DisposeAsync();
            await _rtspClient.DisposeAsync();
        }
    }

    /// <summary>
    /// Routes XMeye / iCSee playback via pure-C# native DVRIP (TCP 34567), and for live streams automatically uses
    /// pure-C# TCP 34567 (OPMonitor, zero SDK DLL required) when Port=34567 is configured or RTSP 554 is unreachable.
    /// </summary>
    private sealed class XMeyeHybridStreamClient : IDvrStreamClient, IDvrHighSpeedBackupClient
    {
        private readonly RtspFFmpegStreamClient _liveClient = new(VendorStreamUrlResolver.ResolveUrlAsync);
        private readonly XMeyeDvripPlaybackClient _dvripClient = new();

        public Task<bool> TryHighSpeedBackupAsync(
            DvrEndpoint endpoint,
            int channelIndex,
            StreamQualityProfile quality,
            long startUnix,
            long endUnix,
            bool includeAudio,
            Action<EncodedVideoFrame> onVideoFrame,
            Action<EncodedAudioFrame>? onAudioFrame,
            Action<double, long, string>? onNativeProgress,
            CancellationToken cancellationToken)
        {
            return _dvripClient.TryHighSpeedBackupAsync(
                endpoint, channelIndex, quality, startUnix, endUnix, includeAudio,
                onVideoFrame, onAudioFrame, onNativeProgress, cancellationToken);
        }

        public async Task StreamAsync(
            DvrEndpoint endpoint,
            IReadOnlyCollection<int> channelIndices,
            IReadOnlyCollection<int> audioChannelIndices,
            StreamQualityProfile quality,
            Action<EncodedVideoFrame> onVideoFrame,
            Action<EncodedAudioFrame>? onAudioFrame,
            Action<StreamStatusUpdate>? onStatus,
            CancellationToken cancellationToken,
            long playbackStartUnix = -1,
            long playbackEndUnix = -1)
        {
            // Remote recording playback always uses pure-C# TCP 34567 DVRIP
            if (playbackStartUnix > 0)
            {
                await _dvripClient.StreamAsync(
                    endpoint, channelIndices, audioChannelIndices, quality,
                    onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                    playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
                return;
            }

            bool hasDvripPort =
                endpoint.Port is > 0 and not (80 or 443 or 554) &&
                string.IsNullOrWhiteSpace(endpoint.RtspMainUrlTemplate);

            // Pure-C# TCP 34567 live view whenever user sets DVRIP port (e.g. 34567) without explicit RTSP port,
            // or when explicit RTSP port is unreachable.
            if (hasDvripPort)
            {
                if (!endpoint.RtspPort.HasValue ||
                    !await IsTcpPortReachableAsync(endpoint.Host, endpoint.RtspPort.Value, cancellationToken).ConfigureAwait(false))
                {
                    await _dvripClient.StreamAsync(
                        endpoint, channelIndices, audioChannelIndices, quality,
                        onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                        playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
                    return;
                }
            }

            await _liveClient.StreamAsync(
                endpoint, channelIndices, audioChannelIndices, quality,
                onVideoFrame, onAudioFrame, onStatus, cancellationToken,
                playbackStartUnix, playbackEndUnix).ConfigureAwait(false);
        }

        private static async Task<bool> IsTcpPortReachableAsync(string host, int port, CancellationToken ct)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _liveClient.DisposeAsync();
            await _dvripClient.DisposeAsync();
        }
    }

    public async Task InitializeStartupPlaybackAsync()
    {
        if (_config.WasFullScreenOnLastClose)
        {
            IsFullScreen = true;
        }

        // Non-blocking background cloud license check & dynamic TUTK key provisioning (when official API is configured)
        if (_cloudLicenseClient.IsConfigured)
        {
            _ = Task.Run(() => _cloudLicenseClient.FetchAndApplyAsync());
        }

        var hasAssigned = AllSlots.Take(VisibleSlotCount).Any(s => s.IsAssigned);
        if (!hasAssigned)
            return;

        ActivityStatusText = $"自動還原上次站點：{ActiveSiteBanner}，開始播放...";
        await StartAllAsync();
    }

    [RelayCommand]
    public void OpenMediaFolder()
    {
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OmniWatch");
        Directory.CreateDirectory(SnapshotDirectory);
        Directory.CreateDirectory(RecordDirectory);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = baseDir,
                UseShellExecute = true
            });
            ActivityStatusText = $"已開啟儲存資料夾：{baseDir}";
        }
        catch (Exception ex)
        {
            ActivityStatusText = $"無法開啟資料夾：{ex.Message}";
        }
    }

    private void ReloadFromConfig()
    {
        Endpoints.Clear();
        foreach (var ep in _config.Endpoints)
            Endpoints.Add(new DvrEndpointItemViewModel(ep));

        _coordinator.UpdateEndpoints(_config.Endpoints);

        Presets.Clear();
        foreach (var p in _config.Presets)
            Presets.Add(p);

        // Restore last active single DVR site if that was what the user last opened
        if (!string.IsNullOrWhiteSpace(_config.ActiveEndpointId))
        {
            var lastEpVm = Endpoints.FirstOrDefault(e => e.Endpoint.Id == _config.ActiveEndpointId);
            if (lastEpVm is not null)
            {
                ApplyEndpointSlotsWithoutStart(lastEpVm);
                return;
            }
        }

        var active = Presets.FirstOrDefault(p => p.Id == _config.ActivePresetId) ?? Presets.FirstOrDefault();
        if (active is not null)
        {
            SelectedPreset = active;
            ApplyPresetSlots(active);
        }
    }

    public int VisibleSlotCount => IsZoomedSingleView ? 1 : GridLayoutHelper.GetSlotCount(CurrentLayout);

    public string CurrentLayoutDisplayName => GridLayoutHelper.ToDisplayName(CurrentLayout);

    partial void OnCurrentLayoutChanged(GridLayoutMode value)
    {
        OnPropertyChanged(nameof(CurrentLayoutDisplayName));
        OnPropertyChanged(nameof(VisibleSlotCount));
    }

    public VideoSlotViewModel? ZoomedSlot =>
        IsZoomedSingleView && _zoomedSlotIndex >= 0 && _zoomedSlotIndex < AllSlots.Count
            ? AllSlots[_zoomedSlotIndex]
            : null;

    [RelayCommand]
    public void ToggleStretchMode()
    {
        StretchMode = StretchMode switch
        {
            VideoStretchMode.Fill => VideoStretchMode.Uniform,
            VideoStretchMode.Uniform => VideoStretchMode.UniformToFill,
            _ => VideoStretchMode.Fill
        };
        ActivityStatusText = $"已切換顯示模式：{StretchModeButtonText}";
    }

    [RelayCommand]
    public void CycleFontScale()
    {
        FontScale = FontScale switch
        {
            UiFontScale.Small => UiFontScale.Medium,
            UiFontScale.Medium => UiFontScale.Large,
            _ => UiFontScale.Small
        };
        ActivityStatusText = $"已切換文字大小：{FontScaleButtonText}";
    }

    [RelayCommand]
    public void ToggleSidebarPosition()
    {
        SidebarPosition = SidebarPosition == SidebarDockPosition.Left
            ? SidebarDockPosition.Right
            : SidebarDockPosition.Left;
        ActivityStatusText = $"站點清單已移至{(SidebarPosition == SidebarDockPosition.Right ? "右側" : "左側")}";
    }

    [RelayCommand]
    public void ToggleFullScreen() => IsFullScreen = !IsFullScreen;

    [RelayCommand]
    public void ExitFullScreen()
    {
        if (IsFullScreen)
            IsFullScreen = false;
    }

    [RelayCommand]
    public async Task TogglePlaybackModeAsync()
    {
        if (IsPlaybackMode)
        {
            await SwitchToLiveModeAsync();
        }
        else
        {
            var defaultStart = DateTime.Now.AddMinutes(-10);
            PlaybackDate = defaultStart.Date;
            PlaybackTimeText = defaultStart.ToString("HH:mm:ss");
            IsPlaybackMode = true;
            CurrentPlaybackClockText = defaultStart.ToString("yyyy/MM/dd HH:mm:ss");
            ActivityStatusText = "已進入遠端錄影回放模式 — 請確認日期與時間後點擊「開始回放」";
            await StartPlaybackFromPickerAsync();
        }
    }

    [RelayCommand]
    public async Task SwitchToLiveModeAsync()
    {
        StopPlaybackTransportLoop();
        IsPlaybackPaused = false;
        PlaybackSpeedMultiplier = 1;
        IsPlaybackMode = false;
        _playbackRequestUnix = -1;
        _lastObservedPlaybackUnix = -1;
        CurrentPlaybackClockText = "--:--:--";
        UpdateActiveSiteBanner();
        ActivityStatusText = "已切回即時監控模式";

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    [RelayCommand]
    public async Task TogglePlaybackPauseAsync()
    {
        if (!IsPlaybackMode) return;

        if (IsPlaybackPaused)
        {
            IsPlaybackPaused = false;
            PlaybackSpeedMultiplier = 1;
            var resumeUnix = ResolveCurrentPlaybackUnix();
            var resumeDt = DateTimeOffset.FromUnixTimeSeconds(resumeUnix).LocalDateTime;
            PlaybackDate = resumeDt.Date;
            PlaybackTimeText = resumeDt.ToString("HH:mm:ss");
            await SeekPlaybackToAsync(resumeDt);
        }
        else
        {
            StopPlaybackTransportLoop();
            PlaybackSpeedMultiplier = 1;
            IsPlaybackPaused = true;
            var pausedUnix = ResolveCurrentPlaybackUnix();
            _playbackRequestUnix = pausedUnix;
            _lastObservedPlaybackUnix = pausedUnix;
            var pausedDt = DateTimeOffset.FromUnixTimeSeconds(pausedUnix).LocalDateTime;
            CurrentPlaybackClockText = $"{pausedDt:yyyy/MM/dd HH:mm:ss} (暫停)";
            StopActiveAudio();
            // Stop pulling stream while keeping the last decoded frame frozen on screen (no black screen)
            await _coordinator.StopAllAsync();
            ActivityStatusText = $"⏸ 回放已暫停於 {pausedDt:yyyy/MM/dd HH:mm:ss}（按「▶ 繼續」或空白鍵恢復播放）";
        }
    }

    [RelayCommand]
    public async Task CyclePlaybackRewindAsync()
    {
        if (!IsPlaybackMode) return;
        IsPlaybackPaused = false;

        int nextSpeed = PlaybackSpeedMultiplier switch
        {
            -2 => -4,
            -4 => -8,
            -8 => 1,
            _ => -2
        };

        if (nextSpeed == 1)
        {
            await ResetPlaybackNormalSpeedAsync();
            return;
        }

        PlaybackSpeedMultiplier = nextSpeed;
        StartPlaybackTransportLoop();
    }

    [RelayCommand]
    public async Task CyclePlaybackFastForwardAsync()
    {
        if (!IsPlaybackMode) return;
        IsPlaybackPaused = false;

        int nextSpeed = PlaybackSpeedMultiplier switch
        {
            2 => 4,
            4 => 8,
            8 => 1,
            _ => 2
        };

        if (nextSpeed == 1)
        {
            await ResetPlaybackNormalSpeedAsync();
            return;
        }

        PlaybackSpeedMultiplier = nextSpeed;
        StartPlaybackTransportLoop();
    }

    [RelayCommand]
    public async Task ResetPlaybackNormalSpeedAsync()
    {
        if (!IsPlaybackMode) return;
        StopPlaybackTransportLoop();
        IsPlaybackPaused = false;
        PlaybackSpeedMultiplier = 1;

        var currentUnix = ResolveCurrentPlaybackUnix();
        var dt = DateTimeOffset.FromUnixTimeSeconds(currentUnix).LocalDateTime;
        PlaybackDate = dt.Date;
        PlaybackTimeText = dt.ToString("HH:mm:ss");
        await SeekPlaybackToAsync(dt);
    }

    private long ResolveCurrentPlaybackUnix()
    {
        if (_lastObservedPlaybackUnix > 1_000_000_000)
            return _lastObservedPlaybackUnix;
        if (_playbackRequestUnix > 1_000_000_000)
            return _playbackRequestUnix;
        if (TryParsePickerDateTime(out var parsed))
            return new DateTimeOffset(parsed).ToUnixTimeSeconds();
        return DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
    }

    private void StartPlaybackTransportLoop()
    {
        StopPlaybackTransportLoop();
        StopActiveAudio();

        var cts = new CancellationTokenSource();
        _playbackTransportCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            long cursorUnix = ResolveCurrentPlaybackUnix();

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int speed = PlaybackSpeedMultiplier;
                    if (speed == 1 || !IsPlaybackMode || IsPlaybackPaused)
                        break;

                    // Advance or rewind by (speed * 2) seconds every 850ms so each keyframe renders crisply
                    long stepSec = speed * 2L;
                    long maxUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5;
                    cursorUnix += stepSec;

                    if (stepSec > 0 && cursorUnix >= maxUnix)
                    {
                        cursorUnix = maxUnix;
                        await Dispatcher.UIThread.InvokeAsync(async () =>
                        {
                            ActivityStatusText = "已快進至最新錄影位置，自動恢復 1x 正常播放";
                            await ResetPlaybackNormalSpeedAsync();
                        });
                        break;
                    }

                    if (cursorUnix < 1_000_000_000)
                        cursorUnix = 1_000_000_000;

                    var targetDt = DateTimeOffset.FromUnixTimeSeconds(cursorUnix).LocalDateTime;
                    var speedTag = speed < 0 ? $"⏪ 倒帶 {-speed}x" : $"⏩ 快進 {speed}x";

                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        _playbackRequestUnix = cursorUnix;
                        _lastObservedPlaybackUnix = cursorUnix;
                        PlaybackDate = targetDt.Date;
                        PlaybackTimeText = targetDt.ToString("HH:mm:ss");
                        CurrentPlaybackClockText = $"{targetDt:yyyy/MM/dd HH:mm:ss} ({speedTag})";
                        ActivityStatusText = $"{speedTag}：{targetDt:yyyy/MM/dd HH:mm:ss}（按「▶ 1x」或「⏸ 暫停」鎖定畫面）";
                        IsPlaying = true;
                        await SyncStreamsAsync();
                    });

                    await Task.Delay(850, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, ct);
    }

    private void StopPlaybackTransportLoop()
    {
        var cts = Interlocked.Exchange(ref _playbackTransportCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    [RelayCommand]
    public async Task StartPlaybackFromPickerAsync()
    {
        if (!TryParsePickerDateTime(out var dt))
        {
            ActivityStatusText = "時間格式錯誤，請輸入 HH:mm:ss（例如 18:30:00）";
            return;
        }

        StopPlaybackTransportLoop();
        IsPlaybackPaused = false;
        PlaybackSpeedMultiplier = 1;
        await SeekPlaybackToAsync(dt);
    }

    [RelayCommand]
    public async Task SeekPlaybackOffsetSecondsAsync(string secondsStr)
    {
        if (!int.TryParse(secondsStr, out var deltaSec))
            return;

        StopPlaybackTransportLoop();
        IsPlaybackPaused = false;
        PlaybackSpeedMultiplier = 1;

        var baseDt = DateTimeOffset.FromUnixTimeSeconds(ResolveCurrentPlaybackUnix()).LocalDateTime;
        var nextDt = baseDt.AddSeconds(deltaSec);
        if (nextDt > DateTime.Now.AddSeconds(-5))
            nextDt = DateTime.Now.AddSeconds(-5);

        PlaybackDate = nextDt.Date;
        PlaybackTimeText = nextDt.ToString("HH:mm:ss");
        await SeekPlaybackToAsync(nextDt);
    }

    private async Task SeekPlaybackToAsync(DateTime localTargetTime)
    {
        var unix = new DateTimeOffset(localTargetTime).ToUnixTimeSeconds();
        IsPlaybackMode = true;
        _playbackRequestUnix = unix;
        _lastObservedPlaybackUnix = unix;
        CurrentPlaybackClockText = localTargetTime.ToString("yyyy/MM/dd HH:mm:ss");
        UpdateActiveSiteBanner();

        foreach (var slot in AllSlots.Where(s => s.IsAssigned))
            slot.UpdateConnectionState($"載入回放 {localTargetTime:HH:mm:ss}...");

        ActivityStatusText = $"開始遠端回放：{localTargetTime:yyyy/MM/dd HH:mm:ss}（多畫面子碼流 / 單畫面主碼流）";
        IsPlaying = true;
        await SyncStreamsAsync();
    }

    public RemoteRecordingBackupService CreateRemoteBackupService() => new(CreateProtocolClient);

    public void UpdateRemoteBackupProgress(bool isRunning, double percent, bool isIndeterminate, string statusText)
    {
        IsRemoteBackupRunning = isRunning;
        RemoteBackupPercent = Math.Clamp(percent, 0, 100);
        IsRemoteBackupIndeterminate = isIndeterminate;
        RemoteBackupStatusText = statusText;
    }

    public DvrEndpoint? GetPreferredBackupEndpoint()
    {
        if (!string.IsNullOrWhiteSpace(_activeSourceEndpointId))
        {
            var active = _config.Endpoints.FirstOrDefault(e =>
                string.Equals(e.Id, _activeSourceEndpointId, StringComparison.OrdinalIgnoreCase));
            if (active is not null)
                return active;
        }

        var firstSlotEpId = AllSlots.FirstOrDefault(s => s.IsAssigned && !string.IsNullOrWhiteSpace(s.EndpointId))?.EndpointId;
        if (!string.IsNullOrWhiteSpace(firstSlotEpId))
        {
            var slotEp = _config.Endpoints.FirstOrDefault(e =>
                string.Equals(e.Id, firstSlotEpId, StringComparison.OrdinalIgnoreCase));
            if (slotEp is not null)
                return slotEp;
        }

        return _config.Endpoints.FirstOrDefault();
    }

    public List<int> GetActiveChannelsForEndpoint(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return [];

        return AllSlots
            .Where(s => s.IsAssigned && string.Equals(s.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.ChannelIndex)
            .Distinct()
            .OrderBy(ch => ch)
            .ToList();
    }

    public DateTime GetPreferredBackupStartLocal()
    {
        if (IsPlaybackMode)
        {
            if (_lastObservedPlaybackUnix > 1_000_000_000)
                return DateTimeOffset.FromUnixTimeSeconds(_lastObservedPlaybackUnix).LocalDateTime;

            if (TryParsePickerDateTime(out var picked))
                return picked;
        }

        var now = DateTime.Now;
        var tenMinAgo = now.AddMinutes(-10);
        return new DateTime(tenMinAgo.Year, tenMinAgo.Month, tenMinAgo.Day, tenMinAgo.Hour, tenMinAgo.Minute, 0);
    }

    private bool TryParsePickerDateTime(out DateTime localDateTime)
    {
        var date = (PlaybackDate ?? DateTime.Today).Date;
        var text = PlaybackTimeText?.Trim() ?? string.Empty;

        if (TimeSpan.TryParse(text, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
        {
            localDateTime = date.Add(ts);
            return true;
        }

        localDateTime = default;
        return false;
    }

    [RelayCommand]
    public async Task SetLayoutAsync(string modeName)
    {
        if (!Enum.TryParse<GridLayoutMode>(modeName, out var mode))
            return;

        IsZoomedSingleView = false;
        _zoomedSlotIndex = -1;
        CurrentLayout = mode;

        // Persist per-site remembered grid split mode!
        RememberGridModeForActiveSite(mode);
        UpdateActiveSiteBanner();

        RecalculateSlotQualities();
        LayoutVisualChanged?.Invoke();

        // When changing split during playback, continue from latest observed playback second
        if (IsPlaybackMode && _lastObservedPlaybackUnix > 1_000_000_000)
            _playbackRequestUnix = _lastObservedPlaybackUnix;

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    private void RememberGridModeForActiveSite(GridLayoutMode mode)
    {
        if (!string.IsNullOrWhiteSpace(_activeSourceEndpointId))
        {
            var ep = _config.Endpoints.FirstOrDefault(e => e.Id == _activeSourceEndpointId);
            if (ep is not null)
                ep.LastSelectedGridMode = mode;
        }
        else if (!string.IsNullOrWhiteSpace(_activeSourcePresetId))
        {
            var preset = _config.Presets.FirstOrDefault(p => p.Id == _activeSourcePresetId);
            if (preset is not null)
                preset.LastSelectedGridMode = mode;
        }

        SaveConfigSafe();
    }

    public async Task QuickOpenPresetAsync(LayoutPreset preset)
    {
        SelectedPreset = preset;
        _activeSourcePresetId = preset.Id;
        _activeSourceEndpointId = null;
        _config.ActivePresetId = preset.Id;
        _config.ActiveEndpointId = null;

        ApplyPresetSlots(preset);
        SaveConfigSafe();

        var modeTag = IsPlaybackMode ? "回放" : "即時";
        ActivityStatusText = $"已開啟整合站點（{modeTag}）：{preset.Name} — {GridLayoutHelper.ToDisplayName(CurrentLayout)}";
        if (IsFullScreen)
            IsFullScreenSidebarVisible = false;
        IsPlaying = true;
        _config.WasPlayingOnLastClose = true;
        SaveConfigSafe();

        if (IsPlaybackMode && _playbackRequestUnix < 0 && TryParsePickerDateTime(out var dt))
            _playbackRequestUnix = new DateTimeOffset(dt).ToUnixTimeSeconds();

        await SyncStreamsAsync();
    }

    public async Task QuickOpenEndpointAsync(DvrEndpointItemViewModel epVm)
    {
        ApplyEndpointSlotsWithoutStart(epVm);

        var modeTag = IsPlaybackMode ? "回放" : "即時";
        ActivityStatusText = $"已開啟站點（{modeTag}）：{epVm.Title} — {GridLayoutHelper.ToDisplayName(CurrentLayout)}";
        if (IsFullScreen)
            IsFullScreenSidebarVisible = false;
        IsPlaying = true;
        _config.WasPlayingOnLastClose = true;
        SaveConfigSafe();

        if (IsPlaybackMode && _playbackRequestUnix < 0 && TryParsePickerDateTime(out var dt))
            _playbackRequestUnix = new DateTimeOffset(dt).ToUnixTimeSeconds();

        await SyncStreamsAsync();
    }

    private void ApplyEndpointSlotsWithoutStart(DvrEndpointItemViewModel epVm)
    {
        IsZoomedSingleView = false;
        _zoomedSlotIndex = -1;
        StopActiveAudio();

        var ep = epVm.Endpoint;
        _activeSourceEndpointId = ep.Id;
        _activeSourcePresetId = null;
        _config.ActiveEndpointId = ep.Id;

        // Prioritize remembered grid split mode for this endpoint; otherwise recommend by ChannelCount
        var targetGrid = ep.LastSelectedGridMode
            ?? GridLayoutHelper.RecommendForChannelCount(Math.Clamp(ep.ChannelCount, 1, MaxSlots));

        CurrentLayout = targetGrid;
        AllowDragReorder = ep.AllowDragReorder;
        UpdateActiveSiteBanner();

        foreach (var slot in AllSlots)
            _ = slot.ClearAsync();

        // Restore user-saved custom slot order for this basic endpoint if available; otherwise populate sequentially
        var restoredAny = false;
        if (ep.SavedSlots is { Count: > 0 })
        {
            foreach (var assign in ep.SavedSlots)
            {
                if (assign.SlotIndex is < 0 or >= MaxSlots) continue;
                if (assign.ChannelIndex < 0 || assign.ChannelIndex >= epVm.Channels.Count) continue;
                AllSlots[assign.SlotIndex].Assign(ep, assign.ChannelIndex, DetermineQualityForSlot(assign.SlotIndex));
                restoredAny = true;
            }
        }

        if (!restoredAny)
        {
            // Populate all channels of this endpoint into AllSlots so expanding split (e.g. 9 -> 16) shows remaining channels immediately
            var totalChannels = Math.Min(MaxSlots, epVm.Channels.Count);
            for (var i = 0; i < totalChannels; i++)
            {
                AllSlots[i].Assign(ep, i, DetermineQualityForSlot(i));
            }
        }

        CaptureSavedLayoutSnapshot();
        LayoutVisualChanged?.Invoke();
    }

    public async Task ToggleSlotZoomAsync(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count)
            return;

        if (IsZoomedSingleView)
        {
            IsZoomedSingleView = false;
            _zoomedSlotIndex = -1;
            CurrentLayout = _layoutBeforeZoom;
            ActivityStatusText = IsPlaybackMode
                ? $"返回多畫面回放 ({GridLayoutHelper.ToDisplayName(CurrentLayout)})，切回全部子碼流"
                : $"返回多畫面 ({GridLayoutHelper.ToDisplayName(CurrentLayout)})，自動切換子碼流";
        }
        else
        {
            if (!AllSlots[slotIndex].IsAssigned)
                return;

            _layoutBeforeZoom = CurrentLayout;
            _zoomedSlotIndex = slotIndex;
            IsZoomedSingleView = true;
            SelectSlot(slotIndex);
            ActivityStatusText = IsPlaybackMode
                ? $"單畫面回放：{AllSlots[slotIndex].Title}，自動切換為主碼流 (HQ)"
                : $"單畫面聚焦：{AllSlots[slotIndex].Title}，自動切換為主碼流 (HQ)";
        }

        // Preserve exact playback position when switching between SubStream multi-view and MainStream single-view!
        if (IsPlaybackMode && _lastObservedPlaybackUnix > 1_000_000_000)
            _playbackRequestUnix = _lastObservedPlaybackUnix;

        RecalculateSlotQualities();
        LayoutVisualChanged?.Invoke();

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    public void SelectSlot(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count)
            return;

        for (var i = 0; i < AllSlots.Count; i++)
            AllSlots[i].IsSelected = i == slotIndex;

        SelectedSlotIndex = slotIndex;
    }

    public async Task SwapSlotsAsync(int fromIndex, int toIndex)
    {
        if (!AllowDragReorder || fromIndex == toIndex ||
            fromIndex < 0 || fromIndex >= MaxSlots ||
            toIndex < 0 || toIndex >= MaxSlots)
            return;

        var src = AllSlots[fromIndex];
        var dst = AllSlots[toIndex];

        var srcEp = src.EndpointId is not null ? _config.Endpoints.FirstOrDefault(e => e.Id == src.EndpointId) : null;
        var srcCh = src.ChannelIndex;
        var srcAudio = src.IsAudioEnabled;

        var dstEp = dst.EndpointId is not null ? _config.Endpoints.FirstOrDefault(e => e.Id == dst.EndpointId) : null;
        var dstCh = dst.ChannelIndex;
        var dstAudio = dst.IsAudioEnabled;

        await src.ClearAsync();
        await dst.ClearAsync();

        if (dstEp is not null && dstCh >= 0)
        {
            src.Assign(dstEp, dstCh, DetermineQualityForSlot(fromIndex));
            src.IsAudioEnabled = dstAudio;
        }
        if (srcEp is not null && srcCh >= 0)
        {
            dst.Assign(srcEp, srcCh, DetermineQualityForSlot(toIndex));
            dst.IsAudioEnabled = srcAudio;
        }

        if (_audioSlotIndex == fromIndex) _audioSlotIndex = toIndex;
        else if (_audioSlotIndex == toIndex) _audioSlotIndex = fromIndex;

        SelectSlot(toIndex);
        RecomputeLayoutDirtyState();
        RecalculateSlotQualities();

        ActivityStatusText = HasUnsavedLayoutChanges
            ? $"已交換視窗 #{fromIndex + 1} ↔ #{toIndex + 1}（尚未儲存，可按上方「{SaveLayoutButtonText}」）"
            : $"已交換視窗 #{fromIndex + 1} ↔ #{toIndex + 1}";
        if (IsPlaying)
            await SyncStreamsAsync();
    }

    public async Task AssignChannelToSelectedSlotAsync(DvrChannelItemViewModel channel)
    {
        var targetIndex = IsZoomedSingleView && _zoomedSlotIndex >= 0
            ? _zoomedSlotIndex
            : Math.Clamp(SelectedSlotIndex, 0, Math.Max(0, VisibleSlotCount - 1));

        var quality = DetermineQualityForSlot(targetIndex);
        AllSlots[targetIndex].Assign(channel.Endpoint, channel.ChannelIndex, quality);
        RecomputeLayoutDirtyState();

        if (!IsZoomedSingleView && VisibleSlotCount > 1)
            SelectSlot((targetIndex + 1) % VisibleSlotCount);

        ActivityStatusText = HasUnsavedLayoutChanges
            ? $"已指派 {channel.FullLabel} 至視窗 #{targetIndex + 1}（尚未儲存，可按上方「{SaveLayoutButtonText}」）"
            : $"已指派 {channel.FullLabel} 至視窗 #{targetIndex + 1}";
        IsPlaying = true;
        _config.WasPlayingOnLastClose = true;
        SaveConfigSafe();
        await SyncStreamsAsync();
    }

    public async Task ToggleSlotAudioAsync(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count || !AllSlots[slotIndex].IsAssigned)
            return;

        var slot = AllSlots[slotIndex];
        if (slot.IsAudioEnabled)
        {
            StopActiveAudio();
            ActivityStatusText = $"已關閉 {slot.Title} 聲音";
        }
        else
        {
            StopActiveAudio();
            slot.IsAudioEnabled = true;
            _audioSlotIndex = slotIndex;
            _audioEngine.SetActiveChannel(slot.EndpointId, slot.ChannelIndex);
            ActivityStatusText = $"已開啟聲音：{slot.Title}";
        }

        if (IsPlaybackMode && _lastObservedPlaybackUnix > 1_000_000_000)
            _playbackRequestUnix = _lastObservedPlaybackUnix;

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    public void CaptureSlotSnapshot(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count)
            return;

        var path = AllSlots[slotIndex].CaptureSnapshot(SnapshotDirectory);
        ActivityStatusText = path is not null
            ? $"截圖已儲存：{path}"
            : "尚未收到有效畫面，無法截圖";
    }

    public async Task ToggleSlotRecordAsync(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count || !AllSlots[slotIndex].IsAssigned)
            return;

        var (started, path) = AllSlots[slotIndex].ToggleRecording(RecordDirectory, EnableAudioNoiseReduction);
        ActivityStatusText = started
            ? $"開始 MP4 影音錄影（含聲音）：{path}"
            : $"MP4 影音錄影已完成並存檔：{path}";

        // Ensure audio stream is requested from DVR while recording even if speaker is muted
        if (IsPlaybackMode && _lastObservedPlaybackUnix > 1_000_000_000)
            _playbackRequestUnix = _lastObservedPlaybackUnix;

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    public async Task ToggleManualSlotQualityAsync(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count || !AllSlots[slotIndex].IsAssigned)
            return;

        var slot = AllSlots[slotIndex];
        var next = slot.Quality == StreamQualityProfile.MainStream
            ? StreamQualityProfile.SubStream
            : StreamQualityProfile.MainStream;
        slot.ManualQualityOverride = next;
        slot.Quality = next;

        if (IsPlaybackMode && _lastObservedPlaybackUnix > 1_000_000_000)
            _playbackRequestUnix = _lastObservedPlaybackUnix;

        ActivityStatusText = $"{slot.Title} 已手動切換為 {(next == StreamQualityProfile.MainStream ? "主碼流 (HQ)" : "子碼流 (SUB)")}";

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    public async Task ClearSlotAsync(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= AllSlots.Count)
            return;

        if (_audioSlotIndex == slotIndex)
            StopActiveAudio();

        await AllSlots[slotIndex].ClearAsync();
        RecomputeLayoutDirtyState();

        if (HasUnsavedLayoutChanges)
            ActivityStatusText = $"已移除視窗 #{slotIndex + 1}（尚未儲存，可按上方「{SaveLayoutButtonText}」）";

        if (IsPlaying)
            await SyncStreamsAsync();
    }

    [RelayCommand]
    public async Task StartAllAsync()
    {
        IsFfmpegReady = FFmpegBootstrap.TryInitialize(_config.FfmpegDirectory);
        EngineStatusText = FFmpegBootstrap.StatusMessage;
        TutkNativeLibrary.ConfigureLicenseKey(_config.TutkLicenseKey);
        _cloudLicenseClient.Configure(_config.LicenseApiUrl, _config.LicenseActivationCode);
        _cloudLicenseClient.LicenseStateChanged += res =>
            Dispatcher.UIThread.Post(() => ActivityStatusText = res.Message);

        if (IsPlaybackMode && _playbackRequestUnix < 0 && TryParsePickerDateTime(out var dt))
            _playbackRequestUnix = new DateTimeOffset(dt).ToUnixTimeSeconds();

        IsPlaying = true;
        _config.WasPlayingOnLastClose = true;
        SaveConfigSafe();
        RecalculateSlotQualities();
        await SyncStreamsAsync();
    }

    [RelayCommand]
    public async Task StopAllAsync()
    {
        StopPlaybackTransportLoop();
        IsPlaybackPaused = false;
        PlaybackSpeedMultiplier = 1;
        IsPlaying = false;
        _config.WasPlayingOnLastClose = false;
        SaveConfigSafe();
        StopActiveAudio();
        await _coordinator.StopAllAsync();
        foreach (var slot in AllSlots)
        {
            slot.IsStreaming = false;
            if (slot.IsAssigned)
                slot.StatusText = "已停止";
        }
        ActivityStatusText = "已停止所有串流連線";
    }

    [RelayCommand]
    public void ImportFromIWatchDvr()
    {
        var detected = DetectExternalDvrConfigs();
        if (detected.Count == 0)
            return;

        ImportDetectedExternalConfigs(detected);
    }

    public List<DetectedExternalConfig> DetectExternalDvrConfigs()
    {
        var detected = MultiBrandConfigImporter.DetectAllInstalledConfigs();
        if (detected.Count == 0)
        {
            ActivityStatusText = "未偵測到本機既有多品牌監控軟體設定檔（支援 iWatchDVR、環名 DVRRemoteAP / hCMS、大華 SmartPSS、海康 iVMS-4200），可改用「匯入站點檔」手動選檔";
        }
        else
        {
            var totalSites = detected.Sum(d => d.Endpoints.Count);
            var brandNames = string.Join("、", detected.Select(d => d.BrandDisplayName).Distinct());
            ActivityStatusText = $"🔍 已偵測到 {detected.Count} 個設定來源（共 {totalSites} 台站點）：{brandNames}";
        }
        return detected;
    }

    public void ImportDetectedExternalConfigs(IReadOnlyList<DetectedExternalConfig> selectedConfigs)
    {
        if (selectedConfigs.Count == 0)
        {
            ActivityStatusText = "請先勾選至少一個欲匯入的品牌來源";
            return;
        }

        var combined = new AppConfigStore.SiteBackupPackage
        {
            Endpoints = selectedConfigs.SelectMany(c => c.Endpoints).ToList(),
            HasEncryptedPasswords = selectedConfigs.Any(c => c.HasEncryptedPasswords)
        };
        var brandSummary = string.Join("、", selectedConfigs.Select(c => c.BrandDisplayName).Distinct());
        MergeImportedPackage(combined, brandSummary);
    }

    public void ExportSitesToFile(string filePath)
    {
        try
        {
            AppConfigStore.ExportSiteBackup(filePath, _config);
            ActivityStatusText = $"✅ 已匯出 {_config.Endpoints.Count} 台站點與 {_config.Presets.Count} 組多點整合視牆至：{Path.GetFileName(filePath)}";
        }
        catch (Exception ex)
        {
            ActivityStatusText = $"匯出失敗：{ex.Message}";
        }
    }

    public void ImportSitesFromFile(string filePath)
    {
        try
        {
            var pkg = AppConfigStore.ImportFromFile(filePath);
            var label = string.IsNullOrWhiteSpace(pkg.DetectedBrandLabel)
                ? Path.GetFileName(filePath)
                : $"{pkg.DetectedBrandLabel} ({Path.GetFileName(filePath)})";
            MergeImportedPackage(pkg, label);
        }
        catch (Exception ex)
        {
            ActivityStatusText = $"匯入失敗：{ex.Message}";
        }
    }

    private void MergeImportedPackage(AppConfigStore.SiteBackupPackage pkg, string sourceLabel)
    {
        try
        {
            if (pkg.Endpoints.Count == 0 && pkg.Presets.Count == 0)
            {
                ActivityStatusText = $"來源無可匯入的站點或視牆資料：{sourceLabel}";
                return;
            }

            var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var addedEndpoints = 0;

            foreach (var ep in pkg.Endpoints)
            {
                if (string.IsNullOrWhiteSpace(ep.Host))
                    continue;

                var oldId = ep.Id;
                var existing = _config.Endpoints.FirstOrDefault(x =>
                    string.Equals(x.Host, ep.Host, StringComparison.OrdinalIgnoreCase) &&
                    x.Port == ep.Port &&
                    string.Equals(x.Username, ep.Username, StringComparison.OrdinalIgnoreCase));

                if (existing is not null)
                {
                    if (!string.IsNullOrWhiteSpace(oldId))
                        idMap[oldId] = existing.Id;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(ep.Id) || _config.Endpoints.Any(x => x.Id == ep.Id))
                    ep.Id = Guid.NewGuid().ToString("N");

                if (!string.IsNullOrWhiteSpace(oldId))
                    idMap[oldId] = ep.Id;

                if (ep.SavedSlots is { Count: > 0 })
                {
                    foreach (var s in ep.SavedSlots)
                        s.EndpointId = ep.Id;
                }

                _config.Endpoints.Add(ep);
                Endpoints.Add(new DvrEndpointItemViewModel(ep));
                addedEndpoints++;
            }

            var addedPresets = 0;
            foreach (var p in pkg.Presets)
            {
                if (p.Slots.Count == 0)
                    continue;

                // Remap slot EndpointIds to matched/imported endpoints on this machine
                var remappedSlots = new List<LayoutSlotAssignment>();
                foreach (var s in p.Slots)
                {
                    var targetEpId = idMap.TryGetValue(s.EndpointId, out var mapped) ? mapped : s.EndpointId;
                    if (_config.Endpoints.Any(e => e.Id == targetEpId))
                    {
                        remappedSlots.Add(new LayoutSlotAssignment
                        {
                            SlotIndex = s.SlotIndex,
                            EndpointId = targetEpId,
                            ChannelIndex = s.ChannelIndex
                        });
                    }
                }

                if (remappedSlots.Count == 0)
                    continue;

                var duplicatePreset = _config.Presets.Any(existing =>
                    string.Equals(existing.Name, p.Name, StringComparison.OrdinalIgnoreCase) &&
                    existing.Slots.Count == remappedSlots.Count);
                if (duplicatePreset)
                    continue;

                var importedPreset = new LayoutPreset
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = p.Name,
                    GridMode = GridLayoutHelper.Normalize(p.GridMode),
                    LastSelectedGridMode = p.LastSelectedGridMode.HasValue
                        ? GridLayoutHelper.Normalize(p.LastSelectedGridMode.Value)
                        : null,
                    AllowDragReorder = p.AllowDragReorder,
                    AutoFitGrid = p.AutoFitGrid,
                    Slots = remappedSlots
                };

                _config.Presets.Add(importedPreset);
                Presets.Add(importedPreset);
                addedPresets++;
            }

            _coordinator.UpdateEndpoints(_config.Endpoints);
            SaveConfigSafe();

            var pwHint = pkg.HasEncryptedPasswords
                ? "（⚠️ 原廠密碼採加密保護，匯入後請於站點設定補填密碼）"
                : string.Empty;

            if (addedEndpoints > 0 || addedPresets > 0)
            {
                ActivityStatusText = addedPresets > 0
                    ? $"✅ 已從 {sourceLabel} 匯入 {addedEndpoints} 台站點與 {addedPresets} 組整合視牆{pwHint}"
                    : $"✅ 已從 {sourceLabel} 匯入 {addedEndpoints} 台 DVR 端點（共偵測 {pkg.Endpoints.Count} 筆）{pwHint}";
            }
            else
            {
                ActivityStatusText = $"{sourceLabel} 內之 {pkg.Endpoints.Count} 筆端點皆已存在清單中";
            }
        }
        catch (Exception ex)
        {
            ActivityStatusText = $"匯入失敗：{ex.Message}";
        }
    }

    public void AddOrUpdateEndpoint(DvrEndpoint endpoint, bool isNew)
    {
        if (isNew)
        {
            _config.Endpoints.Add(endpoint);
            Endpoints.Add(new DvrEndpointItemViewModel(endpoint));
            ActivityStatusText = $"已新增 DVR 端點：{endpoint.DisplayLabel}";
        }
        else
        {
            OnvifMediaClient.InvalidateCache(endpoint.Id);
            var vm = Endpoints.FirstOrDefault(e => e.Endpoint.Id == endpoint.Id);
            vm?.RebuildChannels();
            if (_activeSourceEndpointId == endpoint.Id)
                AllowDragReorder = endpoint.AllowDragReorder;
            ActivityStatusText = $"已更新 DVR 端點：{endpoint.DisplayLabel}";
        }

        _coordinator.UpdateEndpoints(_config.Endpoints);
        SaveConfigSafe();
    }

    public void MoveEndpoint(DvrEndpointItemViewModel source, DvrEndpointItemViewModel target, bool insertAfter)
    {
        if (ReferenceEquals(source, target))
            return;

        var oldIndex = Endpoints.IndexOf(source);
        var targetIndex = Endpoints.IndexOf(target);
        if (oldIndex < 0 || targetIndex < 0)
            return;

        var newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, Endpoints.Count - 1);
        MoveEndpointByIndex(oldIndex, newIndex);
    }

    public void MoveEndpointByIndex(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= Endpoints.Count)
            return;
        newIndex = Math.Clamp(newIndex, 0, Endpoints.Count - 1);
        if (oldIndex == newIndex)
            return;

        var source = Endpoints[oldIndex];
        Endpoints.Move(oldIndex, newIndex);
        var cfgIndex = _config.Endpoints.IndexOf(source.Endpoint);
        if (cfgIndex >= 0)
        {
            _config.Endpoints.RemoveAt(cfgIndex);
            _config.Endpoints.Insert(Math.Clamp(newIndex, 0, _config.Endpoints.Count), source.Endpoint);
        }

        _coordinator.UpdateEndpoints(_config.Endpoints);
        SaveConfigSafe();
        ActivityStatusText = $"已調整站點順序：{source.Title}";
    }

    public void MovePreset(LayoutPreset source, LayoutPreset target, bool insertAfter)
    {
        if (ReferenceEquals(source, target))
            return;

        var oldIndex = Presets.IndexOf(source);
        var targetIndex = Presets.IndexOf(target);
        if (oldIndex < 0 || targetIndex < 0)
            return;

        var newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, Presets.Count - 1);
        MovePresetByIndex(oldIndex, newIndex);
    }

    public void MovePresetByIndex(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= Presets.Count)
            return;
        newIndex = Math.Clamp(newIndex, 0, Presets.Count - 1);
        if (oldIndex == newIndex)
            return;

        var source = Presets[oldIndex];
        Presets.Move(oldIndex, newIndex);
        var cfgIndex = _config.Presets.IndexOf(source);
        if (cfgIndex >= 0)
        {
            _config.Presets.RemoveAt(cfgIndex);
            _config.Presets.Insert(Math.Clamp(newIndex, 0, _config.Presets.Count), source);
        }

        SaveConfigSafe();
        ActivityStatusText = $"已調整整合視牆順序：{source.Name}";
    }

    public async Task DeleteEndpointAsync(DvrEndpointItemViewModel epVm)
    {
        foreach (var slot in AllSlots.Where(s => s.EndpointId == epVm.Endpoint.Id))
            await slot.ClearAsync();

        _config.Endpoints.Remove(epVm.Endpoint);
        Endpoints.Remove(epVm);
        if (_activeSourceEndpointId == epVm.Endpoint.Id)
        {
            _activeSourceEndpointId = null;
            _config.ActiveEndpointId = null;
        }
        _coordinator.UpdateEndpoints(_config.Endpoints);
        PersistCurrentSlotsIfPreset();

        if (IsPlaying)
            await SyncStreamsAsync();

        ActivityStatusText = $"已刪除 DVR 端點：{epVm.Title}";
    }

    public async Task AddOrUpdatePresetAsync(LayoutPreset preset, bool isNew)
    {
        // Reset per-site remembered split when user explicitly saves edited preset layout
        preset.LastSelectedGridMode = null;

        if (isNew)
        {
            _config.Presets.Add(preset);
            Presets.Add(preset);
        }
        else
        {
            var idx = Presets.IndexOf(preset);
            if (idx >= 0)
            {
                Presets.RemoveAt(idx);
                Presets.Insert(idx, preset);
            }
        }

        SaveConfigSafe();
        await QuickOpenPresetAsync(preset);
    }

    public void DeletePreset(LayoutPreset preset)
    {
        if (Presets.Count <= 1)
        {
            ActivityStatusText = "至少需保留一個視牆站點設定";
            return;
        }

        _config.Presets.Remove(preset);
        Presets.Remove(preset);
        if (SelectedPreset == preset)
        {
            SelectedPreset = Presets.FirstOrDefault();
            if (SelectedPreset is not null)
                ApplyPresetSlots(SelectedPreset);
        }
        SaveConfigSafe();
        ActivityStatusText = $"已刪除整合站點：{preset.Name}";
    }

    public IReadOnlyList<DvrEndpoint> GetAllEndpoints() => _config.Endpoints;

    private void StopActiveAudio()
    {
        if (_audioSlotIndex >= 0 && _audioSlotIndex < AllSlots.Count)
            AllSlots[_audioSlotIndex].IsAudioEnabled = false;
        _audioSlotIndex = -1;
        _audioEngine.SetActiveChannel(null, -1);
    }

    private StreamQualityProfile DetermineQualityForSlot(int slotIndex)
    {
        var manual = AllSlots[slotIndex].ManualQualityOverride;
        if (manual.HasValue)
            return manual.Value;

        if (IsZoomedSingleView && slotIndex == _zoomedSlotIndex && _config.AutoMainStreamOnSingleView)
            return StreamQualityProfile.MainStream;

        if (CurrentLayout == GridLayoutMode.Single1x1 && slotIndex == 0 && _config.AutoMainStreamOnSingleView)
            return StreamQualityProfile.MainStream;

        if (_config.AutoMainStreamOnHeroSlot)
        {
            var def = GridLayoutHelper.GetDefinition(CurrentLayout);
            if (slotIndex >= 0 && slotIndex < def.Cells.Count && def.Cells[slotIndex].AutoMainStreamHero)
                return StreamQualityProfile.MainStream;
        }

        return StreamQualityProfile.SubStream;
    }

    private void RecalculateSlotQualities()
    {
        for (var i = 0; i < AllSlots.Count; i++)
        {
            AllSlots[i].Quality = DetermineQualityForSlot(i);
            bool isSingleFocused =
                (IsZoomedSingleView && i == _zoomedSlotIndex) ||
                (!IsZoomedSingleView && CurrentLayout == GridLayoutMode.Single1x1 && i == 0);
            AllSlots[i].IsSingleViewFocused = isSingleFocused;
        }
    }

    private async Task SyncStreamsAsync()
    {
        var beg = IsPlaybackMode ? _playbackRequestUnix : -1;
        var requests = new List<ChannelStreamRequest>();

        if (IsZoomedSingleView && _zoomedSlotIndex >= 0)
        {
            var slot = AllSlots[_zoomedSlotIndex];
            if (slot.IsAssigned && !string.IsNullOrWhiteSpace(slot.EndpointId))
            {
                requests.Add(new ChannelStreamRequest(
                    slot.EndpointId, slot.ChannelIndex, slot.Quality,
                    slot.IsAudioEnabled || slot.IsRecording || (EnableAiAutoRecord && !IsPlaybackMode), beg, -1));
            }
        }
        else
        {
            var visible = GridLayoutHelper.GetSlotCount(CurrentLayout);
            for (var i = 0; i < visible && i < AllSlots.Count; i++)
            {
                var slot = AllSlots[i];
                if (slot.IsAssigned && !string.IsNullOrWhiteSpace(slot.EndpointId))
                {
                    requests.Add(new ChannelStreamRequest(
                        slot.EndpointId, slot.ChannelIndex, slot.Quality,
                        slot.IsAudioEnabled || slot.IsRecording || (EnableAiAutoRecord && !IsPlaybackMode), beg, -1));
                }
            }
        }

        await _coordinator.ApplyRequestsAsync(requests);
    }

    public async Task JumpToEventPlaybackAsync(AiDetectionEvent ev)
    {
        var epVm = Endpoints.FirstOrDefault(e => e.Endpoint.Id == ev.EndpointId);
        if (epVm is null)
        {
            ActivityStatusText = $"找不到事件所屬站點：{ev.EndpointName}（可能已從清單移除）";
            return;
        }

        StopPlaybackTransportLoop();
        IsPlaybackPaused = false;
        PlaybackSpeedMultiplier = 1;

        // Start playback 5 seconds BEFORE the detected event so the full entry is visible
        long targetUnix = Math.Max(1, ev.TimestampUnix - 5);
        var localTime = DateTimeOffset.FromUnixTimeSeconds(targetUnix).LocalDateTime;

        ApplyEndpointSlotsWithoutStart(epVm);
        IsPlaybackMode = true;
        PlaybackDate = localTime.Date;
        PlaybackTimeText = localTime.ToString("HH:mm:ss");
        _playbackRequestUnix = targetUnix;
        _lastObservedPlaybackUnix = targetUnix;
        CurrentPlaybackClockText = localTime.ToString("yyyy/MM/dd HH:mm:ss");

        if (ev.ChannelIndex >= 0 && ev.ChannelIndex < MaxSlots && AllSlots[ev.ChannelIndex].IsAssigned)
        {
            _layoutBeforeZoom = CurrentLayout;
            _zoomedSlotIndex = ev.ChannelIndex;
            IsZoomedSingleView = true;
            SelectSlot(ev.ChannelIndex);
        }

        UpdateActiveSiteBanner();
        RecalculateSlotQualities();
        LayoutVisualChanged?.Invoke();

        IsPlaying = true;
        ActivityStatusText = $"⏪ 智慧搜尋跳轉回放：{ev.EndpointName} {ev.ChannelLabel}（{ev.SummaryText}，從事件前 5 秒 {localTime:HH:mm:ss} 開始）";
        await SyncStreamsAsync();
    }

    private void OnAiFrameAnalyzed(string endpointId, int channelIndex, IReadOnlyList<DetectedBox> boxes)
    {
        foreach (var slot in AllSlots)
        {
            if (slot.IsAssigned && slot.EndpointId == endpointId && slot.ChannelIndex == channelIndex)
            {
                slot.UpdateAiDetections(boxes);
            }
        }
    }

    private void OnAiEventRecorded(AiDetectionEvent ev)
    {
        // Trigger 10-second pre-buffer AI event MP4 recording on matching live slot(s)
        if (EnableAiAutoRecord && !IsPlaybackMode)
        {
            foreach (var slot in AllSlots)
            {
                if (slot.IsAssigned && slot.EndpointId == ev.EndpointId && slot.ChannelIndex == ev.ChannelIndex)
                {
                    slot.TriggerAiAutoRecord(AiRecordDirectory, EnableAudioNoiseReduction);
                }
            }
        }

        Dispatcher.UIThread.Post(() =>
        {
            var autoTag = EnableAiAutoRecord && !IsPlaybackMode ? " · 自動錄影中" : "";
            ActivityStatusText = $"[AI] {ev.EndpointName} {ev.ChannelLabel} 偵測到 {ev.SummaryText}{autoTag}";
        });
    }

    private void OnAutoRecordingCompleted(AutoRecordingCompletedEventArgs args)
    {
        _eventDb.AttachVideoPathToRecentEvents(args.EndpointId, args.ChannelIndex, args.StartUnix, args.EndUnix, args.OutputPath);
        Dispatcher.UIThread.Post(() =>
        {
            ActivityStatusText = $"[AI 錄影完成] 已儲存含聲事件影片：{Path.GetFileName(args.OutputPath)}";
        });
    }

    private void OnSlotPlaybackTimestampObserved(long unixSec)
    {
        if (!IsPlaybackMode || IsPlaybackPaused || PlaybackSpeedMultiplier != 1) return;
        _lastObservedPlaybackUnix = unixSec;
        var local = DateTimeOffset.FromUnixTimeSeconds(unixSec).LocalDateTime;
        CurrentPlaybackClockText = local.ToString("yyyy/MM/dd HH:mm:ss");
    }

    private void OnVideoFrameReceived(EncodedVideoFrame frame)
    {
        if (IsZoomedSingleView && _zoomedSlotIndex >= 0)
        {
            AllSlots[_zoomedSlotIndex].EnqueueEncodedFrame(frame);
            return;
        }

        var visible = GridLayoutHelper.GetSlotCount(CurrentLayout);
        for (var i = 0; i < visible && i < AllSlots.Count; i++)
            AllSlots[i].EnqueueEncodedFrame(frame);
    }

    private void OnAudioFrameReceived(EncodedAudioFrame audioFrame)
    {
        _audioEngine.HandleAudioFrame(audioFrame);

        if (IsZoomedSingleView && _zoomedSlotIndex >= 0)
        {
            AllSlots[_zoomedSlotIndex].EnqueueEncodedAudioFrame(audioFrame);
            return;
        }

        var visible = GridLayoutHelper.GetSlotCount(CurrentLayout);
        for (var i = 0; i < visible && i < AllSlots.Count; i++)
            AllSlots[i].EnqueueEncodedAudioFrame(audioFrame);
    }

    private void OnStreamStatusChanged(StreamStatusUpdate update)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ActivityStatusText = update.Message;

            var epVm = Endpoints.FirstOrDefault(e => e.Endpoint.Id == update.EndpointId);
            if (epVm is not null)
            {
                epVm.StatusDotColor = update.State switch
                {
                    StreamConnectionState.Streaming => "#10B981",
                    StreamConnectionState.Connecting or StreamConnectionState.Reconnecting => "#F59E0B",
                    StreamConnectionState.Error => "#EF4444",
                    _ => "#475569"
                };
            }

            foreach (var slot in AllSlots)
            {
                if (slot.EndpointId == update.EndpointId && slot.Quality == update.Quality)
                {
                    slot.UpdateConnectionState(
                        update.Message,
                        update.State is StreamConnectionState.Error or StreamConnectionState.Reconnecting);
                }
            }
        });
    }

    private void ApplyPresetSlots(LayoutPreset preset)
    {
        IsZoomedSingleView = false;
        _zoomedSlotIndex = -1;
        StopActiveAudio();

        _activeSourcePresetId = preset.Id;
        _activeSourceEndpointId = null;

        // Prioritize remembered split mode for this preset!
        CurrentLayout = preset.LastSelectedGridMode
            ?? (preset.AutoFitGrid && preset.Slots.Count > 0
                ? GridLayoutHelper.RecommendForChannelCount(preset.Slots.Count)
                : preset.GridMode);
        AllowDragReorder = preset.AllowDragReorder;
        UpdateActiveSiteBanner();

        foreach (var slot in AllSlots)
            _ = slot.ClearAsync();

        foreach (var assign in preset.Slots)
        {
            if (assign.SlotIndex is < 0 or >= MaxSlots) continue;
            var ep = _config.Endpoints.FirstOrDefault(e => e.Id == assign.EndpointId);
            if (ep is null) continue;
            AllSlots[assign.SlotIndex].Assign(ep, assign.ChannelIndex, DetermineQualityForSlot(assign.SlotIndex));
        }

        CaptureSavedLayoutSnapshot();
        LayoutVisualChanged?.Invoke();
    }

    public (string SuggestedName, int DistinctSiteCount, int AssignedSlotCount) GetSuggestedIntegratedPresetInfo()
    {
        var names = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assignedCount = 0;

        foreach (var s in AllSlots)
        {
            if (!s.IsAssigned || string.IsNullOrWhiteSpace(s.EndpointId))
                continue;
            assignedCount++;
            if (seenIds.Add(s.EndpointId))
            {
                var ep = _config.Endpoints.FirstOrDefault(e => e.Id == s.EndpointId);
                if (ep is not null)
                    names.Add(ep.DisplayLabel);
            }
        }

        var suggested = names.Count switch
        {
            0 => $"多點整合 ({GridLayoutHelper.ToDisplayName(CurrentLayout)})",
            1 => $"{names[0]} 自訂視牆",
            2 => $"{names[0]} + {names[1]}",
            _ => $"{names[0]} + {names[1]} 等 {names.Count} 站整合"
        };
        return (suggested, seenIds.Count, assignedCount);
    }

    public void SaveCurrentLayoutInPlace()
    {
        var currentSlots = BuildCurrentSlotAssignments();

        // Case 1: Basic single DVR endpoint without mixing other endpoints -> remember custom slot positions only
        if (!string.IsNullOrWhiteSpace(_activeSourceEndpointId))
        {
            var ep = _config.Endpoints.FirstOrDefault(e => e.Id == _activeSourceEndpointId);
            if (ep is null)
                return;

            ep.SavedSlots = currentSlots;
            ep.LastSelectedGridMode = CurrentLayout;
            SaveConfigSafe();
            CaptureSavedLayoutSnapshot();
            ActivityStatusText = $"✅ 已記憶「{ep.DisplayLabel}」的畫面位置與分割設定";
            return;
        }

        // Case 2: Existing multi-site integrated preset -> save updated slots & grid mode
        if (!string.IsNullOrWhiteSpace(_activeSourcePresetId))
        {
            var preset = _config.Presets.FirstOrDefault(p => p.Id == _activeSourcePresetId);
            if (preset is null)
                return;

            preset.AllowDragReorder = AllowDragReorder;
            preset.GridMode = CurrentLayout;
            preset.LastSelectedGridMode = CurrentLayout;
            preset.AutoFitGrid = false;
            preset.Slots = currentSlots;

            // Refresh sidebar preset card (updates "X 路" and GridMode display)
            var idx = Presets.IndexOf(preset);
            if (idx >= 0)
            {
                Presets.RemoveAt(idx);
                Presets.Insert(idx, preset);
                SelectedPreset = preset;
            }

            SaveConfigSafe();
            CaptureSavedLayoutSnapshot();
            ActivityStatusText = $"✅ 已儲存整合站點「{preset.Name}」的畫面配置（{currentSlots.Count} 路）";
        }
    }

    public void SaveCurrentLayoutAsNewPreset(string presetName)
    {
        var trimmed = presetName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            trimmed = GetSuggestedIntegratedPresetInfo().SuggestedName;

        var currentSlots = BuildCurrentSlotAssignments();
        var newPreset = new LayoutPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = trimmed,
            GridMode = CurrentLayout,
            LastSelectedGridMode = CurrentLayout,
            AllowDragReorder = AllowDragReorder,
            AutoFitGrid = false,
            Slots = currentSlots
        };

        _config.Presets.Add(newPreset);
        Presets.Add(newPreset);

        // Switch active context smoothly to the newly created integrated preset without interrupting live streams
        SelectedPreset = newPreset;
        _activeSourcePresetId = newPreset.Id;
        _activeSourceEndpointId = null;
        _config.ActivePresetId = newPreset.Id;
        _config.ActiveEndpointId = null;

        UpdateActiveSiteBanner();
        SaveConfigSafe();
        CaptureSavedLayoutSnapshot();
        ActivityStatusText = $"✅ 已另存為多點整合站點「{newPreset.Name}」（{currentSlots.Count} 路）";
    }

    private List<LayoutSlotAssignment> BuildCurrentSlotAssignments()
    {
        var list = new List<LayoutSlotAssignment>();
        for (var i = 0; i < AllSlots.Count; i++)
        {
            var s = AllSlots[i];
            if (s.IsAssigned && !string.IsNullOrWhiteSpace(s.EndpointId))
            {
                list.Add(new LayoutSlotAssignment
                {
                    SlotIndex = i,
                    EndpointId = s.EndpointId,
                    ChannelIndex = s.ChannelIndex
                });
            }
        }
        return list;
    }

    private void CaptureSavedLayoutSnapshot()
    {
        for (var i = 0; i < MaxSlots && i < AllSlots.Count; i++)
        {
            var s = AllSlots[i];
            _savedSlotsSnapshot[i] = s.IsAssigned && !string.IsNullOrWhiteSpace(s.EndpointId)
                ? (s.EndpointId, s.ChannelIndex)
                : (null, -1);
        }

        HasUnsavedLayoutChanges = false;
        UpdateSaveButtonMetadata();
    }

    private void RecomputeLayoutDirtyState()
    {
        var dirty = false;
        for (var i = 0; i < MaxSlots && i < AllSlots.Count; i++)
        {
            var s = AllSlots[i];
            var curEp = s.IsAssigned && !string.IsNullOrWhiteSpace(s.EndpointId) ? s.EndpointId : null;
            var curCh = curEp is not null ? s.ChannelIndex : -1;
            var (snapEp, snapCh) = _savedSlotsSnapshot[i];

            if (!string.Equals(curEp, snapEp, StringComparison.OrdinalIgnoreCase) || curCh != snapCh)
            {
                dirty = true;
                break;
            }
        }

        HasUnsavedLayoutChanges = dirty;
        UpdateSaveButtonMetadata();
    }

    private void UpdateSaveButtonMetadata()
    {
        if (RequiresNewPresetNameOnSave)
        {
            SaveLayoutButtonText = "💾 另存整合";
            SaveLayoutButtonToolTip = "偵測到基本站點已加入其他站點畫面，點擊輸入名稱並儲存為多點整合站點";
        }
        else if (!string.IsNullOrWhiteSpace(_activeSourceEndpointId))
        {
            SaveLayoutButtonText = "💾 儲存位置";
            SaveLayoutButtonToolTip = "記憶此站點目前的畫面位置與排列順序";
        }
        else
        {
            SaveLayoutButtonText = "💾 儲存配置";
            SaveLayoutButtonToolTip = "儲存此多點整合站點的畫面位置與通道配置";
        }
    }

    private void UpdateActiveSiteBanner()
    {
        var siteName = "未選擇站點";
        if (!string.IsNullOrWhiteSpace(_activeSourceEndpointId))
        {
            var ep = _config.Endpoints.FirstOrDefault(e => e.Id == _activeSourceEndpointId);
            if (ep is not null) siteName = ep.DisplayLabel;
        }
        else if (!string.IsNullOrWhiteSpace(_activeSourcePresetId))
        {
            var preset = _config.Presets.FirstOrDefault(p => p.Id == _activeSourcePresetId);
            if (preset is not null) siteName = preset.Name;
        }

        var modePrefix = IsPlaybackMode ? "[回放] " : "";
        ActiveSiteBanner = $"{modePrefix}{siteName} · {GridLayoutHelper.ToDisplayName(CurrentLayout)}";
    }

    private void PersistCurrentSlotsIfPreset()
    {
        if (string.IsNullOrWhiteSpace(_activeSourcePresetId) || SelectedPreset is null || SelectedPreset.Id != _activeSourcePresetId)
            return;

        SelectedPreset.AllowDragReorder = AllowDragReorder;
        SelectedPreset.Slots.Clear();
        for (var i = 0; i < AllSlots.Count; i++)
        {
            var s = AllSlots[i];
            if (s.IsAssigned && !string.IsNullOrWhiteSpace(s.EndpointId))
            {
                SelectedPreset.Slots.Add(new LayoutSlotAssignment
                {
                    SlotIndex = i,
                    EndpointId = s.EndpointId,
                    ChannelIndex = s.ChannelIndex
                });
            }
        }
        SaveConfigSafe();
    }

    private void SaveConfigSafe()
    {
        try { _configStore.Save(_config); } catch { }
    }

    public async Task<CloudLicenseFetchResult> SaveAndVerifyCloudLicenseAsync(string? apiUrl, string? activationCode)
    {
        _config.LicenseApiUrl = string.IsNullOrWhiteSpace(apiUrl) ? null : apiUrl.Trim();
        _config.LicenseActivationCode = string.IsNullOrWhiteSpace(activationCode) ? null : activationCode.Trim();
        SaveConfigSafe();

        _cloudLicenseClient.Configure(_config.LicenseApiUrl, _config.LicenseActivationCode);
        return await _cloudLicenseClient.FetchAndApplyAsync();
    }

    public async ValueTask DisposeAsync()
    {
        StopPlaybackTransportLoop();
        _config.WasPlayingOnLastClose = IsPlaying;
        _config.WasFullScreenOnLastClose = IsFullScreen;
        SaveConfigSafe();
        _cloudLicenseClient.Dispose();
        _aiEngine.Dispose();
        _audioEngine.Dispose();
        await _coordinator.DisposeAsync();
        foreach (var slot in AllSlots)
            await slot.DisposeAsync();
        await OmniTunnelSessionPool.ShutdownAllAsync();
        TutkTunnelSessionPool.ShutdownAll();
        TutkNativeLibrary.Shutdown();
        HikvisionSdkNative.Shutdown();
        DahuaSdkNative.Shutdown();
    }
}
