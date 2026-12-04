using FFmpeg.AutoGen;

namespace OmniWatch.Media;

public static class FFmpegBootstrap
{
    private static readonly Lock InitLock = new();

    public static bool IsInitialized { get; private set; }
    public static string? LoadedPath { get; private set; }
    public static string StatusMessage { get; private set; } = "尚未初始化 FFmpeg";

    public static bool TryInitialize(string? preferredDirectory = null)
    {
        lock (InitLock)
        {
            if (IsInitialized)
                return true;

            var candidates = CollectCandidateDirectories(preferredDirectory);
            foreach (var dir in candidates)
            {
                if (!Directory.Exists(dir))
                    continue;

                var hasAvCodec = Directory.EnumerateFiles(dir, "avcodec-*.dll").Any() ||
                                 File.Exists(Path.Combine(dir, "libavcodec.so"));
                if (!hasAvCodec)
                {
                    continue;
                }

                try
                {
                    ffmpeg.RootPath = dir;
                    var ver = ffmpeg.avcodec_version();
                    var major = ver >> 16;
                    var minor = (ver >> 8) & 0xFF;
                    var micro = ver & 0xFF;

                    ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);

                    IsInitialized = true;
                    LoadedPath = dir;
                    StatusMessage = $"FFmpeg 就緒 (avcodec {major}.{minor}.{micro}) @ {dir}";
                    return true;
                }
                catch (Exception ex)
                {
                    StatusMessage = $"載入 FFmpeg ({dir}) 失敗: {ex.Message}";
                }
            }

            StatusMessage = "未偵測到 FFmpeg 8.1 LGPL Shared DLL (avcodec-*.dll)。請執行 scripts/fetch-ffmpeg-lgpl.ps1 取得合法 LGPL 元件。";
            return false;
        }
    }

    private static List<string> CollectCandidateDirectories(string? preferredDirectory)
    {
        var list = new List<string>();
        void AddIfValid(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase))
                list.Add(p);
        }

        AddIfValid(preferredDirectory);
        AddIfValid(Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
        AddIfValid(Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin"));
        AddIfValid(AppContext.BaseDirectory);
        AddIfValid(Environment.GetEnvironmentVariable("OMNIWATCH_FFMPEG_DIR"));
        AddIfValid(Environment.GetEnvironmentVariable("FFMPEG_BIN"));

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var seg in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddIfValid(seg);
            }
        }

        return list;
    }
}
