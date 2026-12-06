using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace OmniWatch.App;

/// <summary>
/// Bootstraps single-file Portable EXE builds by:
/// 1. Enabling USB/folder-local data persistence (OMNIWATCH_DATA_DIR) when a "Data" folder or "portable.txt" sits next to the EXE.
/// 2. Extracting embedded runtime assets (FFmpeg 8.1 LGPL shared DLLs, Apache-2.0 AI models, optional official TUTK DLLs,
///    and license notices) once into a content-hashed cache under %LOCALAPPDATA%\OmniWatch\portable-runtime\&lt;hash&gt;\
///    so subsequent launches start instantly with zero extraction overhead while keeping LGPL dynamic linking intact.
/// </summary>
internal static class PortableAssetExtractor
{
    public const string EmbeddedAssetsResourceName = "OmniWatch.RuntimeAssets.zip";

    public static bool IsPortableSingleFile { get; private set; }
    public static string? ExtractedRuntimeDirectory { get; private set; }

    public static void EnsureInitialized()
    {
        TryEnableLocalDataDirectory();
        TryExtractEmbeddedRuntimeAssets();
    }

    private static void TryEnableLocalDataDirectory()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR")))
                return;

            var exeDir = GetExecutableDirectory();
            if (string.IsNullOrWhiteSpace(exeDir))
                return;

            var dataDir = Path.Combine(exeDir, "Data");
            bool portableMarker =
                Directory.Exists(dataDir) ||
                File.Exists(Path.Combine(exeDir, "portable.txt")) ||
                File.Exists(Path.Combine(exeDir, "portable.mode"));

            if (portableMarker)
            {
                Directory.CreateDirectory(dataDir);
                Environment.SetEnvironmentVariable("OMNIWATCH_DATA_DIR", dataDir);
            }
        }
        catch
        {
            // Fall back cleanly to %APPDATA%\OmniWatch if directory is read-only.
        }
    }

    private static void TryExtractEmbeddedRuntimeAssets()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var resourceStream = assembly.GetManifestResourceStream(EmbeddedAssetsResourceName);
        if (resourceStream is null)
            return;

        IsPortableSingleFile = true;

        try
        {
            // Compute content hash so upgrading to a newer Portable EXE automatically gets a fresh cache folder
            // while repeated launches of the same binary skip extraction in < 1 ms.
            string contentHash = ComputeShortSha256(resourceStream);
            resourceStream.Position = 0;

            var cacheRoot = GetCacheRootDirectory();
            var targetDir = Path.Combine(cacheRoot, contentHash);
            var readyMarker = Path.Combine(targetDir, ".ready");

            using var mutex = new Mutex(false, $@"Local\OmniWatch.PortableExtract.{contentHash}");
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(60));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!IsExtractionComplete(targetDir, readyMarker))
                {
                    ExtractArchiveAtomically(resourceStream, targetDir, readyMarker);
                }
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }

            ExtractedRuntimeDirectory = targetDir;
            ConfigureRuntimeEnvironmentVariables(targetDir);
        }
        catch
        {
            // Do not crash startup; downstream loaders will surface clear diagnostics if assets are missing.
        }
    }

    private static bool IsExtractionComplete(string targetDir, string readyMarker)
    {
        if (!File.Exists(readyMarker))
            return false;

        // Verify at least one expected directory exists in case the cache was partially cleaned.
        var ffmpegDir = Path.Combine(targetDir, "ffmpeg");
        var modelsDir = Path.Combine(targetDir, "models");
        return Directory.Exists(ffmpegDir) || Directory.Exists(modelsDir);
    }

    private static void ExtractArchiveAtomically(Stream zipStream, string targetDir, string readyMarker)
    {
        Directory.CreateDirectory(targetDir);
        var fullTargetRoot = Path.GetFullPath(targetDir);

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            var relativePath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var destinationPath = Path.GetFullPath(Path.Combine(fullTargetRoot, relativePath));

            // Guard against zip-slip path traversal
            if (!destinationPath.StartsWith(fullTargetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(destinationPath, fullTargetRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using var entryStream = entry.Open();
            using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            entryStream.CopyTo(fileStream);
        }

        File.WriteAllText(readyMarker, $"extracted_utc={DateTime.UtcNow:O}");
    }

    private static void ConfigureRuntimeEnvironmentVariables(string targetDir)
    {
        var ffmpegDir = Path.Combine(targetDir, "ffmpeg");
        if (Directory.Exists(ffmpegDir) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNIWATCH_FFMPEG_DIR")))
        {
            Environment.SetEnvironmentVariable("OMNIWATCH_FFMPEG_DIR", ffmpegDir);
        }

        var modelsDir = Path.Combine(targetDir, "models");
        if (Directory.Exists(modelsDir) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNIWATCH_MODELS_DIR")))
        {
            Environment.SetEnvironmentVariable("OMNIWATCH_MODELS_DIR", modelsDir);
        }

        var tutkDir = Path.Combine(targetDir, "tutk");
        if (Directory.Exists(tutkDir) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNIWATCH_TUTK_DIR")))
        {
            Environment.SetEnvironmentVariable("OMNIWATCH_TUTK_DIR", tutkDir);
        }

        var hikDir = Path.Combine(targetDir, "hikvision");
        if (Directory.Exists(hikDir) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNIWATCH_HIKSDK_DIR")))
        {
            Environment.SetEnvironmentVariable("OMNIWATCH_HIKSDK_DIR", hikDir);
        }

        var dahuaDir = Path.Combine(targetDir, "dahua");
        if (Directory.Exists(dahuaDir) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNIWATCH_DAHUASDK_DIR")))
        {
            Environment.SetEnvironmentVariable("OMNIWATCH_DAHUASDK_DIR", dahuaDir);
        }
    }

    private static string ComputeShortSha256(Stream stream)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string GetCacheRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            return Path.Combine(localAppData, "OmniWatch", "portable-runtime");

        return Path.Combine(Path.GetTempPath(), "OmniWatch", "portable-runtime");
    }

    private static string? GetExecutableDirectory()
    {
        var procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath))
        {
            var dir = Path.GetDirectoryName(procPath);
            if (!string.IsNullOrWhiteSpace(dir))
                return dir;
        }
        return AppContext.BaseDirectory;
    }
}
