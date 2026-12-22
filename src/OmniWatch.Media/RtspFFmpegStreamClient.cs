using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// Universal FFmpeg libavformat (LGPL) stream client supporting:
/// - Standard RTSP (TCP), ONVIF Profile S, Hikvision ISAPI/RTSP (live + remote playback),
///   Dahua CGI/RTSP (live + remote playback), XMeye Sofia/RTSP, Uniview UNV, and HLS (.m3u8) / HTTP-FLV.
/// - Automatic H.264/H.265 AVCC/HVCC -> Annex-B conversion &amp; SPS/PPS extradata injection for instant GPU decode.
/// - Native audio extraction (AAC with ADTS framing, G.711 A-law, G.711 u-law, LPCM) for live audio, denoising &amp; MP4 recording.
/// </summary>
public sealed class RtspFFmpegStreamClient : IDvrStreamClient, IDvrHighSpeedBackupClient
{
    public delegate Task<string> StreamUrlResolverDelegate(
        DvrEndpoint endpoint,
        int channelIndex,
        StreamQualityProfile quality,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken cancellationToken);

    private readonly StreamUrlResolverDelegate? _urlResolver;

    public RtspFFmpegStreamClient(StreamUrlResolverDelegate? urlResolver = null)
    {
        _urlResolver = urlResolver;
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
        if (!FFmpegBootstrap.IsInitialized)
            throw new InvalidOperationException(FFmpegBootstrap.StatusMessage);

        var channels = channelIndices.ToArray();
        if (channels.Length == 0)
            return;

        var audioSet = audioChannelIndices.Count > 0 ? new HashSet<int>(audioChannelIndices) : null;

        // Anti-lockout pre-gate for multi-channel NVRs (e.g. 16CH):
        // Verify credentials on the first channel before opening the remaining channels in parallel,
        // so a wrong password triggers at most 1 login attempt instead of 16 simultaneous failures.
        var firstChannelGate = channels.Length > 1
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        using var authAbortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        UnauthorizedAccessException? firstAuthError = null;

        var tasks = channels.Select((ch, orderIndex) =>
            Task.Run(async () =>
            {
                var token = authAbortCts.Token;
                bool isGateLeader = orderIndex == 0 && firstChannelGate is not null;

                if (orderIndex > 0 && firstChannelGate is not null)
                {
                    await firstChannelGate.Task.WaitAsync(token).ConfigureAwait(false);
                }

                var includeAudio = audioSet?.Contains(ch) == true && onAudioFrame is not null;
                try
                {
                    var url = _urlResolver is not null
                        ? await _urlResolver(endpoint, ch, quality, playbackStartUnix, playbackEndUnix, token).ConfigureAwait(false)
                        : BuildDefaultRtspUrl(endpoint, ch, quality);

                    var emittedVideo = false;
                    void TrackedVideoCallback(EncodedVideoFrame frame)
                    {
                        emittedVideo = true;
                        onVideoFrame(frame);
                    }

                    Action? onAuthVerified = isGateLeader
                        ? () => firstChannelGate!.TrySetResult(true)
                        : null;

                    try
                    {
                        RunChannelStream(
                            endpoint, ch, quality, url, includeAudio,
                            TrackedVideoCallback, onAudioFrame, onStatus,
                            playbackStartUnix, playbackEndUnix, token, onAuthVerified);
                    }
                    catch (Exception ex) when (ex is not UnauthorizedAccessException &&
                                               !token.IsCancellationRequested &&
                                               !emittedVideo &&
                                               playbackStartUnix > 0 &&
                                               quality == StreamQualityProfile.SubStream &&
                                               _urlResolver is not null)
                    {
                        // Many Hikvision / Dahua NVRs only record MainStream by default (no sub-stream recording track).
                        // Automatically fall back to MainStream playback URL while keeping reported Quality aligned with the slot.
                        var mainUrl = await _urlResolver(endpoint, ch, StreamQualityProfile.MainStream, playbackStartUnix, playbackEndUnix, token).ConfigureAwait(false);
                        if (string.Equals(mainUrl, url, StringComparison.Ordinal))
                            throw;

                        onStatus?.Invoke(new StreamStatusUpdate(
                            endpoint.Id, quality, StreamConnectionState.Connecting,
                            $"{endpoint.DisplayLabel} CH{ch + 1:D2} 無子碼流錄影，自動改為主碼流回放..."));

                        RunChannelStream(
                            endpoint, ch, quality, mainUrl, includeAudio,
                            onVideoFrame, onAudioFrame, onStatus,
                            playbackStartUnix, playbackEndUnix, token, onAuthVerified);
                    }
                }
                catch (UnauthorizedAccessException authEx)
                {
                    Interlocked.CompareExchange(ref firstAuthError, authEx, null);
                    firstChannelGate?.TrySetException(authEx);
                    try { authAbortCts.Cancel(); } catch { }
                    throw;
                }
                finally
                {
                    // If the gate leader failed due to a non-auth reason (e.g. CH1 has no camera plugged in),
                    // release the remaining channels so CH2..CHN can still connect normally.
                    if (isGateLeader && firstAuthError is null)
                        firstChannelGate!.TrySetResult(true);
                }
            }, authAbortCts.Token)
        ).ToArray();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            if (firstAuthError is not null)
                throw firstAuthError;
            throw;
        }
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
        if (!FFmpegBootstrap.IsInitialized)
            return false;

        // Only RTSP-based protocols support Rate-Control: no (HLS/HTTP does not)
        if (endpoint.Protocol == DvrProtocolType.HlsHttp)
            return false;

        var url = _urlResolver is not null
            ? await _urlResolver(endpoint, channelIndex, quality, startUnix, endUnix, cancellationToken).ConfigureAwait(false)
            : BuildDefaultRtspUrl(endpoint, channelIndex, quality);

        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        bool emittedVideo = false;
        void TrackedVideo(EncodedVideoFrame frame)
        {
            emittedVideo = true;
            onVideoFrame(frame);
        }

        try
        {
            await Task.Run(() => RunChannelStream(
                endpoint, channelIndex, quality, url,
                includeAudio && onAudioFrame is not null,
                TrackedVideo, onAudioFrame,
                onStatus: s => onNativeProgress?.Invoke(0, 0, s.Message),
                startUnix, endUnix, cancellationToken,
                onAuthVerified: null,
                highSpeedRateControlNo: true), cancellationToken).ConfigureAwait(false);
            return emittedVideo;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch when (!emittedVideo)
        {
            // Device rejected Rate-Control: no -> fall back seamlessly to standard RTSP playback
            return false;
        }
    }

    private static unsafe void RunChannelStream(
        DvrEndpoint endpoint,
        int channelIndex,
        StreamQualityProfile quality,
        string url,
        bool includeAudio,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken ct,
        Action? onAuthVerified = null,
        bool highSpeedRateControlNo = false)
    {
        AVFormatContext* fmtCtx = null;
        AVDictionary* opts = null;
        AVPacket* pkt = null;
        AVPacket* filteredPkt = null;
        AVBSFContext* bsfCtx = null;

        var protoTag = ProtocolPresets.GetProtocolDisplayTag(endpoint.Protocol);
        bool isHttpStream = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        try
        {
            if (isHttpStream)
            {
                ffmpeg.av_dict_set(&opts, "reconnect", "1", 0);
                ffmpeg.av_dict_set(&opts, "reconnect_streamed", "1", 0);
                ffmpeg.av_dict_set(&opts, "reconnect_delay_max", "5", 0);
                ffmpeg.av_dict_set(&opts, "rw_timeout", "10000000", 0);
            }
            else
            {
                ffmpeg.av_dict_set(&opts, "rtsp_transport", "tcp", 0);
                ffmpeg.av_dict_set(&opts, "stimeout", "8000000", 0);
                ffmpeg.av_dict_set(&opts, "rw_timeout", "8000000", 0);

                // ONVIF Profile G Replay requires standard RTSP headers (Require: onvif-replay + Range: clock=...)
                // Adding Rate-Control: no requests unthrottled full-speed download per ONVIF Profile G / RFC 7826.
                var extraHeaders = string.Empty;
                if (endpoint.Protocol == DvrProtocolType.Onvif && playbackStartUnix > 0)
                {
                    var startUtc = DateTimeOffset.FromUnixTimeSeconds(playbackStartUnix).UtcDateTime;
                    var endUtc = playbackEndUnix > playbackStartUnix
                        ? DateTimeOffset.FromUnixTimeSeconds(playbackEndUnix).UtcDateTime
                        : startUtc.AddHours(2);
                    extraHeaders +=
                        $"Require: onvif-replay\r\n" +
                        $"Range: clock={startUtc:yyyyMMdd}T{startUtc:HHmmss}Z-{endUtc:yyyyMMdd}T{endUtc:HHmmss}Z\r\n";
                }
                if (highSpeedRateControlNo && playbackStartUnix > 0)
                {
                    extraHeaders += "Rate-Control: no\r\n";
                }
                if (!string.IsNullOrEmpty(extraHeaders))
                {
                    ffmpeg.av_dict_set(&opts, "headers", extraHeaders, 0);
                }
            }
            ffmpeg.av_dict_set(&opts, "fflags", "nobuffer", 0);
            ffmpeg.av_dict_set(&opts, "analyzeduration", "1500000", 0);
            ffmpeg.av_dict_set(&opts, "probesize", "1500000", 0);

            int openRet = ffmpeg.avformat_open_input(&fmtCtx, url, null, &opts);
            if (openRet < 0 || fmtCtx == null)
            {
                if (IsAuthFailureError(openRet, out var authDetail))
                {
                    throw new UnauthorizedAccessException(
                        $"{protoTag} 帳號或密碼錯誤／認證遭拒 ({endpoint.DisplayLabel}：{authDetail})，已停止自動重試以避免主機鎖定帳號。");
                }
                throw new IOException($"無法開啟 {protoTag} 串流 ({endpoint.DisplayLabel} CH{channelIndex + 1:D2})");
            }

            // RTSP/HTTP handshake & credentials succeeded -> immediately release remaining channels on multi-channel NVRs
            onAuthVerified?.Invoke();

            int infoRet = ffmpeg.avformat_find_stream_info(fmtCtx, null);
            if (infoRet < 0)
            {
                if (IsAuthFailureError(infoRet, out var infoAuthDetail))
                {
                    throw new UnauthorizedAccessException(
                        $"{protoTag} 帳號或密碼錯誤／認證遭拒 ({endpoint.DisplayLabel}：{infoAuthDetail})，已停止自動重試以避免主機鎖定帳號。");
                }
                throw new IOException($"無法解析 {protoTag} 串流資訊");
            }

            int videoStreamIdx = -1;
            int audioStreamIdx = -1;
            VideoCodecType videoCodec = VideoCodecType.Unknown;
            AudioCodecType audioCodec = AudioCodecType.Unknown;
            int width = 0, height = 0, fps = 0;
            int audioSampleRate = 8000, audioChannels = 1;
            byte[]? annexBExtradata = null;
            double videoTimeBaseSec = 1.0 / 90000.0;

            for (var i = 0; i < fmtCtx->nb_streams; i++)
            {
                var st = fmtCtx->streams[i];
                if (videoStreamIdx < 0 && st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    var mapped = st->codecpar->codec_id switch
                    {
                        AVCodecID.AV_CODEC_ID_H264 => VideoCodecType.H264,
                        AVCodecID.AV_CODEC_ID_HEVC => VideoCodecType.H265,
                        _ => VideoCodecType.Unknown
                    };
                    if (mapped != VideoCodecType.Unknown)
                    {
                        videoStreamIdx = i;
                        videoCodec = mapped;
                        width = st->codecpar->width;
                        height = st->codecpar->height;
                        if (st->avg_frame_rate.num > 0 && st->avg_frame_rate.den > 0)
                            fps = (int)Math.Round((double)st->avg_frame_rate.num / st->avg_frame_rate.den);
                        if (st->time_base.num > 0 && st->time_base.den > 0)
                            videoTimeBaseSec = (double)st->time_base.num / st->time_base.den;

                        // Check if stream uses AVCC/HVCC length-prefixed framing (HLS / FLV / MP4) -> apply mp4toannexb BSF
                        if (st->codecpar->extradata != null && st->codecpar->extradata_size > 0)
                        {
                            var extra = new byte[st->codecpar->extradata_size];
                            Marshal.Copy((nint)st->codecpar->extradata, extra, 0, extra.Length);
                            if (StartsWithAnnexBStartCode(extra))
                            {
                                annexBExtradata = extra;
                            }
                            else
                            {
                                var bsfName = videoCodec == VideoCodecType.H265 ? "hevc_mp4toannexb" : "h264_mp4toannexb";
                                var bsf = ffmpeg.av_bsf_get_by_name(bsfName);
                                if (bsf != null && ffmpeg.av_bsf_alloc(bsf, &bsfCtx) >= 0 && bsfCtx != null)
                                {
                                    ffmpeg.avcodec_parameters_copy(bsfCtx->par_in, st->codecpar);
                                    bsfCtx->time_base_in = st->time_base;
                                    if (ffmpeg.av_bsf_init(bsfCtx) < 0)
                                    {
                                        var tmp = bsfCtx;
                                        ffmpeg.av_bsf_free(&tmp);
                                        bsfCtx = null;
                                    }
                                }
                            }
                        }
                    }
                }
                else if (audioStreamIdx < 0 && st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    var mappedAudio = st->codecpar->codec_id switch
                    {
                        AVCodecID.AV_CODEC_ID_AAC => AudioCodecType.Aac,
                        AVCodecID.AV_CODEC_ID_PCM_ALAW => AudioCodecType.G711Alaw,
                        AVCodecID.AV_CODEC_ID_PCM_MULAW => AudioCodecType.G711Ulaw,
                        AVCodecID.AV_CODEC_ID_PCM_S16LE => AudioCodecType.Lpcm,
                        _ => AudioCodecType.Unknown
                    };
                    if (mappedAudio != AudioCodecType.Unknown)
                    {
                        audioStreamIdx = i;
                        audioCodec = mappedAudio;
                        audioSampleRate = st->codecpar->sample_rate > 0 ? st->codecpar->sample_rate : 8000;
                        audioChannels = Math.Clamp(st->codecpar->ch_layout.nb_channels, 1, 2);
                    }
                }
            }

            if (videoStreamIdx < 0 || videoCodec == VideoCodecType.Unknown)
                throw new NotSupportedException($"{protoTag} 串流中找不到 H.264 / H.265 視訊軌");

            var modeTag = playbackStartUnix > 0
                ? (highSpeedRateControlNo ? "⚡ 高速不限速下載 (Rate-Control: no)" : "回放")
                : "即時";
            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Streaming,
                $"{protoTag} {modeTag}串流中 {endpoint.DisplayLabel} CH{channelIndex + 1:D2}"));

            pkt = ffmpeg.av_packet_alloc();
            filteredPkt = ffmpeg.av_packet_alloc();
            long firstVideoPts = long.MinValue;
            var streamStartUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            while (!ct.IsCancellationRequested)
            {
                var ret = ffmpeg.av_read_frame(fmtCtx, pkt);
                if (ret < 0)
                    break;

                if (pkt->stream_index == videoStreamIdx && pkt->size > 0 && pkt->data != null)
                {
                    if (bsfCtx != null)
                    {
                        if (ffmpeg.av_bsf_send_packet(bsfCtx, pkt) >= 0)
                        {
                            while (ffmpeg.av_bsf_receive_packet(bsfCtx, filteredPkt) >= 0)
                            {
                                EmitVideoPacket(
                                    filteredPkt, endpoint.Id, channelIndex, videoCodec, width, height, fps,
                                    quality, null, videoTimeBaseSec, playbackStartUnix, streamStartUtc,
                                    ref firstVideoPts, onVideoFrame);
                                ffmpeg.av_packet_unref(filteredPkt);
                            }
                        }
                    }
                    else
                    {
                        EmitVideoPacket(
                            pkt, endpoint.Id, channelIndex, videoCodec, width, height, fps,
                            quality, annexBExtradata, videoTimeBaseSec, playbackStartUnix, streamStartUtc,
                            ref firstVideoPts, onVideoFrame);
                    }
                }
                else if (includeAudio && onAudioFrame is not null && pkt->stream_index == audioStreamIdx && pkt->size > 0 && pkt->data != null)
                {
                    var rawAudio = new byte[pkt->size];
                    Marshal.Copy((nint)pkt->data, rawAudio, 0, rawAudio.Length);

                    // Ensure raw AAC frames from RTSP/HLS have an ADTS header so AudioPacketDecoder decodes cleanly
                    if (audioCodec == AudioCodecType.Aac && !HasAdtsHeader(rawAudio))
                        rawAudio = PrependAdtsHeader(rawAudio, audioSampleRate, audioChannels);

                    onAudioFrame(new EncodedAudioFrame
                    {
                        EndpointId = endpoint.Id,
                        ChannelIndex = channelIndex,
                        Codec = audioCodec,
                        RawCodecId = (int)audioCodec,
                        SampleRate = audioSampleRate,
                        Pts = pkt->pts > 0 ? (ulong)pkt->pts : 0,
                        Payload = rawAudio
                    });
                }

                ffmpeg.av_packet_unref(pkt);
            }
        }
        finally
        {
            if (opts != null) ffmpeg.av_dict_free(&opts);
            if (bsfCtx != null) ffmpeg.av_bsf_free(&bsfCtx);
            if (filteredPkt != null) ffmpeg.av_packet_free(&filteredPkt);
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (fmtCtx != null) ffmpeg.avformat_close_input(&fmtCtx);
        }
    }

    private static unsafe void EmitVideoPacket(
        AVPacket* pkt,
        string endpointId,
        int channelIndex,
        VideoCodecType codec,
        int width,
        int height,
        int fps,
        StreamQualityProfile quality,
        byte[]? annexBExtradata,
        double timeBaseSec,
        long playbackStartUnix,
        long streamStartUtc,
        ref long firstVideoPts,
        Action<EncodedVideoFrame> onVideoFrame)
    {
        if (pkt->size <= 0 || pkt->data == null)
            return;

        bool isKey = (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
        byte[] payload;

        if (isKey && annexBExtradata is { Length: > 0 })
        {
            payload = new byte[annexBExtradata.Length + pkt->size];
            Buffer.BlockCopy(annexBExtradata, 0, payload, 0, annexBExtradata.Length);
            Marshal.Copy((nint)pkt->data, payload, annexBExtradata.Length, pkt->size);
        }
        else
        {
            payload = new byte[pkt->size];
            Marshal.Copy((nint)pkt->data, payload, 0, pkt->size);
        }

        long ptsVal = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : (pkt->dts != ffmpeg.AV_NOPTS_VALUE ? pkt->dts : 0);
        if (firstVideoPts == long.MinValue && ptsVal >= 0)
            firstVideoPts = ptsVal;

        long blockUnix = 0;
        if (playbackStartUnix > 0)
        {
            long elapsedSec = firstVideoPts != long.MinValue && ptsVal >= firstVideoPts
                ? (long)Math.Max(0, (ptsVal - firstVideoPts) * timeBaseSec)
                : Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - streamStartUtc);
            blockUnix = playbackStartUnix + elapsedSec;
        }

        onVideoFrame(new EncodedVideoFrame
        {
            EndpointId = endpointId,
            ChannelIndex = channelIndex,
            Codec = codec,
            IsKeyFrame = isKey,
            Width = width,
            Height = height,
            Fps = fps,
            Pts = ptsVal > 0 ? (ulong)ptsVal : 0,
            BlockTimestampUnix = blockUnix,
            Quality = quality,
            Payload = payload
        });
    }

    private static bool StartsWithAnnexBStartCode(ReadOnlySpan<byte> data) =>
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) ||
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1);

    private static bool HasAdtsHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 7 && data[0] == 0xFF && (data[1] & 0xF0) == 0xF0;

    private static byte[] PrependAdtsHeader(byte[] aacRaw, int sampleRate, int channels)
    {
        int freqIdx = sampleRate switch
        {
            96000 => 0, 88200 => 1, 64000 => 2, 48000 => 3,
            44100 => 4, 32000 => 5, 24000 => 6, 22050 => 7,
            16000 => 8, 12000 => 9, 11025 => 10, 8000 => 11,
            7350 => 12, _ => 11
        };
        int frameLen = aacRaw.Length + 7;
        int chanCfg = Math.Clamp(channels, 1, 2);
        const int profile = 1; // AAC-LC (objectType 2 - 1)

        var output = new byte[frameLen];
        output[0] = 0xFF;
        output[1] = 0xF1; // MPEG-4, Layer 0, no CRC
        output[2] = (byte)((profile << 6) | (freqIdx << 2) | (chanCfg >> 2));
        output[3] = (byte)(((chanCfg & 3) << 6) | (frameLen >> 11));
        output[4] = (byte)((frameLen >> 3) & 0xFF);
        output[5] = (byte)(((frameLen & 7) << 5) | 0x1F);
        output[6] = 0xFC;
        Buffer.BlockCopy(aacRaw, 0, output, 7, aacRaw.Length);
        return output;
    }

    private static string BuildDefaultRtspUrl(DvrEndpoint ep, int channelIndex, StreamQualityProfile quality)
    {
        var template = quality == StreamQualityProfile.MainStream
            ? ep.RtspMainUrlTemplate
            : ep.RtspSubUrlTemplate;

        if (string.IsNullOrWhiteSpace(template))
        {
            var streamPath = quality == StreamQualityProfile.MainStream ? "main" : "sub";
            template = $"rtsp://{{user}}:{{pass}}@{{host}}:{{port}}/ch{{ch}}/{streamPath}";
        }

        var ch1 = channelIndex + 1;
        return template
            .Replace("{user}", Uri.EscapeDataString(ep.Username ?? string.Empty))
            .Replace("{pass}", Uri.EscapeDataString(ep.Password ?? string.Empty))
            .Replace("{host}", ep.Host)
            .Replace("{port}", (ep.RtspPort ?? (ep.Port > 0 ? ep.Port : 554)).ToString())
            .Replace("{ch:D2}", ch1.ToString("D2"))
            .Replace("{ch}", ch1.ToString())
            .Replace("{ch0}", channelIndex.ToString());
    }

    private static unsafe bool IsAuthFailureError(int averror, out string detail)
    {
        detail = string.Empty;
        if (averror >= 0)
            return false;

        byte* buf = stackalloc byte[256];
        buf[0] = 0;
        ffmpeg.av_strerror(averror, buf, 256);
        detail = Marshal.PtrToStringUTF8((nint)buf)?.Trim() ?? $"FFmpeg error {averror}";

        if (averror == ffmpeg.AVERROR_HTTP_UNAUTHORIZED || averror == ffmpeg.AVERROR_HTTP_FORBIDDEN)
            return true;

        return detail.Contains("401", StringComparison.Ordinal) ||
               detail.Contains("403", StringComparison.Ordinal) ||
               detail.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("Forbidden", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
               detail.Contains("Authentication", StringComparison.OrdinalIgnoreCase);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
