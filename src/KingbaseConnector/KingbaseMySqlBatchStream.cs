using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>E181: starts each native MySQL batch command only after the prior one is consumed or drained.</summary>
internal sealed class KingbaseMySqlBatchStream : IPgMySqlResultStream
{
    readonly PgMySqlSession _session;
    readonly IReadOnlyList<string> _sqls;
    readonly Action<int, int> _completed;
    readonly Action<int> _failed;
    readonly Action _finished;
    IPgMySqlResultStream? _current;
    int _index;
    int _recordsAffected = -1;
    bool _finishedResult;
    bool _finishedCalled;
    bool _disposed;

    KingbaseMySqlBatchStream(PgMySqlSession session, IReadOnlyList<string> sqls,
        Action<int, int> completed, Action<int> failed, Action finished)
    {
        _session = session;
        _sqls = sqls;
        _completed = completed;
        _failed = failed;
        _finished = finished;
    }

    internal static async Task<KingbaseMySqlBatchStream> StartAsync(PgMySqlSession session, IReadOnlyList<string> sqls,
        Action<int, int> completed, Action<int> failed, Action finished, CancellationToken token)
    {
        if (sqls.Count == 0) throw new InvalidOperationException("The MySQL batch has no commands.");
        var stream = new KingbaseMySqlBatchStream(session, sqls, completed, failed, finished);
        try { stream._current = await session.OpenTextStreamAsync(sqls[0], token).ConfigureAwait(false); }
        catch { stream._failed(0); throw; }
        return stream;
    }

    IPgMySqlResultStream Current => _current ?? throw new InvalidOperationException("The MySQL batch stream is not positioned on a result.");

    public PgTextResult CurrentResult => Current.CurrentResult;
    public int RecordsAffected => _current is not null ? Combine(_recordsAffected, _current.RecordsAffected) : _recordsAffected;
    public bool IsDisposed => _disposed;
    public int CurrentOrdinal => _current?.CurrentOrdinal ?? -1;

    public Task<bool> TryReadRowAsync(CancellationToken token) => Guard(Current.TryReadRowAsync, token);
    public Task<int> SelectColumnAsync(int ordinal, CancellationToken token) => Guard(t => Current.SelectColumnAsync(ordinal, t), token);
    public Task<string?> GetScalarTextAsync(int ordinal, CancellationToken token) => Guard(t => Current.GetScalarTextAsync(ordinal, t), token);
    public Task<bool> IsNullAsync(int ordinal, CancellationToken token) => Guard(t => Current.IsNullAsync(ordinal, t), token);
    public Task<byte[]?> MaterializeCurrentFieldAsync(int ordinal, CancellationToken token) => Guard(t => Current.MaterializeCurrentFieldAsync(ordinal, t), token);
    public Task EnsureFieldAsync(int ordinal, bool bytes, CancellationToken token) => Guard(t => Current.EnsureFieldAsync(ordinal, bytes, t), token);
    public Task<long> CopyBytesAsync(int ordinal, long position, byte[]? buffer, int offset, int count, CancellationToken token) =>
        Guard(t => Current.CopyBytesAsync(ordinal, position, buffer, offset, count, t), token);
    public Task<long> CopyCharsAsync(int ordinal, long position, char[]? buffer, int offset, int count, CancellationToken token) =>
        Guard(t => Current.CopyCharsAsync(ordinal, position, buffer, offset, count, t), token);
    public Task<int> ReadCurrentFieldAsync(int ordinal, byte[] buffer, int offset, int count, CancellationToken token) =>
        Guard(t => Current.ReadCurrentFieldAsync(ordinal, buffer, offset, count, t), token);
    public Task<int> ReadCurrentFieldCharsAsync(int ordinal, char[] buffer, int offset, int count, CancellationToken token) =>
        Guard(t => Current.ReadCurrentFieldCharsAsync(ordinal, buffer, offset, count, t), token);

    public async Task<bool> NextResultAsync(CancellationToken token)
    {
        if (_disposed) throw new InvalidOperationException("The MySQL batch stream is closed.");
        if (_finishedResult) return false;
        if (!await Guard(t => Current.NextResultAsync(t), token).ConfigureAwait(false))
            return await FinishCurrentAsync(token).ConfigureAwait(false);
        return true;
    }

    public async Task DrainAsync(CancellationToken token)
    {
        if (_disposed || _finishedResult) return;
        while (!_finishedResult)
        {
            if (_current is not null) await Guard(t => Current.DrainAsync(t), token).ConfigureAwait(false);
            if (!await FinishCurrentAsync(token).ConfigureAwait(false)) break;
        }
    }

    async Task<bool> FinishCurrentAsync(CancellationToken token)
    {
        var current = _current;
        if (current is null)
        {
            FinishOnce();
            return false;
        }
        var affected = current.RecordsAffected;
        current.Dispose();
        _current = null;
        _recordsAffected = Combine(_recordsAffected, affected);
        _completed(_index, affected);
        if (_index + 1 >= _sqls.Count)
        {
            _finishedResult = true;
            FinishOnce();
            return false;
        }
        _index++;
        try { _current = await _session.OpenTextStreamAsync(_sqls[_index], token).ConfigureAwait(false); }
        catch (PgMySqlException error)
        {
            _failed(_index);
            throw error.ToPublicException();
        }
        catch { _failed(_index); throw; }
        return true;
    }

    void FinishOnce()
    {
        if (_finishedCalled) return;
        _finishedCalled = true;
        _finished();
    }

    async Task<T> Guard<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        if (_disposed) throw new InvalidOperationException("The MySQL batch stream is closed.");
        try { return await operation(token).ConfigureAwait(false); }
        catch { _failed(_index); throw; }
    }

    async Task Guard(Func<CancellationToken, Task> operation, CancellationToken token)
    {
        if (_disposed) throw new InvalidOperationException("The MySQL batch stream is closed.");
        try { await operation(token).ConfigureAwait(false); }
        catch { _failed(_index); throw; }
    }

    static int Combine(int left, int right)
    {
        if (right < 0) return left;
        var total = (left < 0 ? 0L : left) + right;
        if (total > int.MaxValue) throw new OverflowException("MySQL affected row count exceeds Int32.");
        return (int)total;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _current?.Dispose();
        _current = null;
    }
}
