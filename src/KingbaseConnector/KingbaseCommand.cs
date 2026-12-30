using System.Data;
using System.Data.Common;
using System.Diagnostics;
using KingbaseConnector.Protocol;
#if !NETSTANDARD2_0
using System.Diagnostics.CodeAnalysis;
#endif
namespace KingbaseConnector;
/// <summary>Executes bounded, catalog-bound single-statement PG text commands.</summary>
public sealed partial class KingbaseCommand : DbCommand
{
    readonly object _sync = new();
    static int _nextId;
    readonly int _id = System.Threading.Interlocked.Increment(ref _nextId);
    readonly KingbaseParameterCollection _parameters = new();
    readonly KingbaseBatch? _batch;
    bool _binaryResults;
    internal object SyncRoot => _sync;
    internal Action<IReadOnlyList<PgTextResult>, PgTypeCatalog>? ValidateResultSchema { get; set; }
    internal (Stopwatch Elapsed, long Budget)? SharedDeadline { get; set; }
    internal KingbaseCompatibilityMode? RequiredCompatibilityMode { get; set; }
    internal KingbaseCommand(KingbaseBatch batch) => _batch = batch;
    KingbaseConnection? _connection;
    KingbaseTransaction? _transaction;
    readonly KingbaseTransactionOperation _transactionOperation;
    readonly string? _savepointName;
    string _text = "";
    int? _timeout;
    CommandType _type = CommandType.Text;
    UpdateRowSource _updatedRowSource = UpdateRowSource.Both;
    bool _designTimeVisible = true;
    bool _executing;
    bool _streamingPublished;
    bool _procedureCall;
    bool _disposed;
    readonly bool _ownsConnection;
    CancellationTokenSource? _cancel;
    PgPreparedStatement? _prepared;
    IReadOnlyList<PgPreparedStatement>? _preparedMulti;
    long _preparedGeneration;
    enum Operation { Execute, Prepare, Unprepare }
    public KingbaseCommand() { }
    public KingbaseCommand(string? text, KingbaseConnection? connection) { CommandText = text!; Connection = connection; }
    internal KingbaseCommand(string? text, KingbaseConnection connection, bool ownsConnection) : this(text, connection) => _ownsConnection = ownsConnection;
    internal KingbaseCommand(string text, KingbaseConnection connection, KingbaseTransaction transaction, KingbaseTransactionOperation operation, string? savepointName = null)
        : this(text, connection) { _transaction = transaction; _transactionOperation = operation; _savepointName = savepointName; }
#if !NETSTANDARD2_0
    [AllowNull]
#endif
    public override string CommandText { get { lock (_sync) return _text; } set { lock (_sync) { EnsureEditable(); if (_text != (value ?? "")) { _prepared = null; _preparedMulti = null; _procedureCall = false; } _text = value ?? ""; } } }
    public override int CommandTimeout
    {
        get { lock (_sync) return _timeout ?? _connection?.DefaultCommandTimeout ?? 30; }
        set { lock (_sync) { EnsureEditable(); if (value < 0) throw new ArgumentOutOfRangeException(nameof(value)); _timeout = value; } }
    }
    public override CommandType CommandType
    {
        get { lock (_sync) return _type; }
        set { lock (_sync) { EnsureEditable(); if (!Enum.IsDefined(typeof(CommandType), value)) throw new ArgumentOutOfRangeException(nameof(value)); if (_type != value) { _prepared = null; _preparedMulti = null; _procedureCall = false; } _type = value; } }
    }
    /// <summary>Requests binary result fields for supported catalog column types; unsupported columns use text.</summary>
    public bool BinaryResults
    {
        get { lock (_sync) return _binaryResults; }
        set { lock (_sync) { EnsureEditable(); _binaryResults = value; } }
    }
    public override UpdateRowSource UpdatedRowSource
    {
        get { lock (_sync) return _updatedRowSource; }
        set { lock (_sync) { EnsureEditable(); if (!Enum.IsDefined(typeof(UpdateRowSource), value)) throw new ArgumentOutOfRangeException(nameof(value)); _updatedRowSource = value; } }
    }
    public override bool DesignTimeVisible { get { lock (_sync) return _designTimeVisible; } set { lock (_sync) { EnsureEditable(); _designTimeVisible = value; } } }
    protected override DbConnection? DbConnection
    {
        get { lock (_sync) return _connection; }
        set
        {
            lock (_sync)
            {
                EnsureEditable();
                if (value is not null and not KingbaseConnection) throw new ArgumentException("A Kingbase command requires a Kingbase connection.");
                if (_ownsConnection && !ReferenceEquals(_connection, value))
                    throw new InvalidOperationException("A data-source command owns its connection and cannot be reassigned.");
                if (!ReferenceEquals(_connection, value))
                {
                    _prepared = null;
                    if (_batch is not null) foreach (var item in _batch.BatchCommands.Snapshot()) item.Prepared = null;
                }
                _connection = (KingbaseConnection?)value;
            }
        }
    }
    public new KingbaseConnection? Connection { get => (KingbaseConnection?)DbConnection; set => DbConnection = value; }
    protected override DbTransaction? DbTransaction
    {
        get { lock (_sync) return _transaction; }
        set { lock (_sync) { EnsureEditable(); if (value is not null and not KingbaseTransaction) throw new ArgumentException("A Kingbase command requires a Kingbase transaction."); _transaction = (KingbaseTransaction?)value; } }
    }
    public new KingbaseTransaction? Transaction { get => (KingbaseTransaction?)DbTransaction; set => DbTransaction = value; }
    protected override DbParameterCollection DbParameterCollection => _parameters;
    public new KingbaseParameterCollection Parameters => (KingbaseParameterCollection)DbParameterCollection;
    public override void Cancel() { lock (_sync) _cancel?.Cancel(); }
    public override void Prepare() => PrepareAsync(CancellationToken.None).GetAwaiter().GetResult();
#if !NETSTANDARD2_0
    public override Task PrepareAsync(CancellationToken cancellationToken = default) => OperationCoreAsync(Operation.Prepare, CommandBehavior.Default, cancellationToken);
#else
    public Task PrepareAsync(CancellationToken cancellationToken = default) => OperationCoreAsync(Operation.Prepare, CommandBehavior.Default, cancellationToken);
#endif
    /// <summary>Closes this command's attached shared physical statement, if any.</summary>
    public void Unprepare() => UnprepareAsync(CancellationToken.None).GetAwaiter().GetResult();
    /// <summary>Closes this command's attached shared physical statement, if any.</summary>
    public Task UnprepareAsync(CancellationToken cancellationToken = default) => OperationCoreAsync(Operation.Unprepare, CommandBehavior.Default, cancellationToken);
    public override int ExecuteNonQuery() { using var reader = ExecuteReader(); return reader.RecordsAffected; }
    public override object? ExecuteScalar() => ExecuteScalarAsync(CancellationToken.None).GetAwaiter().GetResult();
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        using var reader = await ExecuteCoreAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
        return reader.RecordsAffected;
    }
    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) => TracedAsync<object?>("scalar", async () =>
    {
        using var reader = (await OperationCoreAsync(Operation.Execute, CommandBehavior.Default, cancellationToken, scalar: true).ConfigureAwait(false))!;
        return Scalar(reader);
    });
    static object? Scalar(KingbaseDataReader reader)
    {
        do { if (reader.FieldCount > 0) return reader.Read() ? reader.GetValue(0) : null; } while (reader.NextResult());
        return null;
    }
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteCoreAsync(behavior, CancellationToken.None).GetAwaiter().GetResult();
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
        await ExecuteCoreAsync(behavior, cancellationToken).ConfigureAwait(false);
    protected override DbParameter CreateDbParameter() => new KingbaseParameter();
    public new KingbaseParameter CreateParameter() => new();
    public new KingbaseDataReader ExecuteReader() => (KingbaseDataReader)ExecuteDbDataReader(CommandBehavior.Default);
    public new KingbaseDataReader ExecuteReader(CommandBehavior behavior) => (KingbaseDataReader)ExecuteDbDataReader(behavior);
    public new Task<KingbaseDataReader> ExecuteReaderAsync() => ExecuteCoreAsync(CommandBehavior.Default, CancellationToken.None);
    public new Task<KingbaseDataReader> ExecuteReaderAsync(CancellationToken cancellationToken) => ExecuteCoreAsync(CommandBehavior.Default, cancellationToken);
    public new Task<KingbaseDataReader> ExecuteReaderAsync(CommandBehavior behavior) => ExecuteCoreAsync(behavior, CancellationToken.None);
    public new Task<KingbaseDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) => ExecuteCoreAsync(behavior, cancellationToken);

    async Task<KingbaseDataReader> ExecuteCoreAsync(CommandBehavior behavior, CancellationToken caller)
    {
        await EnsureOwnedConnectionAsync(caller).ConfigureAwait(false);
        var streaming = (behavior & (CommandBehavior.SequentialAccess | CommandBehavior.SchemaOnly)) == CommandBehavior.SequentialAccess;
        if (streaming && BinaryResults && (_batch is not null || _type != CommandType.Text ||
            _text is { } binaryText && binaryText.IndexOf(';') >= 0)) streaming = false;
        return await (streaming
            ? TracedAsync("stream", () => ExecuteStreamingCoreAsync(behavior, caller))
            : TracedAsync("reader", async () => (await OperationCoreAsync(Operation.Execute, behavior & ~CommandBehavior.SequentialAccess, caller).ConfigureAwait(false))!)).ConfigureAwait(false);
    }

    internal static bool HasOutputParameters(KingbaseParameterCollection parameters)
    {
        foreach (KingbaseParameter parameter in parameters)
            if (parameter.Direction is ParameterDirection.Output or ParameterDirection.InputOutput) return true;
        return false;
    }

    // A procedure cannot be selected, and the server says so at parse time before any row is produced, so one
    // CALL retry is safe. The chosen form stays until CommandText or CommandType changes.
    async Task<T> TracedAsync<T>(string kind, Func<Task<T>> execute)
    {
        if (_type != CommandType.StoredProcedure) return await AttemptAsync(kind, execute).ConfigureAwait(false);
        try { return await AttemptAsync(kind, execute).ConfigureAwait(false); }
        catch (KingbaseException error) when (error.SqlState == "42809" && !IsProcedureCall)
        {
            lock (_sync) _procedureCall = true;
            return await AttemptAsync(kind, execute).ConfigureAwait(false);
        }
    }

    bool IsProcedureCall { get { lock (_sync) return _procedureCall; } }

    // One start/finish pair per attempted execution; local rejections and cancellations report their state too.
    async Task<T> AttemptAsync<T>(string kind, Func<Task<T>> execute)
    {
        var elapsed = Stopwatch.StartNew();
        var activity = KingbaseActivities.StartCommand(kind);
        KingbaseConnectorEventSource.Log.CommandStarted(_id, kind);
        try
        {
            var result = await execute().ConfigureAwait(false);
            KingbaseConnectorEventSource.Log.CommandFinished(_id, kind, elapsed.ElapsedMilliseconds,
                result is KingbaseDataReader reader ? reader.RecordsAffected : -1, "");
            KingbaseConnectorEventSource.Log.RecordCommandDuration(elapsed.ElapsedMilliseconds);
            KingbaseActivities.Succeeded(activity);
            KingbaseMetrics.CommandFinished(kind, elapsed.Elapsed.TotalSeconds, "");
            return result;
        }
        catch (Exception error)
        {
            var state = error is KingbaseException failure ? failure.SqlState ?? "" : error is OperationCanceledException ? "57014" : "";
            KingbaseConnectorEventSource.Log.CommandFinished(_id, kind, elapsed.ElapsedMilliseconds, -1, state);
            KingbaseConnectorEventSource.Log.RecordCommandDuration(elapsed.ElapsedMilliseconds);
            KingbaseActivities.Failed(activity, state);
            KingbaseMetrics.CommandFinished(kind, elapsed.Elapsed.TotalSeconds, state);
            throw;
        }
        finally { activity?.Dispose(); }
    }

    // A stored-procedure command is a PG-wire function call. The server resolves the overload from the bound
    // argument types, so the driver never guesses one from the catalog.
    internal static string RoutineSql(string routine, KingbaseParameterCollection parameters, bool procedureCall)
    {
        var name = routine.Trim();
        if (name.IndexOf('\0') >= 0) throw new ArgumentException("The routine name contains an invalid character.", nameof(routine));
        var parts = name.Split('.');
        // Oracle-mode packages address schema.package.routine through the same routine command.
        if (parts.Length > 3) throw new ArgumentException("A routine name accepts at most a schema, a package and a name.", nameof(routine));
        foreach (var part in parts)
            if (part.Length == 0 || part.Trim().Length != part.Length)
                throw new ArgumentException("A routine name part is empty or carries surrounding whitespace.", nameof(routine));
        var arguments = new List<string>(parameters.Count);
        foreach (KingbaseParameter parameter in parameters)
            if (parameter.Direction == ParameterDirection.ReturnValue)
                throw new NotSupportedException("A PostgreSQL-wire routine returns values as result columns, so ReturnValue is unsupported.");
        var callParameters = parameters.Cast<KingbaseParameter>()
            .Where(parameter => parameter.Direction is ParameterDirection.Input or ParameterDirection.InputOutput).ToList();
        for (var index = 0; index < callParameters.Count; index++)
        {
            var parameter = callParameters[index];
            if (parameter.Direction == ParameterDirection.Input && parameter.UseDefault)
            {
                if (callParameters.Skip(index + 1).Any(later => later.Direction != ParameterDirection.Input || !later.UseDefault))
                    throw new InvalidOperationException("Only trailing defaulted routine arguments can be omitted.");
                continue;
            }
            var argument = (parameter.ParameterName ?? "").TrimStart('@', ':');
            if (argument.Length == 0) throw new InvalidOperationException("A routine argument requires a parameter name.");
            arguments.Add("@" + argument);
        }
        var call = string.Join(".", parts.Select(part => "\"" + part.Replace("\"", "\"\"") + "\"")) +
            "(" + string.Join(", ", arguments) + ")";
        return procedureCall ? "CALL " + call : "SELECT * FROM " + call;
    }

    // A table command reads the whole quoted table, optionally schema-qualified; it cannot carry parameter placeholders.
    internal static string TableSql(string table, KingbaseParameterCollection parameters)
    {
        if (parameters.Count != 0) throw new NotSupportedException("CommandType.TableDirect does not accept parameters.");
        var name = table.Trim();
        if (name.IndexOf('\0') >= 0) throw new ArgumentException("The table name contains an invalid character.", nameof(table));
        var parts = name.Split('.');
        if (parts.Length is < 1 or > 2) throw new ArgumentException("A table name accepts at most a schema and a name.", nameof(table));
        foreach (var part in parts)
            if (part.Length == 0 || part.Trim().Length != part.Length)
                throw new ArgumentException("A table name part is empty or carries surrounding whitespace.", nameof(table));
        return "SELECT * FROM " + string.Join(".", parts.Select(part => "\"" + part.Replace("\"", "\"\"") + "\""));
    }

    // Output and InputOutput parameters read the first returned row by column name, like an ADO.NET provider.
    static void MapRoutineOutputs(IReadOnlyList<PgTextResult> results, PgTypeCatalog catalog, KingbaseParameterCollection parameters,
        KingbaseConnection? connection = null, PgPhysicalSession? session = null, long generation = 0)
    {
        var outputs = new List<KingbaseParameter>();
        foreach (KingbaseParameter parameter in parameters)
            if (parameter.Direction is ParameterDirection.Output or ParameterDirection.InputOutput) outputs.Add(parameter);
        if (outputs.Count == 0) return;
        if (results.Count == 0 || results[0].Rows.Count == 0)
            throw new InvalidOperationException("The routine returned no row to map output parameters from.");
        MapRoutineOutputs(results[0].Columns, results[0].Rows[0], catalog, parameters, connection, session, generation);
    }

    internal static void MapRoutineOutputs(IReadOnlyList<PgColumnDescription> columns, IReadOnlyList<string?> row,
        PgTypeCatalog catalog, KingbaseParameterCollection parameters, KingbaseConnection? connection = null,
        PgPhysicalSession? session = null, long generation = 0)
    {
        var outputs = new List<KingbaseParameter>();
        foreach (KingbaseParameter parameter in parameters)
            if (parameter.Direction is ParameterDirection.Output or ParameterDirection.InputOutput) outputs.Add(parameter);
        if (outputs.Count == 0) return;
        var codecs = new PgTextCodecs(catalog);
        var values = new object?[outputs.Count];
        for (var outputIndex = 0; outputIndex < outputs.Count; outputIndex++)
        {
            var parameter = outputs[outputIndex];
            var name = (parameter.ParameterName ?? "").TrimStart('@', ':');
            var index = -1;
            for (var i = 0; i < columns.Count; i++)
                if (string.Equals(columns[i].Name, name, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
            if (index < 0) throw new InvalidOperationException($"The routine result has no column for the '{name}' output parameter.");
            var typeOid = columns[index].TypeOid;
            values[outputIndex] = row[index] is { } cursorName && connection is not null && session is not null &&
                catalog.ByOid.TryGetValue(typeOid, out var columnType) &&
                columnType.Namespace == "pg_catalog" && columnType.Name == "refcursor" &&
                connection.CreateCursor(session, generation, cursorName) is { } cursor
                ? cursor
                : row[index] is null ? DBNull.Value : codecs.Decode(typeOid, row[index]);
        }
        // Publish only after every output name and value decodes, so a failed mapping leaves all caller values intact.
        for (var outputIndex = 0; outputIndex < outputs.Count; outputIndex++)
            outputs[outputIndex].Value = values[outputIndex];
    }

    async Task<KingbaseDataReader?> OperationCoreAsync(Operation operation, CommandBehavior behavior, CancellationToken caller, bool scalar = false)
    {
        if (_batch is null) caller.ThrowIfCancellationRequested();
        if (operation != Operation.Unprepare) await EnsureOwnedConnectionAsync(caller).ConfigureAwait(false);
        KingbaseConnection connection;
        KingbaseTransaction? transaction;
        string text;
        int timeout;
        CancellationTokenSource cancel;
        PgPreparedStatement? prepared;
        long preparedGeneration;
        KingbaseBatchCommand[]? batchCommands;
        IReadOnlyList<PgPreparedStatement>? preparedMulti = null;
        lock (_sync)
        {
            EnsureEditable();
            batchCommands = _batch?.BatchCommands.Snapshot();
            if (batchCommands is not null)
            {
                _batch!.FailedCommandIndex = null;
                if (operation == Operation.Execute)
                    foreach (var item in batchCommands) { item.ExecutionStatus = KingbaseBatchCommandStatus.NotExecuted; item.Affected = -1; }
            }
            caller.ThrowIfCancellationRequested();
            var hasSinglePrepared = _prepared is not null && _connection is not null &&
                _connection.OwnsPreparedStatement(_prepared.Owner, _preparedGeneration);
            var hasMultiPrepared = _preparedMulti is not null && _connection is not null &&
                _preparedMulti.Any(item => _connection.OwnsPreparedStatement(item.Owner, _preparedGeneration));
            if (operation == Operation.Unprepare && !hasSinglePrepared && !hasMultiPrepared)
            {
                _prepared = null; _preparedMulti = null;
                return null;
            }
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo |
                CommandBehavior.SingleRow | CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if ((behavior & CommandBehavior.SequentialAccess) != 0)
                throw new NotSupportedException("This CommandBehavior requires an unimplemented execution contract.");
            if (operation != Operation.Unprepare && _batch is null)
            {
                if (_type is not (CommandType.Text or CommandType.StoredProcedure or CommandType.TableDirect))
                    throw new NotSupportedException("Only Text, StoredProcedure and TableDirect commands are implemented.");
                if (string.IsNullOrWhiteSpace(_text)) throw new InvalidOperationException("Kingbase CommandText is empty.");
            }
            connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
            transaction = _transaction;
            text = _type switch
            {
                CommandType.StoredProcedure => RoutineSql(_text, _parameters, _procedureCall),
                CommandType.TableDirect => TableSql(_text, _parameters),
                _ => _text
            };
            timeout = _timeout ?? connection.DefaultCommandTimeout;
            prepared = _prepared;
            preparedMulti = _preparedMulti;
            preparedGeneration = _preparedGeneration;
            if (batchCommands is not null)
            {
                if (batchCommands.Length == 0) throw new InvalidOperationException("The Kingbase batch has no commands.");
            }
            cancel = new CancellationTokenSource();
            _cancel = cancel;
            _executing = true;
        }
        var elapsed = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, cancel.Token, deadline.Token);
        // The abort token ends the read. A draining caller token is excluded from it and instead delivers the
        // out-of-band cancel; every other path keeps the caller here and retires promptly.
        CancellationTokenSource? abort = null;
        var abortToken = linked.Token;
        var gracefulCaller = default(CancellationToken);
        var timer = timeout == 0 ? Task.CompletedTask : WatchDeadline((long)timeout * 1000, elapsed, deadline, stop.Token);
        PgPhysicalSession? session = null;
        long generation = 0;
        KingbaseDataReader? reader = null;
        var acknowledged = false;
        PgQuerySession? queries = null;
        long writeAttempts = 0;
        var largeObjectControl = _transactionOperation is KingbaseTransactionOperation.Save or KingbaseTransactionOperation.RollbackTo or KingbaseTransactionOperation.Release;
        try
        {
            (session, generation) = connection.BeginExecution(this, cancel, transaction, _transactionOperation);
            queries = session.Queries;
            writeAttempts = queries.WriteAttempts;
            CheckMode();
            await session.ValidateTargetRoleAsync(linked.Token).ConfigureAwait(false);
            EnsureGeneratedMode(session);
            if (batchCommands is not null)
            {
                reader = await ExecuteBatchOwnedAsync(batchCommands, operation, behavior, connection, session, generation,
                    transaction, scalar, linked.Token, CheckMode, CheckCancellation).ConfigureAwait(false);
                acknowledged = true;
                return reader;
            }
            if (operation == Operation.Unprepare)
            {
                lock (_sync) { _prepared = null; _preparedMulti = null; }
                CheckCancellation();
                if (prepared is not null && ReferenceEquals(prepared.Owner, queries) && preparedGeneration == generation)
                    await queries.UnprepareAsync(prepared, abortToken, gracefulCaller).ConfigureAwait(false);
                if (preparedMulti is not null)
                    foreach (var item in preparedMulti)
                        if (ReferenceEquals(item.Owner, queries) && preparedGeneration == generation)
                            await queries.UnprepareAsync(item, abortToken, gracefulCaller).ConfigureAwait(false);
                CheckMode();
                connection.ObserveTransaction(this, session, generation, _transactionOperation, true, queries.TransactionStatus, false);
                acknowledged = true;
                CheckCancellation();
                connection.ThrowCallbackFailure(session, generation);
                return null;
            }
            if (_transactionOperation == KingbaseTransactionOperation.Begin)
                transaction!.SavepointNameByteLimit = await session.GetMaxIdentifierLengthAsync(linked.Token).ConfigureAwait(false);
            bool? conforming = queries.Parameters.TryGetValue("standard_conforming_strings", out var status)
                ? status switch { "on" => true, "off" => false, _ => null } : null;
            CheckMode();
            var bindings = PgParameterBindings.Create(text, _parameters, session.Catalog, session.Identity.EffectiveMode, conforming,
                _type == CommandType.StoredProcedure ? _parameters.Cast<KingbaseParameter>().Where(p => p.Direction is ParameterDirection.Input or ParameterDirection.InputOutput && !(p.Direction == ParameterDirection.Input && p.UseDefault)) : null,
                _type == CommandType.StoredProcedure, allowMultipleStatements: _type == CommandType.Text, mappings: _connection?.TypeMappings);
            var multiStatement = bindings.IsMultiStatement;
            largeObjectControl |= bindings.InvalidatesLargeObjects || bindings.ChangesLargeObjectScopes;
            List<PgParameterBindings>? multiSteps = null;
            if (multiStatement)
            {
                multiSteps = new List<PgParameterBindings>(bindings.Statements.Count);
                foreach (var statement in bindings.Statements)
                {
                    var step = PgParameterBindings.Create(statement, _parameters, session.Catalog, session.Identity.EffectiveMode,
                        conforming, allowUnusedParameters: true, mappings: _connection?.TypeMappings);
                    if (step.IsMultiStatement) throw new NotSupportedException("Nested multiple statements are unsupported.");
                    multiSteps.Add(step);
                }
            }
            // Only ordinary statement text drains. Driver control operations and raw transaction-ending SQL
            // (COMMIT/END/ABORT/ROLLBACK) keep the prompt abort-and-retire contract and their outcome rules.
            gracefulCaller = operation == Operation.Execute && _transactionOperation == KingbaseTransactionOperation.None &&
                !bindings.EndsTransaction ? caller : default;
            if (gracefulCaller.CanBeCanceled)
            {
                abort = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, deadline.Token);
                abortToken = abort.Token;
            }
            CheckCancellation();
            if (operation == Operation.Prepare)
            {
                if (multiStatement)
                {
                    var statements = new List<PgPreparedStatement>(multiSteps!.Count);
                    foreach (var step in multiSteps)
                        statements.Add(await queries.PrepareAsync(step.Sql, session.Catalog,
                            step.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, CheckMode, gracefulCaller).ConfigureAwait(false));
                    CheckMode();
                    connection.ObserveTransaction(this, session, generation, _transactionOperation, true, queries.TransactionStatus, false);
                    acknowledged = true;
                    CheckCancellation();
                    lock (_sync) if (!_disposed) { _prepared = null; _preparedMulti = statements; _preparedGeneration = generation; }
                    connection.ThrowCallbackFailure(session, generation);
                    return null;
                }
                lock (_sync) { _prepared = null; _preparedMulti = null; }
                var statement = await queries.PrepareAsync(bindings.Sql, session.Catalog,
                    bindings.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, CheckMode, gracefulCaller).ConfigureAwait(false);
                CheckMode();
                connection.ObserveTransaction(this, session, generation, _transactionOperation, true, queries.TransactionStatus, false);
                acknowledged = true;
                CheckCancellation();
                lock (_sync) if (!_disposed) { _prepared = statement; _preparedGeneration = generation; }
                connection.ThrowCallbackFailure(session, generation);
                return null;
            }
            var schemaOnly = (behavior & CommandBehavior.SchemaOnly) != 0;
            var binaryRequested = BinaryResults && operation == Operation.Execute && _batch is null;
            var binaryResults = binaryRequested && !schemaOnly;
            var usePrepared = prepared is not null && prepared.IsValid && ReferenceEquals(prepared.Owner, queries) &&
                preparedGeneration == generation && prepared.Sql == bindings.Sql && prepared.LexicalStatus == status &&
                !multiStatement && prepared.TypeOids.SequenceEqual(bindings.Parameters.Select(p => p.TypeOid));
            var keyInfo = (behavior & CommandBehavior.KeyInfo) != 0;
            IReadOnlyList<PgTextResult>? metadataBefore = null;
            IReadOnlyList<PgTextResult>? discovery = null;
            if (keyInfo)
            {
                if (multiStatement)
                {
                    var metadata = new List<PgTextResult>();
                    foreach (var step in multiSteps!)
                    {
                        var described = await queries.DescribeAsync(step.Sql, session.Catalog,
                            step.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, gracefulCaller).ConfigureAwait(false);
                        metadata.AddRange(await EnrichMetadataAsync(connection, session, generation, described, step.Sql, linked.Token, CheckMode).ConfigureAwait(false));
                        CheckCancellation();
                    }
                    metadataBefore = metadata;
                }
                else
                {
                    discovery = await queries.DescribeAsync(bindings.Sql, session.Catalog, bindings.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, gracefulCaller).ConfigureAwait(false);
                    metadataBefore = await EnrichMetadataAsync(connection, session, generation, discovery, bindings.Sql, linked.Token, CheckMode).ConfigureAwait(false);
                    CheckCancellation();
                }
            }
            if (!schemaOnly && !usePrepared) lock (_sync) _prepared = null;
            var useMultiPrepared = preparedMulti is not null && multiSteps is not null && preparedMulti.Count == multiSteps.Count &&
                multiSteps.Select((step, index) =>
                {
                    var item = preparedMulti[index];
                    return item is not null && item.IsValid && ReferenceEquals(item.Owner, queries) && preparedGeneration == generation &&
                        item.Sql == step.Sql && item.LexicalStatus == status &&
                        item.TypeOids.SequenceEqual(step.Parameters.Select(p => p.TypeOid));
                }).All(ok => ok);
            if (multiStatement && !schemaOnly && !useMultiPrepared) lock (_sync) _preparedMulti = null;
            IReadOnlyList<short>? binaryFormats = null;
            List<IReadOnlyList<short>?>? multiFormats = null;
            if (binaryResults)
            {
                if (multiStatement)
                {
                    multiFormats = new List<IReadOnlyList<short>?>(multiSteps!.Count);
                    foreach (var step in multiSteps)
                    {
                        var described = await queries.DescribeAsync(step.Sql, session.Catalog,
                            step.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, gracefulCaller).ConfigureAwait(false);
                        multiFormats.Add(ChooseBinaryFormats(described));
                        CheckCancellation();
                    }
                }
                else
                {
                    var described = discovery ?? await queries.DescribeAsync(bindings.Sql, session.Catalog,
                        bindings.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, gracefulCaller).ConfigureAwait(false);
                    binaryFormats = ChooseBinaryFormats(described);
                }
            }
            IReadOnlyList<PgTextResult> results;
            if (schemaOnly)
            {
                if (multiStatement)
                {
                    var collected = new List<PgTextResult>();
                    foreach (var step in multiSteps!)
                    {
                        var stepResults = await queries.DescribeAsync(step.Sql, session.Catalog,
                            step.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, gracefulCaller).ConfigureAwait(false);
                        if (keyInfo)
                            stepResults = await EnrichMetadataAsync(connection, session, generation, stepResults, step.Sql, linked.Token, CheckMode).ConfigureAwait(false);
                        collected.AddRange(stepResults);
                    }
                    results = collected;
                }
                else results = await queries.DescribeAsync(bindings.Sql, session.Catalog, bindings.Parameters.Select(p => p.TypeOid).ToArray(), abortToken, gracefulCaller).ConfigureAwait(false);
            }
            else if (multiStatement && (bindings.Parameters.Count > 0 || keyInfo || binaryResults))
            {
                var collected = new List<PgTextResult>();
                for (var index = 0; index < multiSteps!.Count; index++)
                {
                    var step = multiSteps[index];
                    var stepPrepared = useMultiPrepared ? preparedMulti![index] : null;
                    var stepFormats = multiFormats?[index];
                    var stepResults = stepPrepared is not null
                        ? await queries.ExecutePreparedAsync(stepPrepared, session.Catalog, step.Parameters, abortToken, gracefulCaller, stepFormats).ConfigureAwait(false)
                        : await queries.ExecuteExtendedAsync(step.Sql, session.Catalog, step.Parameters, abortToken, gracefulCaller, stepFormats).ConfigureAwait(false);
                    if (keyInfo)
                        stepResults = await EnrichMetadataAsync(connection, session, generation, stepResults, step.Sql, linked.Token, CheckMode).ConfigureAwait(false);
                    collected.AddRange(stepResults);
                }
                results = collected;
            }
            else if (multiStatement)
                results = await queries.ExecuteAsync(bindings.Sql, abortToken, callerToken: gracefulCaller).ConfigureAwait(false);
            else if (usePrepared)
                results = await queries.ExecutePreparedAsync(prepared!, session.Catalog, bindings.Parameters, abortToken, gracefulCaller,
                    binaryResults ? binaryFormats : null).ConfigureAwait(false);
            else if (_transactionOperation == KingbaseTransactionOperation.None)
            {
                var automatic = await queries.ExecuteAutoPreparedAsync(bindings.Sql, session.Catalog, bindings.Parameters, abortToken, CheckMode,
                    statement =>
                    {
                        lock (_sync) if (!_disposed) { _prepared = statement; _preparedGeneration = generation; }
                    }, gracefulCaller, binaryResults ? binaryFormats : null).ConfigureAwait(false);
                results = automatic.Results;
            }
            else if (binaryResults)
                results = await queries.ExecuteBinaryExtendedAsync(bindings.Sql, session.Catalog, bindings.Parameters,
                    abortToken, gracefulCaller, binaryFormats).ConfigureAwait(false);
            else results = await queries.ExecuteExtendedAsync(bindings.Sql, session.Catalog, bindings.Parameters, abortToken, gracefulCaller).ConfigureAwait(false);
            var rolledBack = false;
            if (_transactionOperation != KingbaseTransactionOperation.None)
            {
                try { rolledBack = KingbaseTransaction.ValidateAcknowledgment(_transactionOperation, results, queries.TransactionStatus); }
                catch { session.Dispose(); throw; }
                acknowledged = true;
            }
            CheckMode();
            connection.ObserveTransaction(this, session, generation, _transactionOperation, true, queries.TransactionStatus, !schemaOnly && bindings.EndsTransaction,
                _savepointName, !schemaOnly && bindings.InvalidatesLargeObjects, !schemaOnly && bindings.ChangesLargeObjectScopes);
            acknowledged = true;
            if (rolledBack) throw new KingbaseTransactionException(outcomeUnknown: false);
            if (_transactionOperation is not KingbaseTransactionOperation.None and not KingbaseTransactionOperation.Begin)
            {
                connection.ThrowCallbackFailure(session, generation);
                return new KingbaseDataReader(results, session.Catalog, mappings: _connection?.TypeMappings);
            }
            if (_transactionOperation == KingbaseTransactionOperation.None) CheckCancellation();
            ValidateResultSchema?.Invoke(results, session.Catalog);
            if (_type == CommandType.StoredProcedure && operation == Operation.Execute && !schemaOnly)
                MapRoutineOutputs(results, session.Catalog, _parameters, connection, session, generation);
            if (keyInfo)
            {
                if (!multiStatement)
                    results = await EnrichMetadataAsync(connection, session, generation, results, bindings.Sql, linked.Token, CheckMode).ConfigureAwait(false);
                PgColumnMetadata.VerifyStable(metadataBefore!, results);
                CheckCancellation();
            }
            var capturedSession = session;
            if (scalar && connection.HasCallbackFailure(session, generation))
            {
                using var validation = new KingbaseDataReader(results, session.Catalog, mappings: _connection?.TypeMappings);
                _ = Scalar(validation);
            }
            reader = new KingbaseDataReader(results, session.Catalog, behavior,
                r => connection.ReleaseReader(r, capturedSession, generation, (behavior & CommandBehavior.CloseConnection) != 0),
                _connection?.TypeMappings);
            connection.ThrowCallbackFailure(session, generation);
            connection.PublishReader(this, session, generation, reader);
            return reader;

            void CheckMode()
            {
                try
                {
                    if (!queries.Parameters.TryGetValue("client_encoding", out var encoding) || encoding != "UTF8" ||
                        (queries.Parameters.TryGetValue("database_mode", out var mode) && PgIdentityProbe.ParseMode(mode) != session.Identity.EffectiveMode))
                        throw new NotSupportedException("The Kingbase session identity or encoding changed.");
                }
                catch (NotSupportedException)
                {
                    session.Dispose();
                    throw;
                }
            }

            IReadOnlyList<short>? ChooseBinaryFormats(IReadOnlyList<PgTextResult> described)
            {
                if (described.Count != 1 || described[0].Columns.Count == 0) return null;
                var dateStyle = queries.Parameters.TryGetValue("DateStyle", out var style) ? style : null;
                var intervalStyle = queries.Parameters.TryGetValue("IntervalStyle", out var interval) ? interval : null;
                var candidate = described[0].Columns.Select(column =>
                    (short)(PgBinaryResultCodecs.Supports(session.Catalog, column.TypeOid, dateStyle, intervalStyle) ? 1 : 0)).ToArray();
                return candidate.Any(format => format == 1) ? candidate : null;
            }
        }
        catch (Exception error)
        {
            reader?.Close();
            if (largeObjectControl && queries?.UncertainError is not null) session?.Dispose();
            if (session is not null && session.IsUsable && !acknowledged && error is not KingbaseTransactionException)
            {
                try { connection.ObserveTransaction(this, session, generation, _transactionOperation, false, queries!.TransactionStatus, false); }
                catch { session.Dispose(); }
            }
            if (session is not null) { try { connection.RetireIfBroken(session); } catch { /* Preserve the primary execution failure. */ } }
            if (_transactionOperation == KingbaseTransactionOperation.Commit && !acknowledged && session is not null &&
                queries is not null && queries.WriteAttempts != writeAttempts)
            {
                if (queries.CommandRejection is { } rejection)
                {
                    caller.ThrowIfCancellationRequested();
                    throw new KingbaseException(rejection);
                }
                if (!session.IsUsable || queries.UncertainError is not null)
                {
                    transaction!.MarkOutcomeUnknown();
                    caller.ThrowIfCancellationRequested();
                    throw new KingbaseTransactionException(outcomeUnknown: true, error);
                }
            }
            if (_transactionOperation != KingbaseTransactionOperation.None && acknowledged) throw;
            // A confirmed, synchronized server rejection keeps its identity even when the caller also canceled.
            if (error is not PgQueryException) CheckCancellation();
            if (error is PgQueryException query) throw new KingbaseException(query.ServerError,
                _batch?.FailedCommandIndex is { } index ? batchCommands![index] : null);
            throw;
        }
        finally
        {
            abort?.Dispose();
            if (session is not null) connection.EndExecution(this, session, generation);
            stop.Cancel();
            await timer.ConfigureAwait(false);
            lock (_sync) { _cancel = null; _executing = false; }
            cancel.Dispose();
        }

        void CheckCancellation()
        {
            caller.ThrowIfCancellationRequested();
            if (SharedDeadline is { } shared && shared.Elapsed.ElapsedMilliseconds >= shared.Budget)
                throw new TimeoutException("The Kingbase shared command deadline elapsed; execution may have reached the server.");
            if (timeout != 0 && (deadline.IsCancellationRequested || elapsed.ElapsedMilliseconds >= (long)timeout * 1000))
                throw new TimeoutException("The Kingbase command timed out; execution may have reached the server.");
            cancel.Token.ThrowIfCancellationRequested();
        }
    }
    internal static async Task WatchDeadline(long budget, Stopwatch elapsed, CancellationTokenSource deadline, CancellationToken stop)
    {
        try
        {
            long remaining;
            while ((remaining = budget - elapsed.ElapsedMilliseconds) > 0)
                await Task.Delay((int)Math.Min(remaining, int.MaxValue), stop).ConfigureAwait(false);
            try { deadline.Cancel(); } catch { }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
    internal void EnsureEditable()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(KingbaseCommand));
        if (_executing) throw new InvalidOperationException("The Kingbase command is executing.");
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            KingbaseConnection? owned = null;
            lock (_sync)
            {
                if (!_disposed && _ownsConnection) owned = _connection;
                _disposed = true; _prepared = null; _preparedMulti = null;
                if (!_streamingPublished) _cancel?.Cancel();
            }
            owned?.Dispose();
        }
        base.Dispose(disposing);
    }

    internal void EnsureGeneratedMode(PgPhysicalSession session)
    {
        if (RequiredCompatibilityMode is { } required && session.Identity.EffectiveMode != required)
            throw new NotSupportedException("Generated commands require the compatibility mode they were created for.");
    }

    async Task EnsureOwnedConnectionAsync(CancellationToken caller)
    {
        if (!_ownsConnection) return;
        KingbaseConnection connection;
        lock (_sync) { EnsureEditable(); connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection."); }
        if (connection.State == ConnectionState.Open) return;
        caller.ThrowIfCancellationRequested();
        await connection.OpenAsync(caller).ConfigureAwait(false);
    }
}
