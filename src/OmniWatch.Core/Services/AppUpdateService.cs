using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OmniWatch.Core.Services;

public sealed record AppUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    string ReleaseTitle,
    string ReleaseNotes,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    bool IsUpdateAvailable,
    string? AssetName,
    string? DownloadUrl,
    long AssetSizeBytes,
    string? ExpectedSha256,
    bool IsPortableAsset,
    bool IsPortableRuntime);

public sealed record AppUpdateDownloadProgress(
    long BytesDownloaded,
    long TotalBytes,
    double Percent,
    double BytesPerSecond,
    TimeSpan? EstimatedRemaining);

/// <summary>
/// Zero-dependency GitHub Releases auto-updater supporting both:
/// 1. Standard Inno Setup installations (downloads Setup EXE and runs /SILENT /CLOSEAPPLICATIONS /AUTOUPDATE)
/// 2. Single-file Portable EXE builds (downloads Portable EXE, atomically swaps the running binary after exit, and auto-relaunches)
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultGitHubRepo = "netkids/OmniWatch";
    private const string RepoOverrideEnvVar = "OMNIWATCH_UPDATE_REPO";

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OmniWatch", GetCurrentVersionString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string GetCurrentVersionString()
    {
        var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            var clean = plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
            clean = clean.Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }

        var v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.0.0";
    }

    public static string ResolveRepository(string? overrideRepo = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideRepo))
            return overrideRepo.Trim();
        var env = Environment.GetEnvironmentVariable(RepoOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();
        return DefaultGitHubRepo;
    }

    public async Task<AppUpdateInfo> CheckForUpdateAsync(
        bool isPortableSingleFile,
        string? repositoryOverride = null,
        CancellationToken ct = default)
    {
        var repo = ResolveRepository(repositoryOverride);
        var currentVersion = GetCurrentVersionString();
        var apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";

        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(12));

        using var response = await SharedHttpClient.GetAsync(apiUrl, reqCts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new HttpRequestException(status switch
            {
                403 => "GitHub API 查詢次數暫時達上限，請稍候再試 (HTTP 403)",
                404 => $"找不到發行版本庫 ({repo}) 或尚未發佈 Release (HTTP 404)",
                _ => $"無法連線至更新伺服器 (HTTP {status} {response.ReasonPhrase})"
            });
        }

        var json = await response.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tagName = GetString(root, "tag_name") ?? string.Empty;
        var latestVersion = NormalizeVersionTag(tagName);
        var title = GetString(root, "name");
        if (string.IsNullOrWhiteSpace(title)) title = tagName;
        var body = GetString(root, "body") ?? string.Empty;
        var htmlUrl = GetString(root, "html_url") ?? $"https://github.com/{repo}/releases";

        DateTimeOffset? publishedAt = null;
        var pubRaw = GetString(root, "published_at");
        if (!string.IsNullOrWhiteSpace(pubRaw) &&
            DateTimeOffset.TryParse(pubRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedPub))
        {
            publishedAt = parsedPub;
        }

        var (assetName, downloadUrl, assetSize, sha256, isPortableAsset) = SelectBestAsset(root, isPortableSingleFile);
        bool isNewer = IsRemoteVersionNewer(currentVersion, latestVersion);

        return new AppUpdateInfo(
            CurrentVersion: currentVersion,
            LatestVersion: latestVersion,
            TagName: tagName,
            ReleaseTitle: title,
            ReleaseNotes: body,
            HtmlUrl: htmlUrl,
            PublishedAt: publishedAt,
            IsUpdateAvailable: isNewer && !string.IsNullOrWhiteSpace(downloadUrl),
            AssetName: assetName,
            DownloadUrl: downloadUrl,
            AssetSizeBytes: assetSize,
            ExpectedSha256: sha256,
            IsPortableAsset: isPortableAsset,
            IsPortableRuntime: isPortableSingleFile);
    }

    public async Task<string> DownloadUpdateAsync(
        AppUpdateInfo info,
        Action<AppUpdateDownloadProgress>? onProgress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl) || string.IsNullOrWhiteSpace(info.AssetName))
            throw new InvalidOperationException("此版本未提供可下載的 Windows 執行檔");

        var updatesDir = Path.Combine(Path.GetTempPath(), "OmniWatch-Updates");
        Directory.CreateDirectory(updatesDir);

        var safeName = SanitizeFileName(info.AssetName);
        var finalPath = Path.Combine(updatesDir, safeName);
        var partPath = finalPath + ".part";

        TryDelete(partPath);

        using var request = new HttpRequestMessage(HttpMethod.Get, info.DownloadUrl);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

        using var response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? info.AssetSizeBytes;
        await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sw = Stopwatch.StartNew();
        long downloaded = 0;
        long lastReportMs = -500;
        byte[] firstTwoBytes = new byte[2];
        int headerBytesCaptured = 0;

        try
        {
            await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true))
            {
                var buffer = new byte[262144];
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (headerBytesCaptured < 2)
                    {
                        int toCopy = Math.Min(2 - headerBytesCaptured, read);
                        Array.Copy(buffer, 0, firstTwoBytes, headerBytesCaptured, toCopy);
                        headerBytesCaptured += toCopy;
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    downloaded += read;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150)
                    {
                        lastReportMs = nowMs;
                        ReportDownloadProgress(downloaded, totalBytes, sw.Elapsed.TotalSeconds, onProgress);
                    }
                }
            }

            if (downloaded < 1024 * 1024 || headerBytesCaptured < 2 || firstTwoBytes[0] != (byte)'M' || firstTwoBytes[1] != (byte)'Z')
            {
                TryDelete(partPath);
                throw new InvalidDataException("下載的更新檔不完整或非有效的 Windows 執行檔 (PE/MZ 驗證失敗)。");
            }

            if (!string.IsNullOrWhiteSpace(info.ExpectedSha256))
            {
                var actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                var expected = info.ExpectedSha256.Trim().ToLowerInvariant();
                if (!string.Equals(actualHash, expected, StringComparison.Ordinal))
                {
                    TryDelete(partPath);
                    throw new InvalidDataException("下載檔案 SHA-256 校驗失敗，檔案可能在傳輸過程中損毀，請重試。");
                }
            }

            TryDelete(finalPath);
            File.Move(partPath, finalPath, overwrite: true);
            ReportDownloadProgress(downloaded, Math.Max(totalBytes, downloaded), sw.Elapsed.TotalSeconds, onProgress);
            return finalPath;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    /// <summary>
    /// Launches the update installer (for Inno Setup builds) or schedules a zero-downtime atomic
    /// EXE swap + auto-relaunch script (for single-file Portable builds).
    /// Returns <c>true</c> when the caller should shut down the current OmniWatch process immediately.
    /// </summary>
    public static bool LaunchUpdateAndPrepareShutdown(
        string downloadedExePath,
        bool isPortableAsset,
        out string errorMessage)
    {
        errorMessage = string.Empty;

        if (!File.Exists(downloadedExePath))
        {
            errorMessage = "找不到已下載的更新執行檔。";
            return false;
        }

        if (!isPortableAsset)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = downloadedExePath,
                    Arguments = "/SILENT /CLOSEAPPLICATIONS /NORESTART /SP- /AUTOUPDATE",
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"無法啟動安裝更新程式：{ex.Message}";
                return false;
            }
        }

        // Single-File Portable self-swap workflow
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            errorMessage = "無法取得目前執行檔路徑，請手動取代單檔可攜版執行檔。";
            return false;
        }

        var exeDir = Path.GetDirectoryName(currentExe);
        if (string.IsNullOrWhiteSpace(exeDir) || !CanWriteToDirectory(exeDir))
        {
            errorMessage = $"目前資料夾 ({exeDir}) 沒有寫入權限，無法原地覆寫單檔可攜版；請將可攜版移至可寫入資料夾，或至 GitHub 下載安裝版。";
            return false;
        }

        try
        {
            var updatesDir = Path.Combine(Path.GetTempPath(), "OmniWatch-Updates");
            Directory.CreateDirectory(updatesDir);
            var scriptPath = Path.Combine(updatesDir, $"swap-portable-{Guid.NewGuid():N}.cmd");
            int pid = Environment.ProcessId;

            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 >nul");
            sb.AppendLine("setlocal");
            sb.AppendLine($"set \"TARGET_PID={pid}\"");
            sb.AppendLine($"set \"SRC_EXE={downloadedExePath}\"");
            sb.AppendLine($"set \"DST_EXE={currentExe}\"");
            sb.AppendLine("set /a WAIT_COUNT=0");
            sb.AppendLine(":WAIT_EXIT");
            sb.AppendLine("tasklist /FI \"PID eq %TARGET_PID%\" 2>nul | find \"%TARGET_PID%\" >nul");
            sb.AppendLine("if %ERRORLEVEL%==0 (");
            sb.AppendLine("  set /a WAIT_COUNT+=1");
            sb.AppendLine("  if %WAIT_COUNT% LSS 25 (");
            sb.AppendLine("    timeout /t 1 /nobreak >nul");
            sb.AppendLine("    goto WAIT_EXIT");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine("set /a COPY_TRY=0");
            sb.AppendLine(":DO_COPY");
            sb.AppendLine("copy /Y \"%SRC_EXE%\" \"%DST_EXE%\" >nul 2>&1");
            sb.AppendLine("if %ERRORLEVEL% NEQ 0 (");
            sb.AppendLine("  set /a COPY_TRY+=1");
            sb.AppendLine("  if %COPY_TRY% LSS 15 (");
            sb.AppendLine("    timeout /t 1 /nobreak >nul");
            sb.AppendLine("    goto DO_COPY");
            sb.AppendLine("  )");
            sb.AppendLine(")");
            sb.AppendLine("del /F /Q \"%SRC_EXE%\" >nul 2>&1");
            sb.AppendLine("start \"\" \"%DST_EXE%\"");
            sb.AppendLine("(goto) 2>nul & del \"%~f0\"");

            // Write UTF-8 without BOM so cmd.exe parses @echo off cleanly on line 1
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"建立自動替換更新腳本失敗：{ex.Message}";
            return false;
        }
    }

    public static bool IsRemoteVersionNewer(string currentVersion, string latestVersion)
    {
        if (!TryParseVersion(currentVersion, out var cur) || !TryParseVersion(latestVersion, out var lat))
            return false;
        return lat > cur;
    }

    public static bool TryParseVersion(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var clean = NormalizeVersionTag(raw);
        var dashIdx = clean.IndexOf('-');
        if (dashIdx > 0)
            clean = clean[..dashIdx];

        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
            return false;

        int build = parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) ? b : 0;
        int rev = parts.Length >= 4 && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : 0;
        version = new Version(major, minor, build, rev);
        return true;
    }

    private static string NormalizeVersionTag(string tag)
    {
        var s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        return s.Trim();
    }

    private static (string? Name, string? Url, long Size, string? Sha256, bool IsPortable) SelectBestAsset(
        JsonElement releaseRoot, bool preferPortable)
    {
        if (!releaseRoot.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
            return (null, null, 0, null, false);

        (string Name, string Url, long Size, string? Sha256, bool IsPortable)? setupCandidate = null;
        (string Name, string Url, long Size, string? Sha256, bool IsPortable)? portableCandidate = null;

        foreach (var item in assetsProp.EnumerateArray())
        {
            var name = GetString(item, "name");
            var url = GetString(item, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                continue;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                continue;

            long size = item.TryGetProperty("size", out var szProp) && szProp.TryGetInt64(out var sz) ? sz : 0;
            string? sha256 = null;
            var digest = GetString(item, "digest");
            if (!string.IsNullOrWhiteSpace(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha256 = digest["sha256:".Length..].Trim();

            if (name.Contains("Portable", StringComparison.OrdinalIgnoreCase))
                portableCandidate = (name, url, size, sha256, true);
            else if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                setupCandidate = (name, url, size, sha256, false);
        }

        var chosen = preferPortable
            ? (portableCandidate ?? setupCandidate)
            : (setupCandidate ?? portableCandidate);

        return chosen.HasValue
            ? (chosen.Value.Name, chosen.Value.Url, chosen.Value.Size, chosen.Value.Sha256, chosen.Value.IsPortable)
            : (null, null, 0, null, false);
    }

    private static void ReportDownloadProgress(
        long downloaded, long totalBytes, double elapsedSec, Action<AppUpdateDownloadProgress>? onProgress)
    {
        if (onProgress is null) return;
        double speed = elapsedSec > 0.2 ? downloaded / elapsedSec : 0;
        double pct = totalBytes > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes, 0, 100) : 0;
        TimeSpan? eta = null;
        if (totalBytes > downloaded && speed > 1024)
        {
            double rem = (totalBytes - downloaded) / speed;
            if (double.IsFinite(rem) && rem is >= 0 and <= 86400)
                eta = TimeSpan.FromSeconds(rem);
        }
        onProgress(new AppUpdateDownloadProgress(downloaded, totalBytes, pct, speed, eta));
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".ow_write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
