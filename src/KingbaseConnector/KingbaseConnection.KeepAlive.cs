using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseConnection
{
    KingbaseCommand? _idleProbe;
    CancellationTokenSource? _idleProbeCts;
    Task? _idleProbeLoop;

    // ponytail: one timer per held connection runs only between caller operations and skips transactions;
    // an idle probe is bounded by Command Timeout. Add tuning keywords if callers need separate cadence.
    void StartIdleKeepAlive(int seconds)
    {
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            if (_idleProbeCts is not null) { cts.Dispose(); return; }
            _idleProbeCts = cts;
            _idleProbeLoop = Task.Run(() => IdleKeepAliveLoopAsync(seconds, cts.Token));
        }
    }

    async Task IdleKeepAliveLoopAsync(int seconds, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
                await ProbeIdleAsync(token).ConfigureAwait(false);
                lock (_sync) if (_state != ConnectionState.Open) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    async Task ProbeIdleAsync(CancellationToken token)
    {
        bool mySql;
        lock (_sync) mySql = _settings.WireProtocol == KingbaseWireProtocol.MySql;
        if (mySql) { await ProbeMySqlIdleAsync(token).ConfigureAwait(false); return; }
        using var probeCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var marker = new KingbaseCommand();
        PgPhysicalSession session;
        long generation;
        lock (_sync)
        {
            if (_state != ConnectionState.Open || _command is not null || _reader is not null || _reloading || _closing is not null ||
                _transaction is not null || _systemEnlistment is not null || _systemTransaction is not null ||
                _session is not { IsUsable: true } physical || physical.Queries.TransactionStatus != PgTransactionStatus.Idle) return;
            try { (session, generation) = BeginExecution(marker, probeCancel); }
            catch (InvalidOperationException) { return; }
            _idleProbe = marker;
        }
        try
        {
            var seconds = _settings.CommandTimeout > 0 ? _settings.CommandTimeout : 30;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(probeCancel.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(seconds, 86_400)));
            await PgSessionPool.Validate(session, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
        {
            try { session.Dispose(); } catch { }
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_idleProbe, marker)) _idleProbe = null;
                EndExecution(marker, session, generation);
                Monitor.PulseAll(_sync);
            }
            try { RetireIfBroken(session); } catch { }
        }
    }

    async Task ProbeMySqlIdleAsync(CancellationToken token)
    {
        using var probeCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var marker = new KingbaseCommand();
        PgMySqlSession session;
        long generation;
        lock (_sync)
        {
            if (_state != ConnectionState.Open || _command is not null || _reader is not null || _reloading || _closing is not null ||
                _transaction is not null || _systemEnlistment is not null || _systemTransaction is not null ||
                _mySqlSession is not { IsUsable: true } mysql) return;
            try { (session, generation) = BeginMySqlExecution(marker, probeCancel, null, KingbaseTransactionOperation.None); }
            catch (InvalidOperationException) { return; }
            _idleProbe = marker;
        }
        var aborted = false;
        try
        {
            var seconds = _settings.CommandTimeout > 0 ? _settings.CommandTimeout : 30;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(probeCancel.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(seconds, 86_400)));
            var results = await session.QueryManyAsync("SELECT 1", deadline.Token).ConfigureAwait(false);
            if (results.Count != 1 || results[0].Columns.Count != 1 || results[0].RawRows.Count == 0 ||
                results[0].RawRows[0].Length != 1 || results[0].RawRows[0][0] is not { Length: 1 } value || value[0] != (byte)'1')
                throw new IOException("Invalid idle MySQL session validation.");
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
        {
            aborted = true;
            AbortMySqlExecution(marker, session, generation);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_idleProbe, marker)) _idleProbe = null;
                if (!aborted) EndMySqlExecution(marker, session, generation);
                Monitor.PulseAll(_sync);
            }
        }
    }

    // Called under _sync; a caller command waits for an in-flight idle probe instead of failing as busy.
    void WaitForIdleProbe()
    {
        while (_idleProbe is not null && ReferenceEquals(_command, _idleProbe)) Monitor.Wait(_sync);
    }
}
