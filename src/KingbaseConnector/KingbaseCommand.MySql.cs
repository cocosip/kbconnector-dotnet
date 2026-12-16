using System.Data;
using System.Diagnostics;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseCommand
{
    async Task<KingbaseDataReader> ExecuteMySqlAsync(CommandBehavior behavior, CancellationToken caller)
    {
        KingbaseConnection connection;
        string text;
        int timeout;
        CancellationTokenSource cancel;
        lock (_sync)
        {
            EnsureEditable();
            caller.ThrowIfCancellationRequested();
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.SingleRow |
                CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if ((behavior & (CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess)) != 0)
                throw new NotSupportedException("This CommandBehavior is not implemented for the native MySQL wire backend.");
            if (_batch is not null) throw new NotSupportedException("Batches are not implemented for the native MySQL wire backend.");
            if (_type != CommandType.Text) throw new NotSupportedException("Only Text commands are implemented for the native MySQL wire backend.");
            if (string.IsNullOrWhiteSpace(_text)) throw new InvalidOperationException("Kingbase CommandText is empty.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
            text = PgMySqlParameterBinder.Bind(_text, _parameters);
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
            var results = await session.QueryManyAsync(text, linked.Token).ConfigureAwait(false);
            var adapted = PgMySqlResultAdapter.Adapt(results, behavior);
            connection.CompleteMySqlTransaction(this, session, generation, _transactionOperation);
            return new KingbaseDataReader(adapted, PgTypeCatalog.MySqlText(), behavior,
                _ => { if ((behavior & CommandBehavior.CloseConnection) != 0) connection.Close(); });
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new TimeoutException("The native MySQL command timed out.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new OperationCanceledException("The native MySQL command was cancelled.", caller);
        }
        catch (IOException)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (PgMySqlException error)
        {
            throw error.ToPublicException();
        }
        finally
        {
            stop.Cancel();
            try { await timer.ConfigureAwait(false); } catch { }
            if (session is not null) connection.EndMySqlExecution(this, session, generation);
            lock (_sync) if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; }
            cancel.Dispose();
        }
    }
}
