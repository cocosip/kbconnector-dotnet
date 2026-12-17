using System.Data;
using System.Diagnostics;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseCommand
{
    async Task<KingbaseDataReader> ExecuteMySqlBatchAsync(CommandBehavior behavior, CancellationToken caller)
    {
        if ((behavior & CommandBehavior.SequentialAccess) != 0)
            return await ExecuteMySqlBatchStreamingAsync(behavior, caller).ConfigureAwait(false);
        KingbaseConnection connection;
        List<KingbaseBatchCommand> commands;
        List<string> sqls;
        int timeout;
        CancellationTokenSource cancel;
        lock (_sync)
        {
            EnsureEditable();
            caller.ThrowIfCancellationRequested();
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.SingleRow |
                CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if ((behavior & (CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo)) != 0)
                throw new NotSupportedException("This CommandBehavior is not implemented for native MySQL batches.");
            var batch = _batch ?? throw new InvalidOperationException("The Kingbase batch is no longer attached.");
            commands = batch.BatchCommands.Snapshot().ToList();
            if (commands.Count == 0) throw new InvalidOperationException("The Kingbase batch has no commands.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase batch has no connection.");
            sqls = new List<string>(commands.Count);
            foreach (var item in commands)
            {
                if (item.CommandType is not (CommandType.Text or CommandType.StoredProcedure))
                    throw new NotSupportedException("Only Text and StoredProcedure batch commands are implemented for native MySQL.");
                if (string.IsNullOrWhiteSpace(item.CommandText)) throw new InvalidOperationException("Kingbase batch command text is empty.");
                if (item.CommandType == CommandType.StoredProcedure)
                {
                    BuildMySqlProcedurePlan(item.CommandText, item.Parameters, out var call, out _, out var outputQuery, out _);
                    if (outputQuery is not null)
                        throw new NotSupportedException("MySQL stored procedure output parameters are not implemented inside a batch.");
                    sqls.Add(call);
                }
                else sqls.Add(PgMySqlParameterBinder.Bind(item.CommandText, item.Parameters));
            }
            batch.FailedCommandIndex = null;
            foreach (var item in commands) { item.ExecutionStatus = KingbaseBatchCommandStatus.NotExecuted; item.Affected = -1; }
            timeout = _timeout ?? connection.DefaultCommandTimeout;
            cancel = new CancellationTokenSource();
            _cancel = cancel;
            _executing = true;
        }
        PgMySqlSession? session = null;
        long generation = 0;
        using var deadline = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, cancel.Token, deadline.Token);
        var timer = timeout == 0 ? Task.CompletedTask : WatchDeadline((long)timeout * 1000, Stopwatch.StartNew(), deadline, stop.Token);
        try
        {
            (session, generation) = connection.BeginMySqlExecution(this, cancel, _transaction, _transactionOperation);
            var rawResults = new List<PgMySqlResult>();
            for (var index = 0; index < commands.Count; index++)
            {
                try
                {
                    var results = await session.QueryManyAsync(sqls[index], linked.Token).ConfigureAwait(false);
                    var adapted = PgMySqlResultAdapter.Adapt(results, CommandBehavior.Default);
                    var affected = -1;
                    foreach (var result in adapted)
                        if (KingbaseDataReader.AffectedCount(result.CommandTag) is { } count)
                            affected = affected < 0 ? count : checked(affected + count);
                    commands[index].Affected = affected;
                    commands[index].ExecutionStatus = KingbaseBatchCommandStatus.Succeeded;
                    rawResults.AddRange(results);
                }
                catch
                {
                    commands[index].ExecutionStatus = KingbaseBatchCommandStatus.Failed;
                    _batch!.FailedCommandIndex = index;
                    throw;
                }
            }
            var all = PgMySqlResultAdapter.Adapt(rawResults, behavior);
            connection.CompleteMySqlTransaction(this, session, generation, _transactionOperation);
            return new KingbaseDataReader(all, PgTypeCatalog.MySqlText(), behavior,
                _ => { if ((behavior & CommandBehavior.CloseConnection) != 0) connection.Close(); });
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new TimeoutException("The native MySQL batch timed out.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new OperationCanceledException("The native MySQL batch was cancelled.", caller);
        }
        catch (IOException)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (PgMySqlException error) { throw error.ToPublicException(); }
        finally
        {
            stop.Cancel();
            try { await timer.ConfigureAwait(false); } catch { }
            if (session is not null) connection.EndMySqlExecution(this, session, generation);
            lock (_sync) if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; }
            cancel.Dispose();
        }
    }

    async Task<KingbaseDataReader> ExecuteMySqlBatchStreamingAsync(CommandBehavior behavior, CancellationToken caller)
    {
        KingbaseConnection connection;
        KingbaseBatch batch;
        List<KingbaseBatchCommand> commands;
        List<string> sqls;
        int timeout;
        CancellationTokenSource cancel;
        lock (_sync)
        {
            EnsureEditable();
            caller.ThrowIfCancellationRequested();
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.SingleRow |
                CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if ((behavior & (CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo)) != 0)
                throw new NotSupportedException("This CommandBehavior is not implemented for native MySQL batches.");
            if ((behavior & CommandBehavior.SequentialAccess) == 0)
                throw new InvalidOperationException("Native MySQL batch streaming requires SequentialAccess.");
            batch = _batch ?? throw new InvalidOperationException("The Kingbase batch is no longer attached.");
            commands = batch.BatchCommands.Snapshot().ToList();
            if (commands.Count == 0) throw new InvalidOperationException("The Kingbase batch has no commands.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase batch has no connection.");
            sqls = new List<string>(commands.Count);
            foreach (var item in commands)
            {
                if (item.CommandType is not (CommandType.Text or CommandType.StoredProcedure))
                    throw new NotSupportedException("Only Text and StoredProcedure batch commands are implemented for native MySQL.");
                if (string.IsNullOrWhiteSpace(item.CommandText)) throw new InvalidOperationException("Kingbase batch command text is empty.");
                if (item.CommandType == CommandType.StoredProcedure)
                {
                    BuildMySqlProcedurePlan(item.CommandText, item.Parameters, out var call, out var prelude, out var outputQuery, out _);
                    if (prelude is not null || outputQuery is not null)
                        throw new NotSupportedException("MySQL stored procedure output parameters are not implemented inside a batch.");
                    sqls.Add(call);
                }
                else sqls.Add(PgMySqlParameterBinder.Bind(item.CommandText, item.Parameters));
            }
            batch.FailedCommandIndex = null;
            foreach (var item in commands) { item.ExecutionStatus = KingbaseBatchCommandStatus.NotExecuted; item.Affected = -1; }
            timeout = _timeout ?? connection.DefaultCommandTimeout;
            cancel = new CancellationTokenSource();
            _cancel = cancel;
            _executing = true;
        }
        PgMySqlSession? session = null;
        long generation = 0;
        var published = false;
        using var deadline = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, cancel.Token, deadline.Token);
        var elapsed = Stopwatch.StartNew();
        var timer = timeout == 0 ? Task.CompletedTask : WatchDeadline((long)timeout * 1000, elapsed, deadline, stop.Token);
        try
        {
            (session, generation) = connection.BeginMySqlExecution(this, cancel, _transaction, _transactionOperation);
            var stream = await KingbaseMySqlBatchStream.StartAsync(session, sqls,
                (index, affected) =>
                {
                    commands[index].Affected = affected;
                    commands[index].ExecutionStatus = KingbaseBatchCommandStatus.Succeeded;
                },
                index =>
                {
                    commands[index].ExecutionStatus = KingbaseBatchCommandStatus.Failed;
                    batch.FailedCommandIndex = index;
                },
                () => connection.CompleteMySqlTransaction(this, session, generation, _transactionOperation),
                linked.Token).ConfigureAwait(false);
            var reader = new KingbaseDataReader(stream, PgTypeCatalog.MySqlText(), behavior, timeout, connection.CleanupTimeout, elapsed,
                r =>
                {
                    connection.ReleaseMySqlReader(r, session, generation, (behavior & CommandBehavior.CloseConnection) != 0);
                    ReleaseStreamingExecution(cancel);
                    cancel.Dispose();
                },
                () => connection.AbortMySqlExecution(this, session, generation));
            connection.PublishMySqlReader(this, session, generation, reader);
            lock (_sync) if (ReferenceEquals(_cancel, cancel)) _streamingPublished = true;
            published = true;
            return reader;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new TimeoutException("The native MySQL batch timed out.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new OperationCanceledException("The native MySQL batch was cancelled.", caller);
        }
        catch (IOException)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (PgMySqlException error) { throw error.ToPublicException(); }
        finally
        {
            stop.Cancel();
            try { await timer.ConfigureAwait(false); } catch { }
            if (!published)
            {
                if (session is not null) connection.EndMySqlExecution(this, session, generation);
                lock (_sync) if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; }
                cancel.Dispose();
            }
        }
    }
}
