using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>E182: maps native MySQL procedure output parameters after streaming the CALL result.</summary>
internal sealed class KingbaseMySqlProcedureStream : IPgMySqlResultStream
{
    readonly IPgMySqlResultStream _call;
    readonly Func<CancellationToken, Task> _completeOutputs;
    bool _outputsCompleted;
    bool _disposed;

    internal KingbaseMySqlProcedureStream(IPgMySqlResultStream call, Func<CancellationToken, Task> completeOutputs)
    {
        _call = call;
        _completeOutputs = completeOutputs;
    }

    public PgTextResult CurrentResult => _call.CurrentResult;
    public int RecordsAffected => _call.RecordsAffected;
    public bool IsDisposed => _disposed || _call.IsDisposed;
    public int CurrentOrdinal => _call.CurrentOrdinal;

    public Task<bool> TryReadRowAsync(CancellationToken token) => _call.TryReadRowAsync(token);
    public Task<int> SelectColumnAsync(int ordinal, CancellationToken token) => _call.SelectColumnAsync(ordinal, token);
    public Task<string?> GetScalarTextAsync(int ordinal, CancellationToken token) => _call.GetScalarTextAsync(ordinal, token);
    public Task<bool> IsNullAsync(int ordinal, CancellationToken token) => _call.IsNullAsync(ordinal, token);
    public Task<byte[]?> MaterializeCurrentFieldAsync(int ordinal, CancellationToken token) => _call.MaterializeCurrentFieldAsync(ordinal, token);
    public Task EnsureFieldAsync(int ordinal, bool bytes, CancellationToken token) => _call.EnsureFieldAsync(ordinal, bytes, token);
    public Task<long> CopyBytesAsync(int ordinal, long position, byte[]? buffer, int offset, int count, CancellationToken token) =>
        _call.CopyBytesAsync(ordinal, position, buffer, offset, count, token);
    public Task<long> CopyCharsAsync(int ordinal, long position, char[]? buffer, int offset, int count, CancellationToken token) =>
        _call.CopyCharsAsync(ordinal, position, buffer, offset, count, token);
    public Task<int> ReadCurrentFieldAsync(int ordinal, byte[] buffer, int offset, int count, CancellationToken token) =>
        _call.ReadCurrentFieldAsync(ordinal, buffer, offset, count, token);
    public Task<int> ReadCurrentFieldCharsAsync(int ordinal, char[] buffer, int offset, int count, CancellationToken token) =>
        _call.ReadCurrentFieldCharsAsync(ordinal, buffer, offset, count, token);

    public async Task<bool> NextResultAsync(CancellationToken token)
    {
        if (_disposed) throw new InvalidOperationException("The MySQL procedure stream is closed.");
        if (await _call.NextResultAsync(token).ConfigureAwait(false)) return true;
        await CompleteOutputsAsync(token).ConfigureAwait(false);
        return false;
    }

    public async Task DrainAsync(CancellationToken token)
    {
        if (_disposed) return;
        await _call.DrainAsync(token).ConfigureAwait(false);
        await CompleteOutputsAsync(token).ConfigureAwait(false);
    }

    async Task CompleteOutputsAsync(CancellationToken token)
    {
        if (_outputsCompleted) return;
        _outputsCompleted = true;
        await _completeOutputs(token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _call.Dispose();
    }
}
