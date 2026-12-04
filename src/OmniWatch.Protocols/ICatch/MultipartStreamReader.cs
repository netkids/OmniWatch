using System.Text;

namespace OmniWatch.Protocols.ICatch;

/// <summary>
/// Streaming multipart reader for HTTP responses delimited by a boundary token.
/// Handles arbitrary TCP chunk splits and emits complete individual parts without excessive allocations.
/// </summary>
public sealed class MultipartStreamReader
{
    private const int MaxBufferBytes = 16 * 1024 * 1024; // 16 MiB safety cap per part
    private readonly Stream _stream;
    private readonly byte[] _boundaryMarker;
    private readonly byte[] _readScratch = new byte[64 * 1024];
    private byte[] _buffer = new byte[256 * 1024];
    private int _bufferedCount;
    private bool _syncedFirstBoundary;

    public MultipartStreamReader(Stream stream, string boundary)
    {
        _stream = stream;
        var clean = boundary.Trim().Trim('"');
        // Match the boundary token directly; handles both "--boundary" and "boundary" forms reliably.
        _boundaryMarker = Encoding.ASCII.GetBytes(clean);
    }

    public async Task ReadPartsAsync(Action<ReadOnlyMemory<byte>> onPart, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Try to extract all complete parts currently in buffer
            while (TryExtractNextPart(out var part))
            {
                if (part.Length > 0)
                    onPart(part);
            }

            var bytesRead = await _stream.ReadAsync(_readScratch.AsMemory(), ct).ConfigureAwait(false);
            if (bytesRead <= 0)
                break;

            AppendToBuffer(_readScratch.AsSpan(0, bytesRead));
        }
    }

    private bool TryExtractNextPart(out ReadOnlyMemory<byte> part)
    {
        part = default;
        var span = _buffer.AsSpan(0, _bufferedCount);

        if (!_syncedFirstBoundary)
        {
            var firstIdx = span.IndexOf(_boundaryMarker);
            if (firstIdx < 0)
            {
                // Keep trailing tail in case boundary spans reads
                if (_bufferedCount > _boundaryMarker.Length)
                {
                    var keep = _boundaryMarker.Length;
                    Buffer.BlockCopy(_buffer, _bufferedCount - keep, _buffer, 0, keep);
                    _bufferedCount = keep;
                }
                return false;
            }

            var afterBoundary = AdvancePastBoundaryLine(span, firstIdx + _boundaryMarker.Length);
            if (afterBoundary < 0)
                return false;

            ConsumePrefix(afterBoundary);
            _syncedFirstBoundary = true;
            span = _buffer.AsSpan(0, _bufferedCount);
        }

        var nextIdx = span.IndexOf(_boundaryMarker);
        if (nextIdx < 0)
            return false;

        // Trim preceding "--" and "\r\n" right before the next boundary if present
        var partEnd = nextIdx;
        if (partEnd >= 2 && span[partEnd - 2] == (byte)'-' && span[partEnd - 1] == (byte)'-')
            partEnd -= 2;
        if (partEnd >= 2 && span[partEnd - 2] == 0x0D && span[partEnd - 1] == 0x0A)
            partEnd -= 2;

        var afterNext = AdvancePastBoundaryLine(span, nextIdx + _boundaryMarker.Length);
        if (afterNext < 0)
            return false;

        if (partEnd > 0)
        {
            var copy = new byte[partEnd];
            Buffer.BlockCopy(_buffer, 0, copy, 0, partEnd);
            part = copy;
        }

        ConsumePrefix(afterNext);
        return true;
    }

    private static int AdvancePastBoundaryLine(ReadOnlySpan<byte> span, int pos)
    {
        // Wait until we see '\n' ending the boundary line (e.g. "\r\n" or "--\r\n")
        for (var i = pos; i < span.Length; i++)
        {
            if (span[i] == 0x0A)
                return i + 1;
            if (i - pos > 8)
                return pos;
        }
        return -1;
    }

    private void AppendToBuffer(ReadOnlySpan<byte> data)
    {
        var needed = _bufferedCount + data.Length;
        if (needed > MaxBufferBytes)
        {
            // Drop stale data to prevent unbounded memory growth if boundary was lost
            _bufferedCount = 0;
            _syncedFirstBoundary = false;
            needed = data.Length;
        }

        if (needed > _buffer.Length)
        {
            var newSize = _buffer.Length;
            while (newSize < needed)
                newSize *= 2;
            Array.Resize(ref _buffer, Math.Min(newSize, MaxBufferBytes));
        }

        data.CopyTo(_buffer.AsSpan(_bufferedCount));
        _bufferedCount += data.Length;
    }

    private void ConsumePrefix(int count)
    {
        var remaining = _bufferedCount - count;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_buffer, count, _buffer, 0, remaining);
        }
        _bufferedCount = Math.Max(0, remaining);
    }
}
