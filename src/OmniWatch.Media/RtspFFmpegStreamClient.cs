using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Media;

/// <summary>
/// Generic RTSP (TCP transport) stream client powered by FFmpeg libavformat (LGPL).
/// Enables OmniWatch to connect to standard ONVIF/RTSP IP cameras and NVRs alongside iCatch DVRs.
/// </summary>
public sealed unsafe class RtspFFmpegStreamClient : IDvrStreamClient
{
    public Task StreamAsync(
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

        var tasks = channelIndices.Select(ch =>
            Task.Run(() => RunChannelRtsp(endpoint, ch, quality, onVideoFrame, onStatus, cancellationToken), cancellationToken)
        ).ToArray();

        return Task.WhenAll(tasks);
    }

    private static void RunChannelRtsp(
        DvrEndpoint endpoint,
        int channelIndex,
        StreamQualityProfile quality,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<StreamStatusUpdate>? onStatus,
        CancellationToken ct)
    {
        var url = BuildRtspUrl(endpoint, channelIndex, quality);
        AVFormatContext* fmtCtx = null;
        AVDictionary* opts = null;
        AVPacket* pkt = null;

        try
        {
            ffmpeg.av_dict_set(&opts, "rtsp_transport", "tcp", 0);
            ffmpeg.av_dict_set(&opts, "stimeout", "8000000", 0);
            ffmpeg.av_dict_set(&opts, "fflags", "nobuffer", 0);

            if (ffmpeg.avformat_open_input(&fmtCtx, url, null, &opts) < 0 || fmtCtx == null)
                throw new IOException($"無法開啟 RTSP 串流: {url}");

            if (ffmpeg.avformat_find_stream_info(fmtCtx, null) < 0)
                throw new IOException("無法解析 RTSP 串流資訊");

            var videoStreamIdx = -1;
            VideoCodecType codec = VideoCodecType.Unknown;
            int width = 0, height = 0;

            for (var i = 0; i < fmtCtx->nb_streams; i++)
            {
                var st = fmtCtx->streams[i];
                if (st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    videoStreamIdx = i;
                    codec = st->codecpar->codec_id switch
                    {
                        AVCodecID.AV_CODEC_ID_H264 => VideoCodecType.H264,
                        AVCodecID.AV_CODEC_ID_HEVC => VideoCodecType.H265,
                        _ => VideoCodecType.Unknown
                    };
                    width = st->codecpar->width;
                    height = st->codecpar->height;
                    break;
                }
            }

            if (videoStreamIdx < 0 || codec == VideoCodecType.Unknown)
                throw new NotSupportedException("找不到 H.264/H.265 視訊軌");

            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, quality, StreamConnectionState.Streaming,
                $"RTSP 串流中 {endpoint.DisplayLabel} CH{channelIndex + 1:D2}"));

            pkt = ffmpeg.av_packet_alloc();
            while (!ct.IsCancellationRequested)
            {
                var ret = ffmpeg.av_read_frame(fmtCtx, pkt);
                if (ret < 0)
                    break;

                if (pkt->stream_index == videoStreamIdx && pkt->size > 0 && pkt->data != null)
                {
                    var payload = new byte[pkt->size];
                    Marshal.Copy((nint)pkt->data, payload, 0, pkt->size);
                    onVideoFrame(new EncodedVideoFrame
                    {
                        EndpointId = endpoint.Id,
                        ChannelIndex = channelIndex,
                        Codec = codec,
                        IsKeyFrame = (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0,
                        Width = width,
                        Height = height,
                        Fps = 0,
                        Pts = pkt->pts > 0 ? (ulong)pkt->pts : 0,
                        Quality = quality,
                        Payload = payload
                    });
                }

                ffmpeg.av_packet_unref(pkt);
            }
        }
        finally
        {
            if (opts != null) ffmpeg.av_dict_free(&opts);
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (fmtCtx != null) ffmpeg.avformat_close_input(&fmtCtx);
        }
    }

    private static string BuildRtspUrl(DvrEndpoint ep, int channelIndex, StreamQualityProfile quality)
    {
        var template = quality == StreamQualityProfile.MainStream
            ? ep.RtspMainUrlTemplate
            : ep.RtspSubUrlTemplate;

        if (string.IsNullOrWhiteSpace(template))
        {
            var streamPath = quality == StreamQualityProfile.MainStream ? "main" : "sub";
            template = $"rtsp://{{user}}:{{pass}}@{{host}}:{{port}}/ch{{ch}}/{streamPath}";
        }

        return template
            .Replace("{user}", Uri.EscapeDataString(ep.Username))
            .Replace("{pass}", Uri.EscapeDataString(ep.Password))
            .Replace("{host}", ep.Host)
            .Replace("{port}", ep.Port.ToString())
            .Replace("{ch}", (channelIndex + 1).ToString())
            .Replace("{ch0}", channelIndex.ToString());
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
