using System.Data;
using System.Diagnostics;
using System.Globalization;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseCommand
{
    uint _mySqlStatementId;
    int _mySqlStatementParameterCount;
    string? _mySqlStatementSql;
    long _mySqlStatementGeneration;
    PgMySqlSession? _mySqlStatementOwner;

    async Task<KingbaseDataReader> ExecuteMySqlAsync(CommandBehavior behavior, CancellationToken caller)
    {
        bool hasBatch;
        lock (_sync) hasBatch = _batch is not null;
        if (hasBatch) return await ExecuteMySqlBatchAsync(behavior, caller).ConfigureAwait(false);
        if ((behavior & CommandBehavior.SequentialAccess) != 0 && (behavior & CommandBehavior.SchemaOnly) == 0)
            return await ExecuteMySqlStreamingAsync(behavior, caller).ConfigureAwait(false);
        KingbaseConnection connection;
        string text;
        List<string>? procedurePrelude = null;
        string? procedureOutputQuery = null;
        List<KingbaseParameter>? procedureOutputs = null;
        PgMySqlPreparedCommand? preparedCommand = null;
        uint preparedStatementId = 0;
        int preparedParameterCount = 0;
        string? preparedSql = null;
        PgMySqlSession? preparedOwner = null;
        long preparedGeneration = 0;
        int timeout;
        CancellationTokenSource cancel;
        lock (_sync)
        {
            EnsureEditable();
            caller.ThrowIfCancellationRequested();
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.SingleRow |
                CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if ((behavior & CommandBehavior.KeyInfo) != 0)
                throw new NotSupportedException("This CommandBehavior is not implemented for the native MySQL wire backend.");
            if (_batch is not null) throw new NotSupportedException("Batches are not implemented for the native MySQL wire backend.");
            if (_type is not (CommandType.Text or CommandType.StoredProcedure))
                throw new NotSupportedException("Only Text and StoredProcedure commands are implemented for the native MySQL wire backend.");
            if (string.IsNullOrWhiteSpace(_text)) throw new InvalidOperationException("Kingbase CommandText is empty.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
            var schemaOnly = (behavior & CommandBehavior.SchemaOnly) != 0;
            if (schemaOnly && _type != CommandType.Text)
                throw new NotSupportedException("Native MySQL SchemaOnly is implemented for Text commands only.");
            if (_type == CommandType.StoredProcedure)
                BuildMySqlProcedurePlan(_text, _parameters, out text, out procedurePrelude, out procedureOutputQuery, out procedureOutputs);
            else
            {
                if (schemaOnly || _mySqlStatementId != 0)
                    preparedCommand = PgMySqlParameterBinder.Prepare(_text, _parameters);
                text = schemaOnly ? preparedCommand!.Sql : PgMySqlParameterBinder.Bind(_text, _parameters);
                if (_mySqlStatementId != 0)
                {
                    preparedStatementId = _mySqlStatementId;
                    preparedParameterCount = _mySqlStatementParameterCount;
                    preparedSql = _mySqlStatementSql;
                    preparedOwner = _mySqlStatementOwner;
                    preparedGeneration = _mySqlStatementGeneration;
                }
            }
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
            IReadOnlyList<PgMySqlResult> results;
            if ((behavior & CommandBehavior.SchemaOnly) != 0)
            {
                var prepared = await session.PrepareStatementAsync(text, linked.Token).ConfigureAwait(false);
                await session.CloseStatementAsync(prepared.StatementId, linked.Token).ConfigureAwait(false);
                var described = PgMySqlResultAdapter.AdaptSchemaOnly(prepared.Columns, behavior);
                return new KingbaseDataReader(described, PgTypeCatalog.MySqlText(), behavior,
                    _ => { if ((behavior & CommandBehavior.CloseConnection) != 0) connection.Close(); });
            }
            var usePrepared = preparedCommand is not null && preparedStatementId != 0 &&
                ReferenceEquals(preparedOwner, session) && preparedGeneration == generation &&
                preparedSql == preparedCommand.Sql;
            if (usePrepared)
            {
                if (preparedCommand!.Parameters.Count != preparedParameterCount)
                    throw new InvalidOperationException("The prepared MySQL statement parameter count changed; call Prepare again.");
                results = await session.ExecutePreparedAsync(preparedStatementId, preparedCommand.Parameters, linked.Token).ConfigureAwait(false);
            }
            else if (procedureOutputs is not null)
            {
                if (procedurePrelude is not null)
                    foreach (var setup in procedurePrelude)
                        _ = await session.QueryManyAsync(setup, linked.Token).ConfigureAwait(false);
                results = await session.QueryManyAsync(text, linked.Token).ConfigureAwait(false);
                var outputResults = await session.QueryManyAsync(procedureOutputQuery!, linked.Token).ConfigureAwait(false);
                MapMySqlProcedureOutputs(outputResults, procedureOutputs);
            }
            else results = await session.QueryManyAsync(text, linked.Token).ConfigureAwait(false);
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

    async Task<KingbaseDataReader> ExecuteMySqlStreamingAsync(CommandBehavior behavior, CancellationToken caller)
    {
        KingbaseConnection connection;
        string text;
        PgMySqlPreparedCommand? preparedCommand = null;
        uint preparedStatementId = 0;
        int preparedParameterCount = 0;
        string? preparedSql = null;
        PgMySqlSession? preparedOwner = null;
        long preparedGeneration = 0;
        List<string>? procedurePrelude = null;
        string? procedureOutputQuery = null;
        List<KingbaseParameter>? procedureOutputs = null;
        int timeout;
        CancellationTokenSource cancel;
        lock (_sync)
        {
            EnsureEditable();
            caller.ThrowIfCancellationRequested();
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.SingleRow |
                CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo | CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if ((behavior & (CommandBehavior.KeyInfo | CommandBehavior.SchemaOnly)) != 0)
                throw new NotSupportedException("Native MySQL SequentialAccess does not combine with KeyInfo or SchemaOnly.");
            if (_batch is not null) throw new NotSupportedException("Batches are not implemented for native MySQL streaming.");
            if (_type is not (CommandType.Text or CommandType.StoredProcedure))
                throw new NotSupportedException("Native MySQL SequentialAccess is implemented for Text and input-only StoredProcedure commands only.");
            if (string.IsNullOrWhiteSpace(_text)) throw new InvalidOperationException("Kingbase CommandText is empty.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
            if (_type == CommandType.StoredProcedure)
            {
                BuildMySqlProcedurePlan(_text, _parameters, out text, out procedurePrelude, out procedureOutputQuery, out procedureOutputs);
            }
            else if (_mySqlStatementId != 0)
            {
                preparedCommand = PgMySqlParameterBinder.Prepare(_text, _parameters);
                text = preparedCommand.Sql;
                preparedStatementId = _mySqlStatementId;
                preparedParameterCount = _mySqlStatementParameterCount;
                preparedSql = _mySqlStatementSql;
                preparedOwner = _mySqlStatementOwner;
                preparedGeneration = _mySqlStatementGeneration;
            }
            else text = PgMySqlParameterBinder.Bind(_text, _parameters);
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
            if (procedurePrelude is not null)
                foreach (var setup in procedurePrelude)
                    _ = await session.QueryManyAsync(setup, linked.Token).ConfigureAwait(false);
            var usePrepared = preparedCommand is not null && preparedStatementId != 0 &&
                ReferenceEquals(preparedOwner, session) && preparedGeneration == generation &&
                preparedSql == preparedCommand.Sql;
            IPgMySqlResultStream stream;
            if (usePrepared)
            {
                if (preparedCommand!.Parameters.Count != preparedParameterCount)
                    throw new InvalidOperationException("The prepared MySQL statement parameter count changed; call Prepare again.");
                stream = await session.OpenPreparedStreamAsync(preparedStatementId, preparedCommand.Parameters, linked.Token).ConfigureAwait(false);
            }
            else
            {
                IPgMySqlResultStream opened = await session.OpenTextStreamAsync(text, linked.Token).ConfigureAwait(false);
                if (procedureOutputs is not null)
                {
                    var outputs = procedureOutputs;
                    var outputQuery = procedureOutputQuery!;
                    stream = new KingbaseMySqlProcedureStream(opened, async token =>
                    {
                        var outputResults = await session.QueryManyAsync(outputQuery, token).ConfigureAwait(false);
                        MapMySqlProcedureOutputs(outputResults, outputs);
                    });
                }
                else stream = opened;
            }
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
            if (!published)
            {
                if (session is not null) connection.EndMySqlExecution(this, session, generation);
                lock (_sync) if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; }
                cancel.Dispose();
            }
        }
    }

    async Task<KingbaseDataReader?> PrepareMySqlAsync(Operation operation, CancellationToken caller)
    {
        if (operation == Operation.Unprepare) return await UnprepareMySqlAsync(caller).ConfigureAwait(false);
        KingbaseConnection connection;
        string? prepareSql = null;
        int timeout;
        CancellationTokenSource cancel;
        uint oldStatementId = 0;
        long oldGeneration = 0;
        PgMySqlSession? oldOwner = null;
        lock (_sync)
        {
            caller.ThrowIfCancellationRequested();
            EnsureEditable();
            if (_batch is not null) throw new NotSupportedException("Batches are not implemented for the native MySQL wire backend.");
            if (_type is not (CommandType.Text or CommandType.StoredProcedure))
                throw new NotSupportedException("Only Text and StoredProcedure commands are implemented for the native MySQL wire backend.");
            if (string.IsNullOrWhiteSpace(_text)) throw new InvalidOperationException("Kingbase CommandText is empty.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
            if (connection.State != ConnectionState.Open)
                throw new InvalidOperationException("The Kingbase connection is not open.");
            if (_type == CommandType.StoredProcedure)
            {
                BuildMySqlProcedurePlan(_text, _parameters, out _, out _, out _, out _);
            }
            else
            {
                _ = PgMySqlParameterBinder.Bind(_text, _parameters);
                prepareSql = PgMySqlParameterBinder.PreparePlaceholders(_text, _parameters);
            }
            if (_mySqlStatementOwner is not null)
            {
                oldStatementId = _mySqlStatementId;
                oldGeneration = _mySqlStatementGeneration;
                oldOwner = _mySqlStatementOwner;
                _mySqlStatementOwner = null;
                _mySqlStatementId = 0;
                _mySqlStatementParameterCount = 0;
                _mySqlStatementSql = null;
                _mySqlStatementGeneration = 0;
            }
            timeout = _timeout ?? connection.DefaultCommandTimeout;
            cancel = new CancellationTokenSource();
            _cancel = cancel;
            _executing = true;
        }
        if (prepareSql is null)
        {
            lock (_sync) if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; }
            cancel.Dispose();
            return null;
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
            if (oldStatementId != 0 && ReferenceEquals(oldOwner, session) && oldGeneration == generation)
                await session.CloseStatementAsync(oldStatementId, linked.Token).ConfigureAwait(false);
            var prepared = await session.PrepareStatementAsync(prepareSql, linked.Token).ConfigureAwait(false);
            lock (_sync) if (!_disposed)
            {
                _mySqlStatementId = prepared.StatementId;
                _mySqlStatementParameterCount = prepared.ParameterCount;
                _mySqlStatementSql = prepareSql;
                _mySqlStatementOwner = session;
                _mySqlStatementGeneration = generation;
            }
            return null;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new TimeoutException("The native MySQL Prepare timed out.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (session is not null) connection.AbortMySqlExecution(this, session, generation);
            throw new OperationCanceledException("The native MySQL Prepare was cancelled.", caller);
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

    async Task<KingbaseDataReader?> UnprepareMySqlAsync(CancellationToken caller)
    {
        KingbaseConnection? connection;
        PgMySqlSession? owner;
        uint statementId;
        long generation;
        lock (_sync)
        {
            caller.ThrowIfCancellationRequested();
            EnsureEditable();
            connection = _connection;
            owner = _mySqlStatementOwner;
            statementId = _mySqlStatementId;
            generation = _mySqlStatementGeneration;
            _mySqlStatementOwner = null;
            _mySqlStatementId = 0;
            _mySqlStatementParameterCount = 0;
            _mySqlStatementSql = null;
            _mySqlStatementGeneration = 0;
        }
        if (connection is null || owner is null || statementId == 0 || !connection.IsMySqlConnection ||
            connection.State != ConnectionState.Open) return null;
        var cancel = new CancellationTokenSource();
        lock (_sync) { _cancel = cancel; _executing = true; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, cancel.Token);
        PgMySqlSession? session = null;
        long currentGeneration = 0;
        try
        {
            (session, currentGeneration) = connection.BeginMySqlExecution(this, cancel, null, KingbaseTransactionOperation.None);
            if (ReferenceEquals(session, owner) && currentGeneration == generation)
                await session.CloseStatementAsync(statementId, linked.Token).ConfigureAwait(false);
            return null;
        }
        catch (PgMySqlException error) { throw error.ToPublicException(); }
        finally
        {
            if (session is not null) connection.EndMySqlExecution(this, session, currentGeneration);
            lock (_sync) if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; }
            cancel.Dispose();
        }
    }

    static void BuildMySqlProcedurePlan(string name, KingbaseParameterCollection parameters, out string callSql,
        out List<string>? prelude, out string? outputQuery, out List<KingbaseParameter>? outputs)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Kingbase CommandText is empty.");
        var arguments = new List<string>();
        var outputVariables = new List<string>();
        var outputAliases = new List<string>();
        prelude = null;
        outputs = null;
        outputQuery = null;
        var index = 0;
        foreach (KingbaseParameter parameter in parameters)
        {
            var variable = "@kb_param_" + index.ToString(CultureInfo.InvariantCulture);
            switch (parameter.Direction)
            {
                case ParameterDirection.Input:
                    arguments.Add(PgMySqlParameterBinder.Format(parameter.Value));
                    break;
                case ParameterDirection.InputOutput:
                    (prelude ??= new List<string>()).Add("SET " + variable + " = " + PgMySqlParameterBinder.Format(parameter.Value));
                    arguments.Add(variable);
                    outputs ??= new List<KingbaseParameter>();
                    outputs.Add(parameter);
                    outputVariables.Add(variable);
                    outputAliases.Add(MySQLOutputAlias(parameter, index));
                    break;
                case ParameterDirection.Output:
                    arguments.Add(variable);
                    outputs ??= new List<KingbaseParameter>();
                    outputs.Add(parameter);
                    outputVariables.Add(variable);
                    outputAliases.Add(MySQLOutputAlias(parameter, index));
                    break;
                default:
                    throw new NotSupportedException("MySQL ReturnValue parameters are not implemented.");
            }
            index++;
        }
        callSql = "CALL " + name.Trim() + "(" + string.Join(", ", arguments) + ")";
        if (outputs is not null)
        {
            var select = new List<string>(outputVariables.Count);
            for (var i = 0; i < outputVariables.Count; i++) select.Add(outputVariables[i] + " AS " + outputAliases[i]);
            outputQuery = "SELECT " + string.Join(", ", select);
        }
    }

    static string MySQLOutputAlias(KingbaseParameter parameter, int index)
    {
        var name = (parameter.ParameterName ?? "").TrimStart('@', ':');
        if (name.Length == 0) name = "p" + index.ToString(CultureInfo.InvariantCulture);
        return "`" + name.Replace("`", "``") + "`";
    }

    static void MapMySqlProcedureOutputs(IReadOnlyList<PgMySqlResult> results, IReadOnlyList<KingbaseParameter> outputs)
    {
        if (results.Count == 0 || results[0].Columns.Count != outputs.Count || results[0].RawRows.Count == 0)
            throw new InvalidOperationException("The MySQL procedure did not return a row for its output parameters.");
        var result = results[0];
        for (var i = 0; i < outputs.Count; i++)
            outputs[i].Value = result.GetValue(0, i) ?? DBNull.Value;
    }
}
