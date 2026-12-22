using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OmniWatch.Core.Abstractions;
using OmniWatch.Core.Models;

namespace OmniWatch.Protocols.Vendors;

/// <summary>
/// Pure-C# XMeye / Xiongmai / iCSee DVRIP (Sofia TCP 34567) live &amp; remote recording playback client.
/// Requires ZERO third-party SDK DLLs: authenticates via Sofia 8-char MD5 password hash, opens paired
/// Control + Media TCP sockets, executes OPMonitor (live) or OPPlayBack (ByTime), and demuxes
/// 00 00 01 FC/FD (H.264/H.265) and 00 00 01 FA (G.711 A-law) media frames directly into OmniWatch.
/// </summary>
public sealed class XMeyeDvripPlaybackClient : IDvrStreamClient, IDvrHighSpeedBackupClient
{
    private const int DefaultDvripPort = 34567;
    private const ushort MsgLoginReq2 = 1000;
    private const ushort MsgKeepAliveReq = 1006;
    private const ushort MsgMonitorReq = 1410;
    private const ushort MsgMonitorData = 1412;
    private const ushort MsgMonitorClaim = 1413;
    private const ushort MsgPlayReq = 1420;
    private const ushort MsgPlayClaim = 1424;
    private const ushort MsgPlayData = 1426;

    private static readonly char[] SofiaAlphabet =
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz".ToCharArray();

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
        var audioSet = audioChannelIndices.Count > 0 ? new HashSet<int>(audioChannelIndices) : null;
        var tasks = channelIndices.Select(ch =>
            RunChannelPlaybackWithFallbackAsync(
                endpoint, ch, audioSet?.Contains(ch) == true && onAudioFrame is not null,
                quality, onVideoFrame, onAudioFrame, onStatus,
                playbackStartUnix, playbackEndUnix, cancellationToken)
        ).ToArray();

        return Task.WhenAll(tasks);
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
        bool emittedAnyVideo = false;
        void TrackedVideo(EncodedVideoFrame frame)
        {
            emittedAnyVideo = true;
            onVideoFrame(frame);
        }

        try
        {
            await RunChannelPlaybackAsync(
                endpoint,
                channelIndex,
                includeAudio && onAudioFrame is not null,
                quality,
                requestStreamType: quality == StreamQualityProfile.MainStream ? 0 : 1,
                TrackedVideo,
                onAudioFrame,
                onStatus: s => onNativeProgress?.Invoke(0, 0, s.Message),
                startUnix,
                endUnix,
                cancellationToken,
                useDownloadStart: true).ConfigureAwait(false);

            return emittedAnyVideo;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EndOfStreamException)
        {
            return emittedAnyVideo;
        }
        catch
        {
            return emittedAnyVideo;
        }
    }

    private static async Task RunChannelPlaybackWithFallbackAsync(
        DvrEndpoint endpoint,
        int channelIndex,
        bool includeAudio,
        StreamQualityProfile slotQuality,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken ct,
        bool useDownloadStart = false)
    {
        var emittedVideo = false;
        void TrackedVideoCallback(EncodedVideoFrame frame)
        {
            emittedVideo = true;
            onVideoFrame(frame);
        }

        try
        {
            await RunChannelPlaybackAsync(
                endpoint, channelIndex, includeAudio,
                slotQuality, requestStreamType: slotQuality == StreamQualityProfile.MainStream ? 0 : 1,
                TrackedVideoCallback, onAudioFrame, onStatus,
                playbackStartUnix, playbackEndUnix, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not UnauthorizedAccessException && !ct.IsCancellationRequested && !emittedVideo && slotQuality == StreamQualityProfile.SubStream)
        {
            var modeTag = playbackStartUnix > 0 ? "錄影回放" : "即時串流";
            // Fallback to MainStream (StreamType=0 / "Main") if the XMeye device does not provide SubStream
            onStatus?.Invoke(new StreamStatusUpdate(
                endpoint.Id, slotQuality, StreamConnectionState.Connecting,
                $"{endpoint.DisplayLabel} CH{channelIndex + 1:D2} 無輔碼流，自動改為主碼流{modeTag}..."));

            await RunChannelPlaybackAsync(
                endpoint, channelIndex, includeAudio,
                slotQuality, requestStreamType: 0,
                onVideoFrame, onAudioFrame, onStatus,
                playbackStartUnix, playbackEndUnix, ct).ConfigureAwait(false);
        }
    }

    private static async Task RunChannelPlaybackAsync(
        DvrEndpoint endpoint,
        int channelIndex,
        bool includeAudio,
        StreamQualityProfile quality,
        int requestStreamType,
        Action<EncodedVideoFrame> onVideoFrame,
        Action<EncodedAudioFrame>? onAudioFrame,
        Action<StreamStatusUpdate>? onStatus,
        long playbackStartUnix,
        long playbackEndUnix,
        CancellationToken ct,
        bool useDownloadStart = false)
    {
        int dvripPort = ResolveDvripPort(endpoint);
        bool isPlayback = playbackStartUnix > 0;
        var modeTag = isPlayback ? "回放" : "即時";
        var startLocal = DateTimeOffset.FromUnixTimeSeconds(
            isPlayback ? playbackStartUnix : DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds()).LocalDateTime;
        var endLocal = playbackEndUnix > playbackStartUnix && isPlayback
            ? DateTimeOffset.FromUnixTimeSeconds(playbackEndUnix).LocalDateTime
            : startLocal.AddHours(2);

        var startStr = startLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var endStr = endLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        using var controlTcp = new TcpClient { NoDelay = true };
        using var dataTcp = new TcpClient { NoDelay = true };

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id, quality, StreamConnectionState.Connecting,
            $"XMeye DVRIP ({dvripPort}) {modeTag}連線中 {endpoint.Host}:{dvripPort} CH{channelIndex + 1:D2}..."));

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            await controlTcp.ConnectAsync(endpoint.Host, dvripPort, connectCts.Token).ConfigureAwait(false);
            await dataTcp.ConnectAsync(endpoint.Host, dvripPort, connectCts.Token).ConfigureAwait(false);
        }

        await using var controlStream = controlTcp.GetStream();
        await using var dataStream = dataTcp.GetStream();

        uint seq = 0;

        // 1. Login on control socket using Sofia MD5 hash
        var loginPayload = JsonSerializer.Serialize(new
        {
            EncryptType = "MD5",
            LoginType = "DVRIP-Web",
            PassWord = ComputeSofiaPasswordHash(endpoint.Password ?? string.Empty),
            UserName = string.IsNullOrWhiteSpace(endpoint.Username) ? "admin" : endpoint.Username
        });

        await SendDvripPacketAsync(controlStream, 0, seq++, MsgLoginReq2, loginPayload, ct).ConfigureAwait(false);
        var loginResp = await ReadDvripPacketAsync(controlStream, ct).ConfigureAwait(false);
        var (sessionId, sessionHex, retCode) = ParseLoginResponse(loginResp.Payload, loginResp.SessionId);
        if (retCode != 100 && sessionId == 0)
        {
            var errMsg = retCode switch
            {
                203 => $"XMeye DVRIP ({dvripPort}) 帳號或密碼錯誤 (Ret=203)",
                205 => $"XMeye DVRIP ({dvripPort}) 帳號已被主機鎖定 (Ret=205)",
                206 => $"XMeye DVRIP ({dvripPort}) 使用者不存在或被拒 (Ret=206)",
                _ => $"XMeye DVRIP 登入失敗 (Ret={retCode})，請確認帳號密碼與 TCP {dvripPort} 連接埠"
            };
            if (retCode is 203 or 205 or 206)
                throw new UnauthorizedAccessException(errMsg);
            throw new IOException(errMsg);
        }

        // 2. Claim media stream on data socket (MsgId 1413 for live OPMonitor, 1424 for OPPlayBack)
        ushort claimMsgId = isPlayback ? MsgPlayClaim : MsgMonitorClaim;
        ushort reqMsgId = isPlayback ? MsgPlayReq : MsgMonitorReq;
        ushort dataMsgId = isPlayback ? MsgPlayData : MsgMonitorData;

        var claimPayload = isPlayback
            ? BuildPlaybackJson("Claim", startStr, endStr, channelIndex, requestStreamType, sessionHex)
            : BuildMonitorJson("Claim", channelIndex, requestStreamType, sessionHex);
        await SendDvripPacketAsync(dataStream, sessionId, 0, claimMsgId, claimPayload, ct).ConfigureAwait(false);
        _ = await ReadDvripPacketAsync(dataStream, ct).ConfigureAwait(false);

        // 3. Start stream on control socket (MsgId 1410 for live OPMonitor, 1420 for OPPlayBack)
        string startAction = isPlayback && useDownloadStart ? "DownloadStart" : "Start";
        var startPayload = isPlayback
            ? BuildPlaybackJson(startAction, startStr, endStr, channelIndex, requestStreamType, sessionHex)
            : BuildMonitorJson("Start", channelIndex, requestStreamType, sessionHex);
        await SendDvripPacketAsync(controlStream, sessionId, seq++, reqMsgId, startPayload, ct).ConfigureAwait(false);

        // When using DownloadStart, briefly check if the device returns an explicit rejection JSON on controlStream
        if (isPlayback && useDownloadStart)
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(900));
                var ack = await ReadDvripPacketAsync(controlStream, probeCts.Token).ConfigureAwait(false);
                var (_, _, ackRet) = ParseLoginResponse(ack.Payload, ack.SessionId);
                if (ackRet is not (0 or 100))
                {
                    throw new NotSupportedException($"XMeye 韌體不支援 DownloadStart (Ret={ackRet})");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Device started streaming on dataStream without sending a control ACK -> proceed normally
            }
        }

        onStatus?.Invoke(new StreamStatusUpdate(
            endpoint.Id, quality, StreamConnectionState.Streaming,
            isPlayback && useDownloadStart
                ? $"⚡ XMeye DVRIP ({dvripPort}) 原生高速下載中 {endpoint.DisplayLabel} CH{channelIndex + 1:D2}"
                : $"XMeye ({dvripPort}) {modeTag}串流中 {endpoint.DisplayLabel} CH{channelIndex + 1:D2}"));

        // Background keep-alive so DVR doesn't drop idle control socket during long live/playback
        using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keepAliveTask = Task.Run(async () =>
        {
            var keepJson = JsonSerializer.Serialize(new { Name = "KeepAlive", SessionID = sessionHex });
            while (!keepAliveCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(18), keepAliveCts.Token).ConfigureAwait(false);
                    await SendDvripPacketAsync(controlStream, sessionId, seq++, MsgKeepAliveReq, keepJson, keepAliveCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }, CancellationToken.None);

        var parser = new XMeyeMediaFrameParser(endpoint.Id, channelIndex, quality, playbackStartUnix, onVideoFrame, includeAudio ? onAudioFrame : null);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var pkt = await ReadDvripPacketAsync(dataStream, ct).ConfigureAwait(false);
                if (pkt.Payload.Length == 0)
                    continue;

                if (pkt.MessageId == dataMsgId || pkt.MessageId == MsgMonitorData || pkt.MessageId == MsgPlayData)
                {
                    parser.Feed(pkt.Payload);
                }
            }
        }
        finally
        {
            keepAliveCts.Cancel();
            try
            {
                string stopAction = isPlayback && useDownloadStart ? "DownloadStop" : "Stop";
                var stopPayload = isPlayback
                    ? BuildPlaybackJson(stopAction, startStr, endStr, channelIndex, requestStreamType, sessionHex)
                    : BuildMonitorJson("Stop", channelIndex, requestStreamType, sessionHex);
                using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await SendDvripPacketAsync(controlStream, sessionId, seq++, reqMsgId, stopPayload, stopCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
            try { await keepAliveTask.ConfigureAwait(false); } catch { }
        }
    }

    public static int ResolveDvripPort(DvrEndpoint ep)
    {
        if (ep.Port is > 0 and <= 65535 && ep.Port is not (80 or 443 or 554))
            return ep.Port;
        return DefaultDvripPort;
    }

    /// <summary>
    /// Official Sofia/XMeye 8-character MD5 hash used by DVRIP TCP 34567 login.
    /// </summary>
    public static string ComputeSofiaPasswordHash(string password)
    {
        var md5 = MD5.HashData(Encoding.UTF8.GetBytes(password));
        var chars = new char[8];
        for (var i = 0; i < 8; i++)
        {
            int idx = (md5[2 * i] + md5[2 * i + 1]) % SofiaAlphabet.Length;
            chars[i] = SofiaAlphabet[idx];
        }
        return new string(chars);
    }

    private static string BuildMonitorJson(string action, int channelIndex, int streamType, string sessionHex)
    {
        return JsonSerializer.Serialize(new
        {
            Name = "OPMonitor",
            OPMonitor = new
            {
                Action = action,
                Parameter = new
                {
                    Channel = channelIndex,
                    CombinMode = "NONE",
                    StreamType = streamType == 0 ? "Main" : "Extra1",
                    TransMode = "TCP"
                }
            },
            SessionID = sessionHex
        });
    }

    private static string BuildPlaybackJson(
        string action, string startStr, string endStr, int channelIndex, int streamType, string sessionHex)
    {
        return JsonSerializer.Serialize(new
        {
            Name = "OPPlayBack",
            OPPlayBack = new
            {
                Action = action,
                EndTime = endStr,
                Parameter = new
                {
                    Channel = channelIndex,
                    FileName = "/idea0/",
                    IntelligentPlayBackEvent = "",
                    IntelligentPlayBackSpeed = 0,
                    PlayMode = "ByTime",
                    StreamType = streamType,
                    TransMode = "TCP",
                    Value = 0
                },
                StartTime = startStr
            },
            SessionID = sessionHex
        });
    }

    private static async Task SendDvripPacketAsync(
        NetworkStream stream, uint sessionId, uint seq, ushort msgId, string json, CancellationToken ct)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var payloadLen = jsonBytes.Length + 2; // Sofia appends \n\0
        var packet = new byte[20 + payloadLen];

        packet[0] = 0xFF;
        packet[1] = 0x00;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), sessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), seq);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(14, 2), msgId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16, 4), (uint)payloadLen);

        Buffer.BlockCopy(jsonBytes, 0, packet, 20, jsonBytes.Length);
        packet[20 + jsonBytes.Length] = 0x0A;
        packet[20 + jsonBytes.Length + 1] = 0x00;

        await stream.WriteAsync(packet, ct).ConfigureAwait(false);
    }

    private readonly record struct DvripPacket(uint SessionId, ushort MessageId, byte[] Payload);

    private static async Task<DvripPacket> ReadDvripPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[20];
        await ReadExactAsync(stream, header, ct).ConfigureAwait(false);

        var sessionId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        var msgId = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14, 2));
        var dataLen = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));

        if (dataLen == 0)
            return new DvripPacket(sessionId, msgId, []);

        if (dataLen > 8 * 1024 * 1024)
            throw new IOException($"XMeye DVRIP 封包長度異常 ({dataLen} bytes)");

        var payload = new byte[dataLen];
        await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
        return new DvripPacket(sessionId, msgId, payload);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("XMeye DVRIP 連線已由遠端關閉");
            offset += n;
        }
    }

    private static (uint SessionId, string SessionHex, int RetCode) ParseLoginResponse(byte[] payload, uint headerSessionId)
    {
        uint sessionId = headerSessionId;
        string sessionHex = $"0x{sessionId:x8}";
        int ret = 0;

        try
        {
            var text = Encoding.UTF8.GetString(payload).TrimEnd('\0', '\r', '\n', ' ');
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("Ret", out var retProp) && retProp.TryGetInt32(out var r))
                ret = r;
            if (doc.RootElement.TryGetProperty("SessionID", out var sidProp))
            {
                var raw = sidProp.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    sessionHex = raw;
                    var clean = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
                    if (uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                        sessionId = parsed;
                }
            }
        }
        catch
        {
        }

        return (sessionId, sessionHex, ret);
    }

    /// <summary>
    /// Stateful stream deframer for XMeye/Sofia DVRIP media packets (00 00 01 FC/FD/FA/F9).
    /// Handles frames split across multiple TCP PLAY_DATA packets cleanly.
    /// </summary>
    private sealed class XMeyeMediaFrameParser
    {
        private readonly string _endpointId;
        private readonly int _channelIndex;
        private readonly StreamQualityProfile _quality;
        private readonly long _fallbackStartUnix;
        private readonly Action<EncodedVideoFrame> _onVideo;
        private readonly Action<EncodedAudioFrame>? _onAudio;

        private readonly List<byte> _buf = new(65536);
        private VideoCodecType _lastCodec = VideoCodecType.H264;
        private int _lastWidth;
        private int _lastHeight;
        private int _lastFps = 15;
        private ulong _ptsCounter;
        private long _lastTimestampUnix;

        public XMeyeMediaFrameParser(
            string endpointId, int channelIndex, StreamQualityProfile quality, long fallbackStartUnix,
            Action<EncodedVideoFrame> onVideo, Action<EncodedAudioFrame>? onAudio)
        {
            _endpointId = endpointId;
            _channelIndex = channelIndex;
            _quality = quality;
            _fallbackStartUnix = fallbackStartUnix;
            _onVideo = onVideo;
            _onAudio = onAudio;
        }

        public void Feed(byte[] chunk)
        {
            _buf.AddRange(chunk);
            ProcessBuffer();
        }

        private void ProcessBuffer()
        {
            int offset = 0;
            int total = _buf.Count;

            while (offset + 8 <= total)
            {
                // Locate Sofia media frame sync marker: 00 00 01 (FC/FD/FA/F9/F1)
                if (!(_buf[offset] == 0x00 && _buf[offset + 1] == 0x00 && _buf[offset + 2] == 0x01 &&
                      _buf[offset + 3] is 0xFC or 0xFD or 0xFA or 0xF9 or 0xF1))
                {
                    offset++;
                    continue;
                }

                byte tag = _buf[offset + 3];
                if (tag == 0xFC) // Video I-Frame (16-byte header)
                {
                    if (offset + 16 > total) break;
                    byte codecByte = _buf[offset + 4];
                    _lastCodec = (codecByte & 0x0F) == 3 ? VideoCodecType.H265 : VideoCodecType.H264;
                    _lastFps = Math.Clamp((int)_buf[offset + 5], 1, 60);
                    _lastWidth = _buf[offset + 6] * 8;
                    _lastHeight = _buf[offset + 7] * 8;

                    uint packedTime = ReadUInt32Le(offset + 8);
                    long parsedUnix = DecodeSofiaTimestamp(packedTime);
                    if (parsedUnix > 1_000_000_000)
                        _lastTimestampUnix = parsedUnix;

                    uint payloadLen = ReadUInt32Le(offset + 12);
                    if (payloadLen == 0 || payloadLen > 4 * 1024 * 1024) { offset += 4; continue; }
                    if (offset + 16 + payloadLen > total) break;

                    var payload = CopyRange(offset + 16, (int)payloadLen);
                    _ptsCounter += (ulong)(1000 / Math.Max(1, _lastFps));
                    _onVideo(new EncodedVideoFrame
                    {
                        EndpointId = _endpointId,
                        ChannelIndex = _channelIndex,
                        Codec = _lastCodec,
                        IsKeyFrame = true,
                        Width = _lastWidth,
                        Height = _lastHeight,
                        Fps = _lastFps,
                        Pts = _ptsCounter,
                        BlockTimestampUnix = _lastTimestampUnix > 0 ? _lastTimestampUnix : _fallbackStartUnix,
                        Quality = _quality,
                        Payload = payload
                    });

                    offset += 16 + (int)payloadLen;
                }
                else if (tag == 0xFD) // Video P-Frame (8-byte header)
                {
                    uint payloadLen = ReadUInt32Le(offset + 4);
                    if (payloadLen == 0 || payloadLen > 4 * 1024 * 1024) { offset += 4; continue; }
                    if (offset + 8 + payloadLen > total) break;

                    var payload = CopyRange(offset + 8, (int)payloadLen);
                    _ptsCounter += (ulong)(1000 / Math.Max(1, _lastFps));
                    _onVideo(new EncodedVideoFrame
                    {
                        EndpointId = _endpointId,
                        ChannelIndex = _channelIndex,
                        Codec = _lastCodec,
                        IsKeyFrame = false,
                        Width = _lastWidth,
                        Height = _lastHeight,
                        Fps = _lastFps,
                        Pts = _ptsCounter,
                        BlockTimestampUnix = _lastTimestampUnix > 0 ? _lastTimestampUnix : _fallbackStartUnix,
                        Quality = _quality,
                        Payload = payload
                    });

                    offset += 8 + (int)payloadLen;
                }
                else if (tag == 0xFA) // Audio Frame (8-byte header)
                {
                    ushort payloadLen = ReadUInt16Le(offset + 6);
                    if (payloadLen == 0 || payloadLen > 65535) { offset += 4; continue; }
                    if (offset + 8 + payloadLen > total) break;

                    if (_onAudio is not null)
                    {
                        var payload = CopyRange(offset + 8, payloadLen);
                        _onAudio(new EncodedAudioFrame
                        {
                            EndpointId = _endpointId,
                            ChannelIndex = _channelIndex,
                            Codec = AudioCodecType.G711Alaw,
                            RawCodecId = _buf[offset + 4],
                            SampleRate = 8000,
                            Pts = _ptsCounter,
                            Payload = payload
                        });
                    }

                    offset += 8 + payloadLen;
                }
                else // Info / metadata frame (0xF9 / 0xF1, 8-byte header)
                {
                    uint payloadLen = ReadUInt32Le(offset + 4);
                    if (payloadLen > 2 * 1024 * 1024) { offset += 4; continue; }
                    if (offset + 8 + payloadLen > total) break;
                    offset += 8 + (int)payloadLen;
                }
            }

            if (offset > 0)
                _buf.RemoveRange(0, offset);
            else if (_buf.Count > 6 * 1024 * 1024)
                _buf.Clear();
        }

        private uint ReadUInt32Le(int idx) =>
            (uint)(_buf[idx] | (_buf[idx + 1] << 8) | (_buf[idx + 2] << 16) | (_buf[idx + 3] << 24));

        private ushort ReadUInt16Le(int idx) =>
            (ushort)(_buf[idx] | (_buf[idx + 1] << 8));

        private byte[] CopyRange(int start, int length)
        {
            var arr = new byte[length];
            _buf.CopyTo(start, arr, 0, length);
            return arr;
        }

        private static long DecodeSofiaTimestamp(uint packed)
        {
            // Sofia bit-packed local datetime: sec(6) min(6) hour(5) day(5) month(4) year-2000(6)
            int sec = (int)(packed & 0x3F);
            int min = (int)((packed >> 6) & 0x3F);
            int hour = (int)((packed >> 12) & 0x1F);
            int day = (int)((packed >> 17) & 0x1F);
            int month = (int)((packed >> 22) & 0x0F);
            int year = 2000 + (int)((packed >> 26) & 0x3F);

            try
            {
                if (year is >= 2010 and <= 2060 && month is >= 1 and <= 12 && day is >= 1 and <= 31 &&
                    hour is >= 0 and <= 23 && min is >= 0 and <= 59 && sec is >= 0 and <= 59)
                {
                    var dt = new DateTime(year, month, day, hour, min, sec, DateTimeKind.Local);
                    return new DateTimeOffset(dt).ToUnixTimeSeconds();
                }
            }
            catch
            {
            }
            return 0;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
