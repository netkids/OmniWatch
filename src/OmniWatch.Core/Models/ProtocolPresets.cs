namespace OmniWatch.Core.Models;

public sealed record RtspBrandTemplate(
    string BrandName,
    int DefaultPort,
    string MainTemplate,
    string SubTemplate,
    string Notes);

/// <summary>
/// Built-in library of public RTSP URL templates for mainstream global &amp; Taiwan surveillance brands.
/// Supported placeholders: {user}, {pass}, {host}, {port}, {ch} (1-based), {ch0} (0-based).
/// </summary>
public static class ProtocolPresets
{
    public static IReadOnlyList<RtspBrandTemplate> BrandTemplates { get; } =
    [
        new("Hikvision 海康威視 / 螢石", 554,
            "rtsp://{user}:{pass}@{host}:{port}/Streaming/Channels/{ch}01",
            "rtsp://{user}:{pass}@{host}:{port}/Streaming/Channels/{ch}02",
            "海康 NVR / IPCam 標準主子碼流"),
        new("Dahua 大華 / IMOU 樂橙", 554,
            "rtsp://{user}:{pass}@{host}:{port}/cam/realmonitor?channel={ch}&subtype=0",
            "rtsp://{user}:{pass}@{host}:{port}/cam/realmonitor?channel={ch}&subtype=1",
            "大華 NVR / DVR / IPCam 標準主子碼流"),
        new("XMeye 雄邁 / iCSee / Sofia", 554,
            "rtsp://{host}:{port}/user={user}&password={pass}&channel={ch}&stream=0.sdp?real_stream",
            "rtsp://{host}:{port}/user={user}&password={pass}&channel={ch}&stream=1.sdp?real_stream",
            "雄邁方案白牌 DVR / NVR / 網路攝影機"),
        new("Uniview 宇視 (UNV)", 554,
            "rtsp://{user}:{pass}@{host}:{port}/unicast/c{ch}/s0/live",
            "rtsp://{user}:{pass}@{host}:{port}/unicast/c{ch}/s1/live",
            "宇視 NVR / IPCam 標準串流"),
        new("HI SHARP 昇銳智慧科技 / TVT (SuperLivePlus)", 554,
            "rtsp://{user}:{pass}@{host}:{port}/chID={ch0}&streamType=main&linkType=tcp",
            "rtsp://{user}:{pass}@{host}:{port}/chID={ch0}&streamType=sub&linkType=tcp",
            "昇銳 DVR/NVR（遠端回放建議選 ONVIF Profile S/G）"),
        new("VACRON 馥鴻科技 (IPCam / NVR)", 554,
            "rtsp://{user}:{pass}@{host}:{port}/video0.sdp",
            "rtsp://{user}:{pass}@{host}:{port}/video1.sdp",
            "馥鴻 IPCam 串流（多路 NVR 與回放建議選 ONVIF Profile S/G）"),
        new("KIM 廣佑科技 (AI NVR / Guarding Vision)", 554,
            "rtsp://{user}:{pass}@{host}:{port}/Streaming/Channels/{ch}01",
            "rtsp://{user}:{pass}@{host}:{port}/Streaming/Channels/{ch}02",
            "廣佑海康方案可直選海康協定回放；原生機種選 ONVIF Profile S/G"),
        new("HME 環名興業 (HM-NTX XVR / NVR / IPCam)", 554,
            "rtsp://{user}:{pass}@{host}:{port}/ch{ch}/main",
            "rtsp://{user}:{pass}@{host}:{port}/ch{ch}/sub",
            "環名主機支援標準 ONVIF/RTSP（建議點右上掃描 ONVIF 自動帶入）"),
        new("VIVOTEK 晶睿通訊", 554,
            "rtsp://{user}:{pass}@{host}:{port}/live.sdp",
            "rtsp://{user}:{pass}@{host}:{port}/live2.sdp",
            "晶睿 IPCam/NVR（遠端回放建議選 ONVIF Profile S/G）"),
        new("TP-Link Tapo / VIGI", 554,
            "rtsp://{user}:{pass}@{host}:{port}/stream1",
            "rtsp://{user}:{pass}@{host}:{port}/stream2",
            "TP-Link Tapo 需先在 App 啟用攝影機帳號"),
        new("Reolink", 554,
            "rtsp://{user}:{pass}@{host}:{port}/h264Preview_{ch:D2}_main",
            "rtsp://{user}:{pass}@{host}:{port}/h264Preview_{ch:D2}_sub",
            "Reolink IPCam / NVR（需於設定開啟 RTSP）"),
        new("LILIN 利凌", 554,
            "rtsp://{user}:{pass}@{host}:{port}/rtsph2641080p",
            "rtsp://{user}:{pass}@{host}:{port}/rtsph264720p",
            "利凌 IP 攝影機標準串流"),
        new("Axis 安迅士", 554,
            "rtsp://{user}:{pass}@{host}:{port}/axis-media/media.amp?camera={ch}",
            "rtsp://{user}:{pass}@{host}:{port}/axis-media/media.amp?camera={ch}&resolution=640x360",
            "Axis 網路攝影機與編碼器"),
        new("Hanwha 三星 (Wisenet)", 554,
            "rtsp://{user}:{pass}@{host}:{port}/profile2/media.smp",
            "rtsp://{user}:{pass}@{host}:{port}/profile3/media.smp",
            "Hanwha Vision / Samsung Techwin"),
        new("Synology Surveillance Station", 554,
            "rtsp://syno:{pass}@{host}:{port}/Sms={ch}.unicast",
            "rtsp://syno:{pass}@{host}:{port}/Sms={ch}.unicast",
            "群暉監控中心轉發串流")
    ];

    public static string GetProtocolDisplayTag(DvrProtocolType protocol) => protocol switch
    {
        DvrProtocolType.ICatchHttp => "iCatch HTTP",
        DvrProtocolType.Rtsp => "RTSP",
        DvrProtocolType.TutkP2p => "TUTK P2P",
        DvrProtocolType.Onvif => "ONVIF",
        DvrProtocolType.Hikvision => "Hikvision",
        DvrProtocolType.Dahua => "Dahua",
        DvrProtocolType.XMeye => "XMeye",
        DvrProtocolType.Uniview => "Uniview",
        DvrProtocolType.HlsHttp => "HLS / HTTP",
        _ => protocol.ToString()
    };

    public static int GetDefaultPort(DvrProtocolType protocol) => protocol switch
    {
        DvrProtocolType.ICatchHttp => 80,
        DvrProtocolType.Onvif => 80,
        DvrProtocolType.HlsHttp => 80,
        DvrProtocolType.TutkP2p => 80,
        DvrProtocolType.Hikvision => 8000,
        DvrProtocolType.Dahua => 37777,
        DvrProtocolType.XMeye => 34567,
        _ => 554
    };
}
