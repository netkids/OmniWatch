using System.Security.Cryptography;
using System.Text;

namespace OmniWatch.Protocols.Tutk;

/// <summary>
/// Holds an optional compile-time encrypted TUTK License Key embedded directly into OmniWatch.Protocols.dll
/// when official builds are compiled with -p:TutkLicenseKey="..." or OMNIWATCH_TUTK_LICENSE_KEY.
/// No plaintext tutk.lic file is ever shipped to end users.
/// </summary>
internal static partial class TutkEmbeddedLicense
{
    private static partial void GetEncryptedPayload(out byte[]? salt, out byte[]? cipher);

    public static bool HasEmbeddedKey
    {
        get
        {
            byte[]? salt = null;
            byte[]? cipher = null;
            GetEncryptedPayload(out salt, out cipher);
            return salt is { Length: 32 } && cipher is { Length: > 0 };
        }
    }

    public static string? TryGetKey()
    {
        byte[]? salt = null;
        byte[]? cipher = null;
        GetEncryptedPayload(out salt, out cipher);

        if (salt is not { Length: 32 } || cipher is not { Length: > 0 })
            return null;

        byte[] plain = new byte[cipher.Length];
        try
        {
            // Derive per-build keystream from random 32-byte salt + build domain pepper using SHA-256 counter mode
            byte[] domain = "OmniWatch.Tutk.Embedded.v1"u8.ToArray();
            byte[] blockInput = new byte[salt.Length + domain.Length + 4];
            Buffer.BlockCopy(salt, 0, blockInput, 0, salt.Length);
            Buffer.BlockCopy(domain, 0, blockInput, salt.Length, domain.Length);

            int offset = 0;
            int counter = 0;
            while (offset < cipher.Length)
            {
                blockInput[salt.Length + domain.Length] = (byte)(counter & 0xFF);
                blockInput[salt.Length + domain.Length + 1] = (byte)((counter >> 8) & 0xFF);
                blockInput[salt.Length + domain.Length + 2] = (byte)((counter >> 16) & 0xFF);
                blockInput[salt.Length + domain.Length + 3] = (byte)((counter >> 24) & 0xFF);

                byte[] keystream = SHA256.HashData(blockInput);
                int take = Math.Min(keystream.Length, cipher.Length - offset);
                for (int i = 0; i < take; i++)
                    plain[offset + i] = (byte)(cipher[offset + i] ^ keystream[i]);

                Array.Clear(keystream);
                offset += take;
                counter++;
            }

            Array.Clear(blockInput);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            Array.Clear(plain);
        }
    }
}
