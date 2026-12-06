using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OmniWatch.Tunnel;

/// <summary>
/// End-to-end cryptography for OmniTunnel (HKDF-SHA256 session key derivation + AES-256-GCM packet AEAD).
/// Neither Cloudflare Workers nor any intermediate network node can read tunnel payloads or site secrets.
/// </summary>
public static class TunnelCrypto
{
    public const byte DirectionClientToAgent = 0x01;
    public const byte DirectionAgentToClient = 0x02;
    public const int TagSize = 16;
    public const int HeaderOverhead = 1 + 8 + TagSize; // dir(1) + counter(8) + tag(16) = 25 bytes

    /// <summary>
    /// Computes the non-reversible room authentication token sent to Cloudflare DO:
    /// lowercase hex SHA-256(siteCode.ToUpperInvariant() + ":" + siteSecret).
    /// </summary>
    public static string ComputeAuthHash(string siteCode, string siteSecret)
    {
        var input = $"{siteCode.Trim().ToUpperInvariant()}:{siteSecret.Trim()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Derives a unique 256-bit ephemeral AES-GCM session key per connection using HKDF-SHA256.
    /// </summary>
    public static byte[] DeriveSessionKey(string siteSecret, string clientNonceHex, string agentNonceHex)
    {
        var ikm = Encoding.UTF8.GetBytes(siteSecret.Trim());
        var salt = Encoding.UTF8.GetBytes($"{clientNonceHex}:{agentNonceHex}");
        var info = Encoding.UTF8.GetBytes("OmniWatch.OmniTunnel.SessionKey.v1");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt, info);
    }

    public static string GenerateNonceHex(int numBytes = 16)
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(numBytes)).ToLowerInvariant();
    }

    /// <summary>
    /// Encrypts plaintext into [dir:1][counter:8][ciphertext:N][tag:16].
    /// </summary>
    public static byte[] Encrypt(byte[] sessionKey, byte direction, ulong counter, ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[HeaderOverhead + plaintext.Length];
        output[0] = direction;
        BinaryPrimitives.WriteUInt64BigEndian(output.AsSpan(1, 8), counter);

        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = direction;
        nonce[1] = 0x4F; // 'O'
        nonce[2] = 0x57; // 'W'
        nonce[3] = 0x01;
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(4, 8), counter);

        var cipherSpan = output.AsSpan(9, plaintext.Length);
        var tagSpan = output.AsSpan(9 + plaintext.Length, TagSize);

        using var aes = new AesGcm(sessionKey, TagSize);
        aes.Encrypt(nonce, plaintext, cipherSpan, tagSpan);
        return output;
    }

    /// <summary>
    /// Decrypts a packet produced by <see cref="Encrypt"/>, verifying the expected direction and GCM tag.
    /// </summary>
    public static bool TryDecrypt(
        byte[] sessionKey,
        byte expectedDirection,
        ReadOnlySpan<byte> packet,
        out byte[] plaintext)
    {
        plaintext = [];
        if (packet.Length < HeaderOverhead)
            return false;

        byte dir = packet[0];
        if (dir != expectedDirection)
            return false;

        ulong counter = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(1, 8));
        int plainLen = packet.Length - HeaderOverhead;

        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = dir;
        nonce[1] = 0x4F;
        nonce[2] = 0x57;
        nonce[3] = 0x01;
        BinaryPrimitives.WriteUInt64BigEndian(nonce.Slice(4, 8), counter);

        var cipherSpan = packet.Slice(9, plainLen);
        var tagSpan = packet.Slice(9 + plainLen, TagSize);
        var plain = new byte[plainLen];

        try
        {
            using var aes = new AesGcm(sessionKey, TagSize);
            aes.Decrypt(nonce, cipherSpan, tagSpan, plain);
            plaintext = plain;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
