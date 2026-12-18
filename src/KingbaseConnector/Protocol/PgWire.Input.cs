namespace KingbaseConnector.Protocol;

internal sealed partial class PgWire
{
    internal async Task WriteInputAsync(byte[] header, FileStream body, CancellationToken token, IReadOnlyList<short>? resultFormats = null)
    {
        token.ThrowIfCancellationRequested();
        var formatCount = resultFormats?.Count ?? 0;
        if (formatCount > short.MaxValue) throw new ArgumentException("Invalid streaming PG Bind result formats.");
        var trailer = new byte[2 + 2 * formatCount];
        trailer[0] = (byte)(formatCount >> 8); trailer[1] = (byte)formatCount;
        if (resultFormats is not null)
            for (var i = 0; i < formatCount; i++)
            {
                trailer[2 + 2 * i] = (byte)(resultFormats[i] >> 8);
                trailer[3 + 2 * i] = (byte)resultFormats[i];
            }
        if (header.Length < 11 || header[0] != (byte)'B' || PgBinary.ReadInt32(header, 1) != header.Length - 1L + body.Length + trailer.Length ||
            PgBinary.ReadInt32(header, 1) > _maxMessageLength) throw new ArgumentException("Invalid streaming PG Bind frame.");
        var buffer = new byte[32 * 1024]; EnterOperation();
        try
        {
            body.Position = 0; Interlocked.Increment(ref _writeAttempts);
            await _stream.WriteAsync(header, 0, header.Length, token).ConfigureAwait(false);
            var remaining = body.Length;
            while (remaining != 0)
            {
                token.ThrowIfCancellationRequested();
                var count = await body.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining), token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("Streaming PG Bind body ended early.");
                await _stream.WriteAsync(buffer, 0, count, token).ConfigureAwait(false); remaining -= count;
            }
            await _stream.WriteAsync(trailer, 0, trailer.Length, token).ConfigureAwait(false);
        }
        catch { RetireAfterFailure(); throw; }
        finally { Array.Clear(buffer, 0, buffer.Length); Volatile.Write(ref _busy, 0); }
    }
}
