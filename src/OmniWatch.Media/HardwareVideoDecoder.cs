using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// FFmpeg hardware-accelerated H.264/H.265 decoder prioritizing Windows D3D11VA,
/// with automatic graceful fallback to low-latency multi-threaded software decoding.
/// Automatically reinitializes cleanly on codec or stream-resolution switches (Sub <-> Main).
/// </summary>
public sealed unsafe class HardwareVideoDecoder : IDisposable
{
    private readonly bool _preferHardware;
    private AVCodecContext* _codecCtx;
    private AVBufferRef* _hwDeviceCtx;
    private AVFrame* _frame;
    private AVFrame* _swFrame;
    private AVPacket* _packet;
    private SwsContext* _swsCtx;
    private AVCodecContext_get_format? _getFormatDelegate;

    private VideoCodecType _currentCodec = VideoCodecType.Unknown;
    private AVPixelFormat _swsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
    private int _swsSrcWidth;
    private int _swsSrcHeight;
    private bool _waitingForKeyFrame = true;
    private bool _disposed;

    public bool IsHardwareActive { get; private set; }
    public string DecoderLabel { get; private set; } = "未啟動";

    public HardwareVideoDecoder(bool preferHardware = true)
    {
        _preferHardware = preferHardware;
    }

    public void RequestKeyFrameSync()
    {
        _waitingForKeyFrame = true;
    }

    public DecodedBgraFrame? Decode(EncodedVideoFrame encoded)
    {
        if (_disposed || !FFmpegBootstrap.IsInitialized || encoded.Payload.Length == 0)
            return null;

        if (encoded.Codec == VideoCodecType.Unknown)
            return null;

        if (_currentCodec != encoded.Codec || _codecCtx == null)
        {
            if (!InitializeCodec(encoded.Codec))
                return null;
            _waitingForKeyFrame = true;
        }

        if (_waitingForKeyFrame)
        {
            if (!encoded.IsKeyFrame)
                return null;
            _waitingForKeyFrame = false;
        }

        fixed (byte* payloadPtr = encoded.Payload)
        {
            ffmpeg.av_packet_unref(_packet);
            _packet->data = payloadPtr;
            _packet->size = encoded.Payload.Length;
            _packet->pts = (long)encoded.Pts;
            _packet->flags = encoded.IsKeyFrame ? ffmpeg.AV_PKT_FLAG_KEY : 0;

            var sendRet = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
            // Reset pointer before unref since memory is owned by managed byte[]
            _packet->data = null;
            _packet->size = 0;

            if (sendRet < 0)
                return null;
        }

        DecodedBgraFrame? latest = null;
        while (true)
        {
            var recvRet = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
            if (recvRet == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recvRet == ffmpeg.AVERROR_EOF)
                break;
            if (recvRet < 0)
                break;

            latest = ConvertFrameToBgra(_frame, encoded.Codec, encoded.Quality, encoded.BlockTimestampUnix);
            ffmpeg.av_frame_unref(_frame);
        }

        return latest;
    }

    private bool InitializeCodec(VideoCodecType codecType)
    {
        ReleaseCodecResources();

        var codecId = codecType switch
        {
            VideoCodecType.H264 => AVCodecID.AV_CODEC_ID_H264,
            VideoCodecType.H265 => AVCodecID.AV_CODEC_ID_HEVC,
            _ => AVCodecID.AV_CODEC_ID_NONE
        };

        if (codecId == AVCodecID.AV_CODEC_ID_NONE)
            return false;

        var codec = ffmpeg.avcodec_find_decoder(codecId);
        if (codec == null)
            return false;

        _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
        if (_codecCtx == null)
            return false;

        _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _codecCtx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
        _codecCtx->thread_count = 2;

        IsHardwareActive = false;
        if (_preferHardware && OperatingSystem.IsWindows())
        {
            AVBufferRef* hwCtx = null;
            if (ffmpeg.av_hwdevice_ctx_create(&hwCtx, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0) >= 0 && hwCtx != null)
            {
                _hwDeviceCtx = hwCtx;
                _codecCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceCtx);
                _getFormatDelegate = SelectD3D11PixelFormat;
                _codecCtx->get_format = _getFormatDelegate;
                IsHardwareActive = true;
            }
        }

        if (ffmpeg.avcodec_open2(_codecCtx, codec, null) < 0)
        {
            // Fallback to pure software decode if HW init failed
            if (IsHardwareActive)
            {
                ReleaseCodecResources();
                _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
                if (_codecCtx == null) return false;
                _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
                _codecCtx->thread_count = 2;
                IsHardwareActive = false;
                if (ffmpeg.avcodec_open2(_codecCtx, codec, null) < 0)
                {
                    ReleaseCodecResources();
                    return false;
                }
            }
            else
            {
                ReleaseCodecResources();
                return false;
            }
        }

        _frame = ffmpeg.av_frame_alloc();
        _swFrame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        _currentCodec = codecType;

        var codecLabel = codecType == VideoCodecType.H265 ? "H.265" : "H.264";
        DecoderLabel = IsHardwareActive ? $"{codecLabel} · D3D11VA GPU" : $"{codecLabel} · CPU";
        return true;
    }

    private static AVPixelFormat SelectD3D11PixelFormat(AVCodecContext* ctx, AVPixelFormat* pixFmts)
    {
        for (var p = pixFmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p == AVPixelFormat.AV_PIX_FMT_D3D11)
                return *p;
        }
        return *pixFmts;
    }

    private DecodedBgraFrame? ConvertFrameToBgra(AVFrame* decodedFrame, VideoCodecType codec, StreamQualityProfile quality, long blockTimestampUnix)
    {
        AVFrame* srcFrame = decodedFrame;
        var usedHw = false;

        if ((AVPixelFormat)decodedFrame->format == AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            ffmpeg.av_frame_unref(_swFrame);
            if (ffmpeg.av_hwframe_transfer_data(_swFrame, decodedFrame, 0) < 0)
                return null;
            srcFrame = _swFrame;
            usedHw = true;
        }

        var w = srcFrame->width;
        var h = srcFrame->height;
        var srcFmt = (AVPixelFormat)srcFrame->format;
        if (w <= 0 || h <= 0 || srcFmt == AVPixelFormat.AV_PIX_FMT_NONE)
            return null;

        if (_swsCtx == null || _swsSrcWidth != w || _swsSrcHeight != h || _swsSrcFmt != srcFmt)
        {
            if (_swsCtx != null)
            {
                ffmpeg.sws_freeContext(_swsCtx);
                _swsCtx = null;
            }

            _swsCtx = ffmpeg.sws_getContext(
                w, h, srcFmt,
                w, h, AVPixelFormat.AV_PIX_FMT_BGRA,
                (int)SwsFlags.SWS_FAST_BILINEAR,
                null, null, null);

            if (_swsCtx == null)
                return null;

            _swsSrcWidth = w;
            _swsSrcHeight = h;
            _swsSrcFmt = srcFmt;
        }

        var stride = w * 4;
        var bgra = GC.AllocateUninitializedArray<byte>(stride * h);

        fixed (byte* dstPtr = bgra)
        {
            var dstData = new byte_ptrArray4 { [0] = dstPtr };
            var dstLinesize = new int_array4 { [0] = stride };

            ffmpeg.sws_scale(
                _swsCtx,
                srcFrame->data,
                srcFrame->linesize,
                0,
                h,
                dstData,
                dstLinesize);
        }

        if (usedHw != IsHardwareActive)
        {
            IsHardwareActive = usedHw;
            var c = codec == VideoCodecType.H265 ? "H.265" : "H.264";
            DecoderLabel = usedHw ? $"{c} · D3D11VA GPU" : $"{c} · CPU";
        }

        return new DecodedBgraFrame
        {
            Width = w,
            Height = h,
            Stride = stride,
            BgraData = bgra,
            Codec = codec,
            Quality = quality,
            IsHardwareDecoded = usedHw,
            DecoderLabel = DecoderLabel,
            BlockTimestampUnix = blockTimestampUnix
        };
    }

    private void ReleaseCodecResources()
    {
        if (_swsCtx != null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }
        if (_packet != null)
        {
            var p = _packet;
            ffmpeg.av_packet_free(&p);
            _packet = null;
        }
        if (_frame != null)
        {
            var f = _frame;
            ffmpeg.av_frame_free(&f);
            _frame = null;
        }
        if (_swFrame != null)
        {
            var f = _swFrame;
            ffmpeg.av_frame_free(&f);
            _swFrame = null;
        }
        if (_codecCtx != null)
        {
            var c = _codecCtx;
            ffmpeg.avcodec_free_context(&c);
            _codecCtx = null;
        }
        if (_hwDeviceCtx != null)
        {
            var h = _hwDeviceCtx;
            ffmpeg.av_buffer_unref(&h);
            _hwDeviceCtx = null;
        }

        _swsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
        _swsSrcWidth = 0;
        _swsSrcHeight = 0;
        _currentCodec = VideoCodecType.Unknown;
        _getFormatDelegate = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseCodecResources();
    }
}
