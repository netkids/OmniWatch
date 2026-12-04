using System.Security.Cryptography;
using System.Text;

namespace OmniWatch.Protocols.Licensing;

/// <summary>
/// Holds compile-time encrypted Cloud License API endpoint URL and HMAC/AES shared secret
/// embedded during official builds via -p:LicenseApiUrl="..." -p:LicenseApiSecret="..."
/// (or OMNIWATCH_LICENSE_API_URL / OMNIWATCH_LICENSE_API_SECRET environment variables).
/// </summary>
internal static partial class CloudLicenseEmbeddedConfig
{
    private static partial void GetEmbeddedValues(
        out byte[]? urlSalt, out byte[]? urlCipher,
        out byte[]? secretSalt, out byte[]? secretCipher);

    public static string? TryGetApiUrl()
    {
        GetEmbeddedValues(out var salt, out var cipher, out _, out _);
        return Decrypt(salt, cipher, "OmniWatch.CloudLic.Url.v1"u8);
    }

    public static string? TryGetApiSecret()
    {
        GetEmbeddedValues(out _, out _, out var salt, out var cipher);
        return Decrypt(salt, cipher, "OmniWatch.CloudLic.Secret.v1"u8);
    }

    private static string? Decrypt(byte[]? salt, byte[]? cipher, ReadOnlySpan<byte> domain)
    {
        if (salt is not { Length: 32 } || cipher is not { Length: > 0 })
            return null;

        byte[] plain = new byte[cipher.Length];
        byte[] blockInput = new byte[salt.Length + domain.Length + 4];
        try
        {
            Buffer.BlockCopy(salt, 0, blockInput, 0, salt.Length);
            domain.CopyTo(blockInput.AsSpan(salt.Length));

            int offset = 0;
            int counter = 0;
            while (offset < cipher.Length)
            {
                blockInput[salt.Length + domain.Length] = (byte)(counter & 0xFF);
                blockInput[salt.Length + domain.Length + 1] = (byte)((counter >> 8) & 0xFF);
                blockInput[salt.Length + domain.Length + 2] = (byte)((counter >> 16) & 0xFF);
                blockInput[salt.Length + domain.Length + 3] = (byte)((counter >> 24) & 0xFF);

                byte[] ks = SHA256.HashData(blockInput);
                int take = Math.Min(ks.Length, cipher.Length - offset);
                for (int i = 0; i < take; i++)
                    plain[offset + i] = (byte)(cipher[offset + i] ^ ks[i]);
                Array.Clear(ks);
                offset += take;
                counter++;
            }

            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            Array.Clear(plain);
            Array.Clear(blockInput);
        }
    }
}
