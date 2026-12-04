using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OmniWatch.AI.Inference;
using OmniWatch.AI.Models;
using OmniWatch.AI.Services;
using OmniWatch.App.ViewModels;

namespace OmniWatch.App.Views;

public sealed class PlateCandidateRowItem
{
    public int Rank { get; }
    public string PlateNumber { get; }
    public float Confidence { get; }
    public string SourceNote { get; }

    public string RankText => $"#{Rank}";
    public double ConfidencePercent => Math.Clamp(Confidence * 100.0, 0, 100);
    public string ConfidenceText => $"{Confidence:P0}";

    public IBrush RankBadgeBrush => Rank switch
    {
        1 => new SolidColorBrush(Color.Parse("#FACC15")),
        2 => new SolidColorBrush(Color.Parse("#CBD5E1")),
        3 => new SolidColorBrush(Color.Parse("#FDBA74")),
        _ => new SolidColorBrush(Color.Parse("#64748B"))
    };

    public IBrush RowBorderBrush => Rank == 1
        ? new SolidColorBrush(Color.Parse("#FACC15"))
        : new SolidColorBrush(Color.Parse("#24344D"));

    public IBrush ConfidenceBrush => Confidence switch
    {
        >= 0.78f => new SolidColorBrush(Color.Parse("#34D399")),
        >= 0.58f => new SolidColorBrush(Color.Parse("#38BDF8")),
        _ => new SolidColorBrush(Color.Parse("#FBBF24"))
    };

    public PlateCandidateRowItem(int rank, TaiwanPlateRecognizer.PlateCandidate cand)
    {
        Rank = rank;
        PlateNumber = cand.PlateNumber;
        Confidence = cand.Confidence;
        SourceNote = cand.SourceNote;
    }
}

public sealed class FaceHighlightItem : IDisposable
{
    public Bitmap Portrait { get; }
    public string Caption { get; }

    public FaceHighlightItem(Bitmap portrait, string caption)
    {
        Portrait = portrait;
        Caption = caption;
    }

    public void Dispose() => Portrait.Dispose();
}

public partial class ForensicEnhanceWindow : Window
{
    private readonly MainWindowViewModel _mainVm;
    private readonly string _endpointId;
    private readonly string _endpointName;
    private readonly int _channelIndex;
    private readonly long _timestampUnix;
    private readonly byte[] _sourceFrameBgra;
    private readonly int _sourceFrameWidth;
    private readonly int _sourceFrameHeight;
    private readonly float _normX;
    private readonly float _normY;
    private readonly float _normW;
    private readonly float _normH;
    private readonly Action<string>? _onSearchPlateRequested;

    private readonly ObservableCollection<PlateCandidateRowItem> _plateItems = [];
    private readonly ObservableCollection<FaceHighlightItem> _faceItems = [];

    // Debounce timers: fast live preview update (70ms) + automatic AI re-recognition after settling (450ms)
    private readonly DispatcherTimer _livePreviewTimer;
    private readonly DispatcherTimer _autoAnalyzeTimer;

    // Unmodified raw ROI crop used as the reference canvas for 4-point corner placement
    private EnhancedImageResult? _baseRoiCrop;
    private EnhancedImageResult? _lastEnhanced;
    private WriteableBitmap? _origPreviewBmp;
    private WriteableBitmap? _enhPreviewBmp;
    private CancellationTokenSource? _previewCts;
    private bool _suppressSliderEvents;
    private bool _isAnalyzing;

    public ForensicEnhanceWindow(
        MainWindowViewModel mainVm,
        string endpointId,
        string endpointName,
        int channelIndex,
        long timestampUnix,
        byte[] sourceFrameBgra,
        int sourceFrameWidth,
        int sourceFrameHeight,
        float normX,
        float normY,
        float normW,
        float normH,
        Action<string>? onSearchPlateRequested = null)
    {
        InitializeComponent();
        _mainVm = mainVm;
        _endpointId = endpointId;
        _endpointName = endpointName;
        _channelIndex = channelIndex;
        _timestampUnix = timestampUnix;
        _sourceFrameBgra = sourceFrameBgra;
        _sourceFrameWidth = sourceFrameWidth;
        _sourceFrameHeight = sourceFrameHeight;
        _normX = normX;
        _normY = normY;
        _normW = normW;
        _normH = normH;
        _onSearchPlateRequested = onSearchPlateRequested;

        PlateCandidatesList.ItemsSource = _plateItems;
        FaceHighlightsList.ItemsSource = _faceItems;

        _livePreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        _livePreviewTimer.Tick += async (_, _) =>
        {
            _livePreviewTimer.Stop();
            await UpdateEnhancedPreviewOnlyAsync();
        };

        _autoAnalyzeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _autoAnalyzeTimer.Tick += async (_, _) =>
        {
            _autoAnalyzeTimer.Stop();
            await RunEnhanceAndAnalyzeAsync();
        };

        QuadOverlay.IsQuadActive = QuadLocatorCheck.IsChecked == true;
        QuadOverlay.QuadChanged += () =>
        {
            // Real-time warp preview while dragging any of the 4 corners!
            _autoAnalyzeTimer.Stop();
            _livePreviewTimer.Stop();
            _livePreviewTimer.Start();
        };
        QuadOverlay.QuadCommitted += () =>
        {
            // Immediately run deep OCR re-recognition once the user drops the corner handle
            _livePreviewTimer.Stop();
            _autoAnalyzeTimer.Stop();
            _ = RunEnhanceAndAnalyzeAsync();
        };

        int rawW = Math.Max(1, (int)MathF.Round(normW * sourceFrameWidth));
        int rawH = Math.Max(1, (int)MathF.Round(normH * sourceFrameHeight));
        var localTime = DateTimeOffset.FromUnixTimeSeconds(timestampUnix).LocalDateTime;
        SourceInfoText.Text = $"{endpointName} · CH{channelIndex + 1:D2} · {localTime:yyyy/MM/dd HH:mm:ss} · 原圖 {sourceFrameWidth}×{sourceFrameHeight} · 框選區域 {rawW}×{rawH} px";

        ApplyPreset(EnhancementPreset.AutoBest, triggerAnalyze: false);
        Opened += async (_, _) =>
        {
            PrepareBaseRoiPreview();
            await RunEnhanceAndAnalyzeAsync();
        };
        Closed += (_, _) => DisposeResources();
    }

    // Parameterless constructor for Avalonia XAML previewer safety
    public ForensicEnhanceWindow() : this(new MainWindowViewModel(), "", "", 0, 0, [], 1, 1, 0, 0, 1, 1)
    {
    }

    private void PrepareBaseRoiPreview()
    {
        if (_sourceFrameBgra.Length == 0) return;

        int rawMax = Math.Max(
            (int)MathF.Round(_normW * _sourceFrameWidth),
            (int)MathF.Round(_normH * _sourceFrameHeight));
        double autoUpscale = rawMax < 120 ? 4.0 : rawMax < 260 ? 3.0 : 2.0;

        _baseRoiCrop = ForensicImageEnhancer.CropRegion(
            _sourceFrameBgra, _sourceFrameWidth, _sourceFrameHeight,
            _normX, _normY, _normW, _normH,
            upscaleFactor: autoUpscale,
            rotationDegrees: 0,
            maxDimension: 1200);

        _origPreviewBmp?.Dispose();
        _origPreviewBmp = CreateBitmapFromBgra(_baseRoiCrop.BgraPixels, _baseRoiCrop.Width, _baseRoiCrop.Height);
        OriginalPreviewImage.Source = _origPreviewBmp;
        OriginalLabel.Text = $"原始範圍（{_baseRoiCrop.Width}×{_baseRoiCrop.Height}）";
        QuadOverlay.SetImagePixelSize(new PixelSize(_baseRoiCrop.Width, _baseRoiCrop.Height));
    }

    private void ApplyPreset(EnhancementPreset preset, bool triggerAnalyze)
    {
        var opt = ForensicImageEnhancer.GetPreset(preset);
        _suppressSliderEvents = true;
        GammaSlider.Value = opt.Gamma;
        ContrastSlider.Value = opt.Contrast;
        SharpenSlider.Value = opt.SharpenStrength;
        DenoiseSlider.Value = opt.DenoiseStrength;
        UpdateSliderValueLabels();
        _suppressSliderEvents = false;

        if (triggerAnalyze)
            _ = RunEnhanceAndAnalyzeAsync();
    }

    private void UpdateSliderValueLabels()
    {
        RotationValText.Text = $"{RotationSlider.Value:F1}°";
        HorizKeystoneValText.Text = $"{HorizKeystoneSlider.Value:+0.00;-0.00;0.00}";
        VertKeystoneValText.Text = $"{VertKeystoneSlider.Value:+0.00;-0.00;0.00}";
        GammaValText.Text = $"{GammaSlider.Value:F2}";
        ContrastValText.Text = $"{ContrastSlider.Value:F2}";
        SharpenValText.Text = $"{SharpenSlider.Value:F2}";
        DenoiseValText.Text = $"{DenoiseSlider.Value:F2}";
    }

    private ImageEnhanceOptions ReadCurrentOptions()
    {
        int rawMax = Math.Max(
            (int)MathF.Round(_normW * _sourceFrameWidth),
            (int)MathF.Round(_normH * _sourceFrameHeight));
        double autoUpscale = rawMax < 120 ? 4.0 : rawMax < 260 ? 3.0 : 2.0;

        return new ImageEnhanceOptions(
            UpscaleFactor: autoUpscale,
            RotationDegrees: RotationSlider.Value,
            HorizontalKeystone: HorizKeystoneSlider.Value,
            VerticalKeystone: VertKeystoneSlider.Value,
            Gamma: GammaSlider.Value,
            Contrast: ContrastSlider.Value,
            SharpenStrength: SharpenSlider.Value,
            DenoiseStrength: DenoiseSlider.Value,
            EnableLocalContrast: true);
    }

    private bool ShouldUseQuadWarp() =>
        QuadOverlay.IsQuadActive && QuadOverlay.HasUserAdjusted && _baseRoiCrop is not null;

    private EnhancedImageResult BuildEnhancedImage(ImageEnhanceOptions options)
    {
        EnhancedImageResult rectified;

        if (ShouldUseQuadWarp() && _baseRoiCrop is not null)
        {
            // Exact 4-point Homography perspective rectification from user-placed corner handles!
            rectified = ForensicImageEnhancer.WarpQuadPerspective(
                _baseRoiCrop.BgraPixels,
                _baseRoiCrop.Width,
                _baseRoiCrop.Height,
                QuadOverlay.TopLeft,
                QuadOverlay.TopRight,
                QuadOverlay.BottomRight,
                QuadOverlay.BottomLeft,
                minOutWidth: 420,
                maxDimension: 1200);

            // Allow fine rotation/keystone tweaking even on top of 4-point warp if user adjusts sliders
            if (Math.Abs(options.RotationDegrees) > 0.05 ||
                Math.Abs(options.HorizontalKeystone) > 0.005 ||
                Math.Abs(options.VerticalKeystone) > 0.005)
            {
                rectified = ForensicImageEnhancer.CropRegion(
                    rectified.BgraPixels, rectified.Width, rectified.Height,
                    0f, 0f, 1f, 1f,
                    upscaleFactor: 1.0,
                    rotationDegrees: options.RotationDegrees,
                    maxDimension: 1200,
                    horizontalKeystone: options.HorizontalKeystone,
                    verticalKeystone: options.VerticalKeystone);
            }
        }
        else
        {
            rectified = ForensicImageEnhancer.CropRegion(
                _sourceFrameBgra, _sourceFrameWidth, _sourceFrameHeight,
                _normX, _normY, _normW, _normH,
                upscaleFactor: options.UpscaleFactor,
                rotationDegrees: options.RotationDegrees,
                maxDimension: 1200,
                horizontalKeystone: options.HorizontalKeystone,
                verticalKeystone: options.VerticalKeystone);
        }

        return ForensicImageEnhancer.EnhanceBgraBuffer(rectified.BgraPixels, rectified.Width, rectified.Height, options);
    }

    private void OnSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderEvents || RotationValText is null) return;
        UpdateSliderValueLabels();

        // Auto-update enhanced preview immediately (70ms debounce), then auto re-recognize after user stops dragging (450ms)
        _livePreviewTimer.Stop();
        _livePreviewTimer.Start();
        _autoAnalyzeTimer.Stop();
        _autoAnalyzeTimer.Start();
    }

    private void OnQuadLocatorToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (QuadOverlay is null) return;
        QuadOverlay.IsQuadActive = QuadLocatorCheck.IsChecked == true;
        _livePreviewTimer.Stop();
        _livePreviewTimer.Start();
        _autoAnalyzeTimer.Stop();
        _autoAnalyzeTimer.Start();
    }

    private void OnResetQuadClick(object? sender, RoutedEventArgs e)
    {
        QuadOverlay.ResetCorners();
        _livePreviewTimer.Stop();
        _autoAnalyzeTimer.Stop();
        _ = RunEnhanceAndAnalyzeAsync();
    }

    private void OnResetGeometryClick(object? sender, RoutedEventArgs e)
    {
        _suppressSliderEvents = true;
        RotationSlider.Value = 0;
        HorizKeystoneSlider.Value = 0;
        VertKeystoneSlider.Value = 0;
        UpdateSliderValueLabels();
        _suppressSliderEvents = false;
        QuadOverlay.ResetCorners();
        _livePreviewTimer.Stop();
        _autoAnalyzeTimer.Stop();
        _ = RunEnhanceAndAnalyzeAsync();
    }

    private void OnPresetAutoClick(object? sender, RoutedEventArgs e) => ApplyPreset(EnhancementPreset.AutoBest, triggerAnalyze: true);
    private void OnPresetNightPlateClick(object? sender, RoutedEventArgs e) => ApplyPreset(EnhancementPreset.NightPlateAntiGlare, triggerAnalyze: true);
    private void OnPresetFaceClick(object? sender, RoutedEventArgs e) => ApplyPreset(EnhancementPreset.FaceClarity, triggerAnalyze: true);
    private void OnPresetSharpenClick(object? sender, RoutedEventArgs e) => ApplyPreset(EnhancementPreset.ExtremeSharpen, triggerAnalyze: true);
    private async void OnReAnalyzeClick(object? sender, RoutedEventArgs e) => await RunEnhanceAndAnalyzeAsync();

    private async Task UpdateEnhancedPreviewOnlyAsync()
    {
        if (_sourceFrameBgra.Length == 0)
            return;

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;

        var options = ReadCurrentOptions();
        bool usingQuad = ShouldUseQuadWarp();

        try
        {
            var enhanced = await Task.Run(() => BuildEnhancedImage(options), ct);
            if (ct.IsCancellationRequested) return;

            _lastEnhanced = enhanced;
            _enhPreviewBmp?.Dispose();
            _enhPreviewBmp = CreateBitmapFromBgra(enhanced.BgraPixels, enhanced.Width, enhanced.Height);
            EnhancedPreviewImage.Source = _enhPreviewBmp;
            EnhancedLabel.Text = usingQuad
                ? $"📐 4點校正清晰化結果（{enhanced.Width}×{enhanced.Height}）"
                : $"清晰化增強結果（{enhanced.Width}×{enhanced.Height}）";
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunEnhanceAndAnalyzeAsync()
    {
        if (_isAnalyzing || _sourceFrameBgra.Length == 0)
            return;

        _livePreviewTimer.Stop();
        _autoAnalyzeTimer.Stop();
        _isAnalyzing = true;
        ReAnalyzeBtn.IsEnabled = false;
        PlateCountBadge.Text = "深度辨識中...";
        ObjectSummaryText.Text = "分析中...";
        StatusText.Text = ShouldUseQuadWarp()
            ? "正在依 4 點定位進行透視拉正、清晰化與車牌／人臉深度辨識..."
            : "正在執行雙三次超取樣清晰化與車牌／人臉深度推論...";

        var options = ReadCurrentOptions();
        bool usingQuad = ShouldUseQuadWarp();

        try
        {
            var (enhanced, analysis) = await Task.Run(() =>
            {
                var enh = BuildEnhancedImage(options);
                var res = _mainVm.AiEngine.AnalyzeForensicRegion(
                    enh.BgraPixels, enh.Width, enh.Height, _mainVm.ConfiguredAiModelsDirectory);
                return (enh, res);
            });

            _lastEnhanced = enhanced;

            _enhPreviewBmp?.Dispose();
            _enhPreviewBmp = CreateBitmapFromBgra(enhanced.BgraPixels, enhanced.Width, enhanced.Height);
            EnhancedPreviewImage.Source = _enhPreviewBmp;
            EnhancedLabel.Text = usingQuad
                ? $"📐 4點校正清晰化結果（{enhanced.Width}×{enhanced.Height}）"
                : $"清晰化增強結果（{enhanced.Width}×{enhanced.Height}）";

            _plateItems.Clear();
            int rank = 1;
            foreach (var cand in analysis.PlateCandidates)
                _plateItems.Add(new PlateCandidateRowItem(rank++, cand));

            NoPlateHintText.IsVisible = _plateItems.Count == 0;
            PlateCountBadge.Text = _plateItems.Count > 0 ? $"共 {_plateItems.Count} 組可能車牌" : "未偵測到車牌";

            DisposeFaceItems();
            int faceIdx = 1;
            foreach (var face in analysis.FaceHighlights)
            {
                var bmp = CreateBitmapFromBgra(face.BgraPixels, face.Width, face.Height);
                _faceItems.Add(new FaceHighlightItem(bmp, $"人臉特寫 #{faceIdx++}"));
            }

            int people = analysis.DetectedObjects.Count(o => o.Category == DetectionCategory.Person);
            int vehicles = analysis.DetectedObjects.Count(o => o.Category == DetectionCategory.Vehicle);
            ObjectSummaryText.Text = $"人員 {people} · 車輛 {vehicles} · 人臉特寫 {_faceItems.Count}";
            NoFaceHintText.IsVisible = _faceItems.Count == 0;
            StatusText.Text = $"{analysis.Summary}（拖曳左圖 1/2/3/4 四角點或微調滑桿皆會即時更新並重辨）";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"區域清晰化分析錯誤：{ex.Message}";
        }
        finally
        {
            _isAnalyzing = false;
            ReAnalyzeBtn.IsEnabled = true;
        }
    }

    private async void OnCopyPlateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlateCandidateRowItem item })
            return;

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(item.PlateNumber);
            StatusText.Text = $"📋 已複製車牌號碼：{item.PlateNumber}";
        }
    }

    private void OnSavePlateEventClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlateCandidateRowItem item })
            return;

        try
        {
            string? thumbPath = null;
            if (_lastEnhanced is not null)
            {
                var dt = DateTimeOffset.FromUnixTimeSeconds(_timestampUnix).LocalDateTime;
                var dir = Path.Combine(_mainVm.AiEngine.ThumbnailRootDirectory, dt.ToString("yyyyMMdd"));
                var file = $"Forensic_{item.PlateNumber.Replace("-", "")}_CH{_channelIndex + 1:D2}_{dt:HHmmss}.png";
                thumbPath = Path.Combine(dir, file);
                PngThumbnailWriter.SaveScaledPng(_lastEnhanced.BgraPixels, _lastEnhanced.Width, _lastEnhanced.Height, thumbPath, maxWidth: 640);
            }

            var ev = new AiDetectionEvent
            {
                EndpointId = _endpointId,
                EndpointName = _endpointName,
                ChannelIndex = _channelIndex,
                Category = DetectionCategory.LicensePlate,
                Label = "鑑識確認車牌",
                PlateNumber = item.PlateNumber,
                Confidence = item.Confidence,
                TimestampUnix = _timestampUnix,
                ThumbnailPath = thumbPath
            };
            _mainVm.EventDatabase.InsertEvent(ev);
            StatusText.Text = $"💾 已將確認車牌 [{item.PlateNumber}]（{item.ConfidenceText}）與清晰化圖片建檔至事件資料庫";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"建檔失敗：{ex.Message}";
        }
    }

    private void OnSearchPlateHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlateCandidateRowItem item })
            return;

        _onSearchPlateRequested?.Invoke(item.PlateNumber);
        StatusText.Text = $"🔍 已帶入車牌 [{item.PlateNumber}] 開啟智慧搜尋歷史紀錄";
    }

    private void OnSaveEnhancedImageClick(object? sender, RoutedEventArgs e)
    {
        if (_lastEnhanced is null)
        {
            StatusText.Text = "尚無可儲存的清晰化影像";
            return;
        }

        try
        {
            var dir = Path.Combine(_mainVm.SnapshotDirectory, "Enhanced");
            Directory.CreateDirectory(dir);
            var dt = DateTimeOffset.FromUnixTimeSeconds(_timestampUnix).LocalDateTime;
            var plateTag = _plateItems.FirstOrDefault()?.PlateNumber.Replace("-", "") ?? "ROI";
            var path = Path.Combine(dir, $"Enhanced_{plateTag}_CH{_channelIndex + 1:D2}_{dt:yyyyMMdd_HHmmss}.png");
            PngThumbnailWriter.SaveScaledPng(_lastEnhanced.BgraPixels, _lastEnhanced.Width, _lastEnhanced.Height, path, maxWidth: 1200);
            StatusText.Text = $"📷 已儲存清晰化高畫質圖片：{path}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"儲存圖片失敗：{ex.Message}";
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private static WriteableBitmap CreateBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        using var fb = bmp.Lock();
        int srcStride = width * 4;
        if (fb.RowBytes == srcStride)
        {
            Marshal.Copy(bgra, 0, fb.Address, bgra.Length);
        }
        else
        {
            int copyBytes = Math.Min(fb.RowBytes, srcStride);
            for (int y = 0; y < height; y++)
                Marshal.Copy(bgra, y * srcStride, fb.Address + y * fb.RowBytes, copyBytes);
        }
        return bmp;
    }

    private void DisposeFaceItems()
    {
        foreach (var item in _faceItems)
            item.Dispose();
        _faceItems.Clear();
    }

    private void DisposeResources()
    {
        _livePreviewTimer.Stop();
        _autoAnalyzeTimer.Stop();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        DisposeFaceItems();
        _origPreviewBmp?.Dispose();
        _origPreviewBmp = null;
        _enhPreviewBmp?.Dispose();
        _enhPreviewBmp = null;
    }
}
