using System.Buffers.Binary;
using System.IO.Compression;

namespace OmniWatch.AI.Services;

/// <summary>
/// Zero-dependency pure C# PNG thumbnail writer (RGB24) that scales BGRA frames down
/// for compact event thumbnails readable natively by Avalonia Bitmap.
/// </summary>
public static class PngThumbnailWriter
{
    public static void SaveScaledPng(byte[] bgra, int srcWidth, int srcHeight, string outputPath, int maxWidth = 360)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || bgra.Length < srcWidth * srcHeight * 4)
            return;

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        int dstWidth = Math.Min(srcWidth, maxWidth);
        int dstHeight = Math.Max(1, (int)Math.Round(srcHeight * (dstWidth / (double)srcWidth)));

        // Build raw PNG scanlines (filter byte 0 + RGB triplets)
        int stride = 1 + dstWidth * 3;
        byte[] raw = new byte[stride * dstHeight];

        for (int y = 0; y < dstHeight; y++)
        {
            int sy = Math.Min(srcHeight - 1, (int)((y + 0.5) * srcHeight / dstHeight));
            int srcRow = sy * srcWidth * 4;
            int dstRow = y * stride;
            raw[dstRow] = 0; // Filter type 0 (None)

            for (int x = 0; x < dstWidth; x++)
            {
                int sx = Math.Min(srcWidth - 1, (int)((x + 0.5) * srcWidth / dstWidth));
                int sp = srcRow + sx * 4;
                int dp = dstRow + 1 + x * 3;
                raw[dp] = bgra[sp + 2];     // R
                raw[dp + 1] = bgra[sp + 1]; // G
                raw[dp + 2] = bgra[sp];     // B
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            compressed = ms.ToArray();
        }

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        // PNG signature
        fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        // IHDR
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), dstWidth);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), dstHeight);
        ihdr[8] = 8; // Bit depth
        ihdr[9] = 2; // Color type: Truecolor (RGB)
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(fs, "IHDR"u8, ihdr);

        // IDAT
        WriteChunk(fs, "IDAT"u8, compressed);

        // IEND
        WriteChunk(fs, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        stream.Write(lenBuf);
        stream.Write(type);
        if (!data.IsEmpty)
            stream.Write(data);

        uint crc = ComputeCrc32(type, data);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        stream.Write(crcBuf);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint c = 0xffffffffu;
        foreach (byte b in type)
            c = CrcTable[(c ^ b) & 0xff] ^ (c >> 8);
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xffffffffu;
    }
}
