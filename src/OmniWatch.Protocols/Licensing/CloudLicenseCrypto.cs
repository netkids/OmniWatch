using System.Security.Cryptography;
using System.Text;

namespace OmniWatch.Protocols.Licensing;

/// <summary>
/// Standard cryptographic primitives shared between OmniWatch client and official cloud license API server:
/// - Request authentication : HMAC-SHA256(apiSecret, "{timestamp}.{nonce}.{rawJsonBody}") -> Base64
/// - Session key derivation : SHA-256("OmniWatch.License.Key.v1|" + apiSecret + "|" + nonce) -> 32-byte AES-256 key
/// - Response encryption    : AES-256-GCM with 12-byte random IV, 16-byte Tag, and AAD = "{machineId}:{nonce}"
/// </summary>
public static class CloudLicenseCrypto
{
    public const string KeyDerivationPrefix = "OmniWatch.License.Key.v1|";

    public static string ComputeRequestSignature(string apiSecret, long timestamp, string nonce, string rawJsonBody)
    {
        var signingInput = $"{timestamp}.{nonce}.{rawJsonBody}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret));
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
        return Convert.ToBase64String(mac);
    }

    public static bool VerifyRequestSignature(string apiSecret, long timestamp, string nonce, string rawJsonBody, string expectedBase64Signature)
    {
        try
        {
            var actual = Convert.FromBase64String(ComputeRequestSignature(apiSecret, timestamp, nonce, rawJsonBody));
            var expected = Convert.FromBase64String(expectedBase64Signature);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public static byte[] DeriveSessionAesKey(string apiSecret, string nonce)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{KeyDerivationPrefix}{apiSecret}|{nonce}"));
    }

    /// <summary>
    /// Encrypts plaintext JSON payload using AES-256-GCM (also used as reference by official server implementations).
    /// </summary>
    public static (string IvBase64, string TagBase64, string CiphertextBase64) EncryptResponsePayload(
        string apiSecret,
        string machineId,
        string nonce,
        string plaintextJson)
    {
        var key = DeriveSessionAesKey(apiSecret, nonce);
        var iv = RandomNumberGenerator.GetBytes(12);
        var aad = Encoding.UTF8.GetBytes($"{machineId}:{nonce}");
        var plainBytes = Encoding.UTF8.GetBytes(plaintextJson);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[16];

        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(iv, plainBytes, cipherBytes, tag, aad);
            return (Convert.ToBase64String(iv), Convert.ToBase64String(tag), Convert.ToBase64String(cipherBytes));
        }
        finally
        {
            Array.Clear(key);
            Array.Clear(plainBytes);
        }
    }

    /// <summary>
    /// Decrypts and authenticates an AES-256-GCM encrypted response from the official license server.
    /// Throws CryptographicException if tampered, wrong secret, or mismatched machineId/nonce AAD.
    /// </summary>
    public static string DecryptResponsePayload(
        string apiSecret,
        string machineId,
        string nonce,
        string ivBase64,
        string tagBase64,
        string ciphertextBase64)
    {
        var key = DeriveSessionAesKey(apiSecret, nonce);
        var iv = Convert.FromBase64String(ivBase64);
        var tag = Convert.FromBase64String(tagBase64);
        var cipherBytes = Convert.FromBase64String(ciphertextBase64);
        var plainBytes = new byte[cipherBytes.Length];
        var aad = Encoding.UTF8.GetBytes($"{machineId}:{nonce}");

        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(iv, cipherBytes, tag, plainBytes, aad);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            Array.Clear(key);
            Array.Clear(plainBytes);
        }
    }
}
