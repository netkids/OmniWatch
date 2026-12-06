using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OmniWatch.Protocols.Hikvision;
using OmniWatch.Protocols.Tutk;

namespace OmniWatch.Protocols.Licensing;

/// <summary>
/// Cloud License Provisioning client that authenticates with the official license API using HMAC-SHA256,
/// decrypts the AES-256-GCM authorization payload (including TUTK License Key, plan, and expiration),
/// caches an OS-bound encrypted offline grace lease via Windows DPAPI, and dynamically provisions
/// (or revokes) the active TUTK key in memory.
/// </summary>
public sealed class CloudLicenseClient : IDisposable
{
    public const string ApiUrlEnvVar = "OMNIWATCH_LICENSE_API_URL";
    public const string ApiSecretEnvVar = "OMNIWATCH_LICENSE_API_SECRET";

    private sealed class OfflineCacheEnvelope
    {
        public long CachedAtUnix { get; set; }
        public CloudLicensePayload Payload { get; set; } = new();
    }

    private readonly HttpClient _httpClient;
    private readonly string _cacheFilePath;
    private Timer? _refreshTimer;
    private string? _configuredApiUrl;
    private string? _configuredApiSecret;
    private string _activationCode = string.Empty;
    private bool _disposed;

    public CloudLicensePayload? CurrentLicense { get; private set; }
    public string LastStatusMessage { get; private set; } = "未啟用雲端授權（標準開源模式）";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ResolveApiUrl()) && !string.IsNullOrWhiteSpace(ResolveApiSecret());

    public event Action<CloudLicenseFetchResult>? LicenseStateChanged;

    public CloudLicenseClient(string? customCacheDirectory = null)
    {
        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        var dir = customCacheDirectory
            ?? (!string.IsNullOrWhiteSpace(envDataDir) ? envDataDir.Trim() : null)
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "OmniWatch");
        Directory.CreateDirectory(dir);
        _cacheFilePath = Path.Combine(dir, "cloud-license.bin");

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OmniWatch", GetAppVersion()));
    }

    public void Configure(string? apiUrl, string? activationCode, string? apiSecretOverride = null)
    {
        _configuredApiUrl = string.IsNullOrWhiteSpace(apiUrl) ? null : apiUrl.Trim();
        _activationCode = activationCode?.Trim() ?? string.Empty;
        _configuredApiSecret = string.IsNullOrWhiteSpace(apiSecretOverride) ? null : apiSecretOverride.Trim();
    }

    public string? ResolveApiUrl()
    {
        var env = Environment.GetEnvironmentVariable(ApiUrlEnvVar);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        if (!string.IsNullOrWhiteSpace(_configuredApiUrl)) return _configuredApiUrl;

        return CloudLicenseEmbeddedConfig.TryGetApiUrl();
    }

    public string? ResolveApiSecret()
    {
        var env = Environment.GetEnvironmentVariable(ApiSecretEnvVar);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        if (!string.IsNullOrWhiteSpace(_configuredApiSecret)) return _configuredApiSecret;

        return CloudLicenseEmbeddedConfig.TryGetApiSecret();
    }

    /// <summary>
    /// Contacts the official cloud license API with HMAC-SHA256 authentication and AES-256-GCM response decryption.
    /// Automatically falls back to a valid DPAPI-encrypted offline grace cache only on transient network errors,
    /// and immediately revokes active keys when the server explicitly rejects/revokes authorization (401/403).
    /// </summary>
    public async Task<CloudLicenseFetchResult> FetchAndApplyAsync(CancellationToken ct = default)
    {
        var apiUrl = ResolveApiUrl();
        var apiSecret = ResolveApiSecret();

        if (string.IsNullOrWhiteSpace(apiUrl))
        {
            LastStatusMessage = "未設定雲端授權 API 位址（目前以標準開源模式運行）";
            return Notify(new CloudLicenseFetchResult(false, false, "NOT_CONFIGURED", LastStatusMessage, null));
        }

        if (string.IsNullOrWhiteSpace(apiSecret))
        {
            LastStatusMessage = "缺少雲端授權 API 驗證密鑰（請於正式建置時以 -LicenseApiSecret 內嵌或設定環境變數）";
            return Notify(new CloudLicenseFetchResult(false, false, "MISSING_SECRET", LastStatusMessage, null));
        }

        var machineId = MachineIdProvider.GetMachineId();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        var reqModel = new CloudLicenseRequest
        {
            AppId = "OmniWatch",
            AppVersion = GetAppVersion(),
            MachineId = machineId,
            MachineName = Environment.MachineName,
            ActivationCode = _activationCode,
            Timestamp = timestamp,
            Nonce = nonce
        };

        var rawBody = JsonSerializer.Serialize(reqModel);
        var signature = CloudLicenseCrypto.ComputeRequestSignature(apiSecret, timestamp, nonce, rawBody);

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, apiUrl)
            {
                Content = new StringContent(rawBody, Encoding.UTF8, "application/json")
            };
            httpReq.Headers.Add("X-OmniWatch-Timestamp", timestamp.ToString());
            httpReq.Headers.Add("X-OmniWatch-Nonce", nonce);
            httpReq.Headers.Add("X-OmniWatch-Signature", signature);

            using var resp = await _httpClient.SendAsync(httpReq, ct).ConfigureAwait(false);
            var respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            CloudLicenseEncryptedResponse? envelope = null;
            try
            {
                envelope = JsonSerializer.Deserialize<CloudLicenseEncryptedResponse>(respText);
            }
            catch
            {
            }

            // Explicit server revocation / unauthorized / expired -> immediately clear cached lease and TUTK key!
            if ((int)resp.StatusCode is 401 or 403 or 409)
            {
                RevokeLocalAuthorization();
                var code = envelope?.Code ?? $"HTTP_{(int)resp.StatusCode}";
                var msg = envelope?.Message ?? $"雲端授權遭拒 ({(int)resp.StatusCode})，已停用雲端下發金鑰";
                LastStatusMessage = msg;
                return Notify(new CloudLicenseFetchResult(false, false, code, msg, null));
            }

            if (!resp.IsSuccessStatusCode || envelope is null || !envelope.Ok)
            {
                var errCode = envelope?.Code ?? $"HTTP_{(int)resp.StatusCode}";
                var errMsg = envelope?.Message ?? $"雲端授權伺服器回應異常 ({(int)resp.StatusCode})";
                return TryFallbackOfflineCache(errCode, errMsg);
            }

            if (string.IsNullOrWhiteSpace(envelope.Iv) ||
                string.IsNullOrWhiteSpace(envelope.Tag) ||
                string.IsNullOrWhiteSpace(envelope.Ciphertext))
            {
                LastStatusMessage = "雲端授權回應缺少必要的 AES-256-GCM 加密欄位";
                return Notify(new CloudLicenseFetchResult(false, false, "INVALID_ENVELOPE", LastStatusMessage, null));
            }

            string decryptedJson;
            try
            {
                decryptedJson = CloudLicenseCrypto.DecryptResponsePayload(
                    apiSecret, machineId, nonce, envelope.Iv, envelope.Tag, envelope.Ciphertext);
            }
            catch (CryptographicException)
            {
                LastStatusMessage = "雲端授權回應解密或完整性驗證失敗（密鑰不符或封包遭竄改）";
                return Notify(new CloudLicenseFetchResult(false, false, "DECRYPT_FAILED", LastStatusMessage, null));
            }

            var payload = JsonSerializer.Deserialize<CloudLicensePayload>(decryptedJson);
            if (payload is null)
            {
                LastStatusMessage = "解密後之授權內容格式無效";
                return Notify(new CloudLicenseFetchResult(false, false, "INVALID_PAYLOAD", LastStatusMessage, null));
            }

            if (!string.IsNullOrWhiteSpace(payload.MachineId) &&
                !string.Equals(payload.MachineId, machineId, StringComparison.OrdinalIgnoreCase))
            {
                RevokeLocalAuthorization();
                LastStatusMessage = "雲端授權機器碼不符，已拒絕套用";
                return Notify(new CloudLicenseFetchResult(false, false, "MACHINE_MISMATCH", LastStatusMessage, null));
            }

            if (payload.IsExpired)
            {
                RevokeLocalAuthorization();
                LastStatusMessage = $"授權已於 {payload.ExpiresDisplayText} 到期，請續約後重新驗證";
                return Notify(new CloudLicenseFetchResult(false, false, "EXPIRED", LastStatusMessage, payload));
            }

            ApplyActivePayload(payload);
            SaveOfflineCache(payload);
            SchedulePeriodicRefresh(payload.RefreshAfterSec);

            LastStatusMessage = $"✅ 雲端授權驗證成功 · 方案：{payload.Plan} · 效期：{payload.ExpiresDisplayText}";
            return Notify(new CloudLicenseFetchResult(true, false, "OK", LastStatusMessage, payload));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return TryFallbackOfflineCache("NETWORK_ERROR", $"無法連線授權伺服器：{ex.Message}");
        }
    }

    public void RevokeLocalAuthorization()
    {
        CurrentLicense = null;
        TutkNativeLibrary.SetCloudProvisionedKey(null);
        TutkTunnelSessionPool.ShutdownAll();
        HikvisionSdkNative.SetCloudProvisionedEzviz(null);
        try
        {
            if (File.Exists(_cacheFilePath))
                File.Delete(_cacheFilePath);
        }
        catch
        {
        }
    }

    private void ApplyActivePayload(CloudLicensePayload payload)
    {
        CurrentLicense = payload;
        if (payload.AllowP2p && !string.IsNullOrWhiteSpace(payload.TutkLicenseKey))
        {
            TutkNativeLibrary.SetCloudProvisionedKey(payload.TutkLicenseKey);
        }
        else
        {
            TutkNativeLibrary.SetCloudProvisionedKey(null);
            TutkTunnelSessionPool.ShutdownAll();
        }

        if (payload.AllowP2p && !string.IsNullOrWhiteSpace(payload.EzvizAccessToken))
        {
            HikvisionSdkNative.SetCloudProvisionedEzviz(
                payload.EzvizAccessToken,
                payload.EzvizServerAddress,
                payload.EzvizAppId);
        }
        else
        {
            HikvisionSdkNative.SetCloudProvisionedEzviz(null);
        }
    }

    private void SchedulePeriodicRefresh(int refreshAfterSec)
    {
        int clampedSec = Math.Clamp(refreshAfterSec > 0 ? refreshAfterSec : 21600, 300, 86400);
        _refreshTimer?.Dispose();
        _refreshTimer = new Timer(_ =>
        {
            if (!_disposed)
                _ = Task.Run(() => FetchAndApplyAsync());
        }, null, TimeSpan.FromSeconds(clampedSec), TimeSpan.FromSeconds(clampedSec));
    }

    private CloudLicenseFetchResult TryFallbackOfflineCache(string networkCode, string networkMessage)
    {
        var cached = TryLoadOfflineCache();
        if (cached is not null)
        {
            ApplyActivePayload(cached);
            LastStatusMessage = $"⚠ 離線寬限授權運行中（方案：{cached.Plan}，原錯誤：{networkMessage}）";
            return Notify(new CloudLicenseFetchResult(true, true, "OFFLINE_GRACE", LastStatusMessage, cached));
        }

        LastStatusMessage = networkMessage;
        return Notify(new CloudLicenseFetchResult(false, false, networkCode, networkMessage, null));
    }

    private void SaveOfflineCache(CloudLicensePayload payload)
    {
        if (payload.OfflineGraceHours <= 0 || !OperatingSystem.IsWindows())
            return;

        try
        {
            var env = new OfflineCacheEnvelope
            {
                CachedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Payload = payload
            };
            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(env));
            var entropy = Encoding.UTF8.GetBytes($"OmniWatch.OfflineCache|{MachineIdProvider.GetMachineId()}");
            var encrypted = WinDpapiProtect(jsonBytes, entropy);
            if (encrypted is not null)
                File.WriteAllBytes(_cacheFilePath, encrypted);
        }
        catch
        {
        }
    }

    private CloudLicensePayload? TryLoadOfflineCache()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(_cacheFilePath))
            return null;

        try
        {
            var encrypted = File.ReadAllBytes(_cacheFilePath);
            var entropy = Encoding.UTF8.GetBytes($"OmniWatch.OfflineCache|{MachineIdProvider.GetMachineId()}");
            var jsonBytes = WinDpapiUnprotect(encrypted, entropy);
            if (jsonBytes is null)
                return null;
            var env = JsonSerializer.Deserialize<OfflineCacheEnvelope>(Encoding.UTF8.GetString(jsonBytes));
            if (env?.Payload is null)
                return null;

            var p = env.Payload;
            if (p.IsExpired)
                return null;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long graceLimit = env.CachedAtUnix + Math.Clamp(p.OfflineGraceHours, 0, 720) * 3600L;
            if (now > graceLimit)
                return null;

            if (!string.IsNullOrWhiteSpace(p.MachineId) &&
                !string.Equals(p.MachineId, MachineIdProvider.GetMachineId(), StringComparison.OrdinalIgnoreCase))
                return null;

            return p;
        }
        catch
        {
            return null;
        }
    }

    private CloudLicenseFetchResult Notify(CloudLicenseFetchResult res)
    {
        LicenseStateChanged?.Invoke(res);
        return res;
    }

    private static string GetAppVersion() =>
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? WinDpapiProtect(byte[] data, byte[] entropy)
    {
        var inBlob = AllocBlob(data);
        var entBlob = AllocBlob(entropy);
        DataBlob outBlob = default;
        try
        {
            if (!CryptProtectData(ref inBlob, "OmniWatchCloudLicense", ref entBlob, IntPtr.Zero, IntPtr.Zero, 0x01, out outBlob))
                return null;
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            FreeManagedBlob(inBlob);
            FreeManagedBlob(entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? WinDpapiUnprotect(byte[] encrypted, byte[] entropy)
    {
        var inBlob = AllocBlob(encrypted);
        var entBlob = AllocBlob(entropy);
        DataBlob outBlob = default;
        try
        {
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, 0x01, out outBlob))
                return null;
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            FreeManagedBlob(inBlob);
            FreeManagedBlob(entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeManagedBlob(DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(blob.pbData);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshTimer?.Dispose();
        _httpClient.Dispose();
    }
}
