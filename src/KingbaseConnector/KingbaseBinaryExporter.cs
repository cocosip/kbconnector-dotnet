using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>Reads bounded binary COPY rows. ReadRow returns null only after trailer and server completion are acknowledged.</summary>
public sealed class KingbaseBinaryExporter : IDisposable
#if !NETSTANDARD2_0
    , IAsyncDisposable
#endif
{
    readonly PgBinaryCopyRows _rows;
    internal KingbaseBinaryExporter(PgBinaryCopyRows rows) => _rows = rows;
    public ulong? RowsCopied => _rows.RowsCopied;
    public int ColumnCount => _rows.ColumnCount;
    public bool EndOfCopy => _rows.EndOfCopy;
    public object[]? ReadRow() => ReadRowAsync().GetAwaiter().GetResult();
    public Task<object[]?> ReadRowAsync(CancellationToken cancellationToken = default) => _rows.ReadRowAsync(cancellationToken);
    public KingbaseBinaryField? ReadField() => ReadFieldAsync().GetAwaiter().GetResult();
    public Task<KingbaseBinaryField?> ReadFieldAsync(CancellationToken cancellationToken = default) => _rows.ReadFieldAsync(cancellationToken);
    public void Dispose() => _rows.DisposeAsync().GetAwaiter().GetResult();
#if !NETSTANDARD2_0
    public ValueTask DisposeAsync() => new(_rows.DisposeAsync());
#else
    public Task DisposeAsync() => _rows.DisposeAsync();
#endif
}

/// <summary>Streams one raw binary COPY field; consume it before reading the next field or row.</summary>
public sealed class KingbaseBinaryField : IDisposable
{
    readonly PgBinaryCopyRows _rows;
    internal int _remaining;
    internal KingbaseBinaryField(PgBinaryCopyRows rows, int length) { _rows = rows; _remaining = length; Length = length; }
    public int Length { get; }
    public int Remaining => _remaining;
    public int Read(byte[] buffer, int offset, int count) =>
        _rows.ReadFieldChunkAsync(this, buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken = default) =>
        _rows.ReadFieldChunkAsync(this, buffer, offset, count, cancellationToken);
    public async Task CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        if (destination is null) throw new ArgumentNullException(nameof(destination));
        var buffer = new byte[32 * 1024];
        try
        {
            while (_remaining != 0)
            {
                var read = await ReadAsync(buffer, 0, Math.Min(buffer.Length, _remaining), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The binary COPY field ended early.");
                await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { Array.Clear(buffer, 0, buffer.Length); }
    }
    public void Dispose() { }
}
