namespace KingbaseConnector.Protocol;

internal sealed class PgBinaryCopyRows
{
    static readonly byte[] Header = [75,66,67,79,80,89,10,255,13,10,0,0,0,0,0,0,0,0,0];
    readonly KingbaseCopyStream _copy;
    readonly string[]? _codecs;
    readonly PgTypeCatalog? _catalog;
    readonly uint[]? _oids;
    internal int ColumnCount => _codecs?.Length ?? _oids!.Length;
    internal bool EndOfCopy => _ended;
    int _busy;
    bool _disposed, _trailer, _ended;
    bool _rowOpen, _fieldOpen;
    int _rowFieldCount, _rowFieldIndex, _rowBudget;
    KingbaseBinaryField? _currentField;
    ulong _rows;
    internal ulong? RowsCopied => _copy.RowsCopied;
    internal PgBinaryCopyRows(KingbaseCopyStream copy, string[] codecs)
    {
        _copy = copy; _codecs = codecs;
        copy.CompletionValidator = count =>
        {
            // COPY WHERE and row-suppressing triggers can acknowledge fewer imported rows.
            if (copy.IsImport ? count > _rows : count != _rows || !_trailer) throw Invalid();
        };
    }
    internal PgBinaryCopyRows(KingbaseCopyStream copy, PgTypeCatalog catalog, uint[] oids)
    {
        _copy = copy; _catalog = catalog; _oids = oids;
        copy.CompletionValidator = count =>
        {
            if (copy.IsImport ? count > _rows : count != _rows || !_trailer) throw Invalid();
        };
    }
    internal async Task StartAsync(CancellationToken token)
    {
        try
        {
            if (_copy.ColumnCount != ColumnCount) throw new ArgumentException("Binary COPY column types must match the server column count.");
            if (_copy.IsImport) { await _copy.WriteAsync(Header, 0, Header.Length, token).ConfigureAwait(false); return; }
            var header = new byte[19]; await ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!header.Take(11).SequenceEqual(Header.Take(11)) || (PgBinary.ReadInt32(header, 11) & unchecked((int)0xffff0000)) != 0) throw Invalid();
            var extra = PgBinary.ReadInt32(header, 15);
            if (extra < 0 || extra > 65536) throw Invalid();
            var discard = new byte[Math.Min(extra, 8192)];
            while (extra > 0) { var size = Math.Min(extra, discard.Length); await ReadExactlyAsync(discard, token, size).ConfigureAwait(false); extra -= size; }
        }
        catch { await CleanupAsync().ConfigureAwait(false); throw; }
    }
    internal async Task WriteRowAsync(object?[] values, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter();
        var payloads = new byte[]?[ColumnCount];
        var dispatch = false;
        try
        {
            if (values is null) throw new ArgumentNullException(nameof(values));
            if (values.Length != ColumnCount) throw new ArgumentException("Binary COPY row has the wrong column count.", nameof(values));
            if (_rowOpen || _fieldOpen) throw new InvalidOperationException("A binary COPY row is already open.");
            if (_rows == ulong.MaxValue) throw Invalid();
            var budget = PgBinaryCopyCodec.MaxRowBytes;
            for (var i = 0; i < values.Length; i++)
            {
                payloads[i] = _catalog is null ? PgBinaryCopyCodec.Encode(_codecs![i], values[i], budget)
                    : PgBinaryCopyTypeCodec.Encode(_catalog, _oids![i], values[i], budget);
                budget -= payloads[i]?.Length ?? 0;
            }
            // No outgoing row bytes precede complete validation and owned value snapshots.
            token.ThrowIfCancellationRequested(); dispatch = true;
            await _copy.WriteAsync(new byte[] { (byte)(ColumnCount >> 8), (byte)ColumnCount }, 0, 2, token).ConfigureAwait(false);
            var length = new byte[4];
            foreach (var bytes in payloads)
            {
                PgBinary.WriteInt32(length, 0, bytes?.Length ?? -1); await _copy.WriteAsync(length, 0, 4, token).ConfigureAwait(false);
                if (bytes is not null && bytes.Length != 0) await _copy.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
            }
            _rows++;
        }
        catch { if (dispatch) { _copy.Abort(); await CleanupAsync().ConfigureAwait(false); } throw; }
        finally { foreach (var bytes in payloads) if (bytes is not null) Array.Clear(bytes, 0, bytes.Length); Volatile.Write(ref _busy, 0); }
    }
    internal async Task<object[]?> ReadRowAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter();
        object[]? values = null; var published = false;
        try
        {
            if (_ended) return null;
            if (_rowOpen || _fieldOpen) throw new InvalidOperationException("A field-level binary COPY row is in progress.");
            var count = new byte[2]; await ReadExactlyAsync(count, token).ConfigureAwait(false);
            if (count[0] == 255 && count[1] == 255)
            {
                _trailer = true;
                if (await _copy.ReadAsync(new byte[1], 0, 1, token).ConfigureAwait(false) != 0) throw Invalid();
                _ended = true; return null;
            }
            if (((count[0] << 8) | count[1]) != ColumnCount || _rows == ulong.MaxValue) throw Invalid();
            values = new object[ColumnCount]; var length = new byte[4]; var budget = PgBinaryCopyCodec.MaxRowBytes;
            for (var i = 0; i < values.Length; i++)
            {
                await ReadExactlyAsync(length, token).ConfigureAwait(false); var size = PgBinary.ReadInt32(length, 0);
                if (size == -1) { values[i] = DBNull.Value; continue; }
                if (size < 0 || size > budget) throw Invalid(); budget -= size;
                var bytes = new byte[size];
                try
                {
                    await ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                    values[i] = _catalog is null ? PgBinaryCopyCodec.Decode(_codecs![i], bytes)
                        : PgBinaryCopyTypeCodec.Decode(_catalog, _oids![i], bytes);
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
            _rows++; published = true; return values;
        }
        catch { if (RowsCopied.HasValue) _ended = true; await CleanupAsync().ConfigureAwait(false); throw; }
        finally
        {
            if (!published && values is not null) foreach (var value in values) if (value is byte[] bytes) Array.Clear(bytes, 0, bytes.Length);
            Volatile.Write(ref _busy, 0);
        }
    }
    internal async Task BeginRowAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter();
        var dispatch = false;
        try
        {
            if (_ended) throw new InvalidOperationException("The binary COPY export has ended.");
            if (_rowOpen) throw new InvalidOperationException("A binary COPY row is already open.");
            if (_rows == ulong.MaxValue) throw Invalid();
            token.ThrowIfCancellationRequested(); dispatch = true;
            await _copy.WriteAsync(new byte[] { (byte)(ColumnCount >> 8), (byte)ColumnCount }, 0, 2, token).ConfigureAwait(false);
            _rowOpen = true; _rowFieldCount = ColumnCount; _rowFieldIndex = 0; _rowBudget = PgBinaryCopyCodec.MaxRowBytes;
        }
        catch { if (dispatch) { _copy.Abort(); await CleanupAsync().ConfigureAwait(false); } throw; }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task WriteFieldAsync(object? value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter();
        byte[]? bytes = null; FileStream? temp = null; var dispatch = false;
        try
        {
            if (!_rowOpen || _rowFieldIndex >= _rowFieldCount)
                throw new InvalidOperationException("No binary COPY row field is open.");
            if (value is null or DBNull)
            {
                token.ThrowIfCancellationRequested(); dispatch = true;
                var nullLength = new byte[4]; PgBinary.WriteInt32(nullLength, 0, -1);
                await _copy.WriteAsync(nullLength, 0, 4, token).ConfigureAwait(false);
                _rowFieldIndex++; return;
            }
            if (_catalog is null)
            {
                bytes = PgBinaryCopyCodec.Encode(_codecs![_rowFieldIndex], value, _rowBudget);
                token.ThrowIfCancellationRequested(); dispatch = true;
                var length = new byte[4]; PgBinary.WriteInt32(length, 0, bytes?.Length ?? -1);
                await _copy.WriteAsync(length, 0, 4, token).ConfigureAwait(false);
                if (bytes is not null && bytes.Length != 0) await _copy.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                _rowBudget -= bytes?.Length ?? 0; _rowFieldIndex++; return;
            }
            temp = PgBinaryCopyTypeCodec.CreateTemporaryFile();
            var encoded = await PgBinaryCopyTypeCodec.WriteFieldAsync(temp, _catalog, _oids![_rowFieldIndex], value, _rowBudget, token).ConfigureAwait(false);
            if (encoded > _rowBudget || encoded > int.MaxValue) throw new ArgumentException("Binary COPY row values exceed 1 MiB.");
            token.ThrowIfCancellationRequested(); dispatch = true;
            var size = new byte[4]; PgBinary.WriteInt32(size, 0, (int)encoded);
            await _copy.WriteAsync(size, 0, 4, token).ConfigureAwait(false);
            temp.Position = 0;
            var buffer = new byte[32 * 1024];
            try
            {
                int read;
                while ((read = await temp.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                    await _copy.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
            }
            finally { Array.Clear(buffer, 0, buffer.Length); }
            _rowBudget -= (int)encoded; _rowFieldIndex++;
        }
        catch { if (dispatch) { _copy.Abort(); await CleanupAsync().ConfigureAwait(false); } throw; }
        finally { if (bytes is not null) Array.Clear(bytes, 0, bytes.Length); temp?.Dispose(); Volatile.Write(ref _busy, 0); }
    }
    internal async Task WriteFieldStreamAsync(Stream source, long length, CancellationToken token)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        token.ThrowIfCancellationRequested(); Enter();
        var dispatch = false;
        try
        {
            if (!_rowOpen || _rowFieldIndex >= _rowFieldCount)
                throw new InvalidOperationException("No binary COPY row field is open.");
            if (length < 0 || length > _rowBudget || length > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(length));
            token.ThrowIfCancellationRequested(); dispatch = true;
            var size = new byte[4]; PgBinary.WriteInt32(size, 0, (int)length);
            await _copy.WriteAsync(size, 0, 4, token).ConfigureAwait(false);
            var buffer = new byte[32 * 1024]; var remaining = length;
            try
            {
                while (remaining != 0)
                {
                    token.ThrowIfCancellationRequested();
                    var read = await source.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining), token).ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("The streaming binary COPY field ended before its declared length.");
                    await _copy.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                    remaining -= read;
                }
            }
            finally { Array.Clear(buffer, 0, buffer.Length); }
            _rowBudget -= (int)length; _rowFieldIndex++;
        }
        catch { if (dispatch) { _copy.Abort(); await CleanupAsync().ConfigureAwait(false); } throw; }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task EndRowAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter();
        try
        {
            if (!_rowOpen || _rowFieldIndex != _rowFieldCount)
                throw new InvalidOperationException("The binary COPY row is incomplete.");
            _rowOpen = false; _rows++;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task<KingbaseBinaryField?> ReadFieldAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter();
        try
        {
            if (_ended) return null;
            if (_fieldOpen) throw new InvalidOperationException("The current binary COPY field is not fully consumed.");
            if (_rowOpen && _rowFieldIndex == _rowFieldCount) { _rowOpen = false; _rows++; }
            if (!_rowOpen)
            {
                var count = new byte[2]; await ReadExactlyAsync(count, token).ConfigureAwait(false);
                if (count[0] == 255 && count[1] == 255)
                {
                    _trailer = true;
                    if (await _copy.ReadAsync(new byte[1], 0, 1, token).ConfigureAwait(false) != 0) throw Invalid();
                    _ended = true; return null;
                }
                if (((count[0] << 8) | count[1]) != ColumnCount || _rows == ulong.MaxValue) throw Invalid();
                _rowOpen = true; _rowFieldCount = ColumnCount; _rowFieldIndex = 0;
            }
            var length = new byte[4]; await ReadExactlyAsync(length, token).ConfigureAwait(false);
            var size = PgBinary.ReadInt32(length, 0);
            if (size == -1) { _rowFieldIndex++; return null; }
            if (size < 0 || size > PgBinaryCopyCodec.MaxRowBytes) throw Invalid();
            var field = new KingbaseBinaryField(this, size);
            if (size == 0) { _rowFieldIndex++; return field; }
            _fieldOpen = true; _currentField = field;
            return field;
        }
        catch { if (RowsCopied.HasValue) _ended = true; await CleanupAsync().ConfigureAwait(false); throw; }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task<int> ReadFieldChunkAsync(KingbaseBinaryField field, byte[] buffer, int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (buffer is null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count));
        Enter();
        try
        {
            if (!ReferenceEquals(field, _currentField))
            {
                if (field._remaining == 0) return 0;
                throw new InvalidOperationException("The binary COPY field is no longer active.");
            }
            if (count == 0) return 0;
            var received = await _copy.ReadAsync(buffer, offset, Math.Min(count, field._remaining), token).ConfigureAwait(false);
            if (received == 0) throw Invalid();
            field._remaining -= received;
            if (field._remaining == 0) { _fieldOpen = false; _currentField = null; _rowFieldIndex++; }
            return received;
        }
        catch { if (RowsCopied.HasValue) _ended = true; await CleanupAsync().ConfigureAwait(false); throw; }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task<ulong> CompleteAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); _copy.RejectCallbackReentry();
        if (RowsCopied is { } count) return count;
        Enter();
        try
        {
            if (_rowOpen || _fieldOpen) throw new InvalidOperationException("A binary COPY row is still open.");
            await _copy.WriteAsync(new byte[] { 255,255 }, 0, 2, token).ConfigureAwait(false);
            return await _copy.CompleteAsync(token).ConfigureAwait(false);
        }
        catch { await CleanupAsync().ConfigureAwait(false); throw; }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task CancelAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Enter(lifetime: false);
        try { await _copy.CancelAsync(token).ConfigureAwait(false); }
        finally { Volatile.Write(ref _busy, 0); }
    }
    internal async Task DisposeAsync()
    {
        _copy.RejectCallbackReentry(); if (_disposed) return; Enter(lifetime: false);
        try { await _copy.DisposeAsync().ConfigureAwait(false); }
        finally { if (_copy.HasFinished) _disposed = true; Volatile.Write(ref _busy, 0); }
    }
    void Enter(bool lifetime = true)
    {
        _copy.RejectCallbackReentry();
        if (_disposed) throw new ObjectDisposedException("BinaryCopy");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new InvalidOperationException("A binary COPY operation is already active.");
        try { if (lifetime) _copy.CheckBufferedAccess(); }
        catch { Volatile.Write(ref _busy, 0); throw; }
    }
    async Task ReadExactlyAsync(byte[] bytes, CancellationToken token, int? count = null)
    {
        var offset = 0; var end = count ?? bytes.Length;
        while (offset < end) { var read = await _copy.ReadAsync(bytes, offset, end - offset, token).ConfigureAwait(false); if (read == 0) throw Invalid(); offset += read; }
    }
    async Task CleanupAsync() { try { await _copy.DisposeAsync().ConfigureAwait(false); } catch { } }
    static IOException Invalid() => new("Invalid binary COPY header, row or completion.");
}
