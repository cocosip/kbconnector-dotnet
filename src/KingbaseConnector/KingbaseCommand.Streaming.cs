using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

public sealed partial class KingbaseCommand
{
    async Task<KingbaseDataReader> ExecuteStreamingCoreAsync(CommandBehavior behavior, CancellationToken caller)
    {
        if (_batch is null) caller.ThrowIfCancellationRequested();
        KingbaseConnection connection; KingbaseTransaction? transaction; string text; int timeout;
        CancellationTokenSource cancel; PgPreparedStatement? prepared; long preparedGeneration;
        KingbaseBatchCommand[]? batchCommands;
        bool binaryResults;
        lock (_sync)
        {
            EnsureEditable();
            batchCommands = _batch?.BatchCommands.Snapshot();
            if (batchCommands is not null)
            {
                _batch!.FailedCommandIndex = null;
                foreach (var item in batchCommands) { item.ExecutionStatus = KingbaseBatchCommandStatus.NotExecuted; item.Affected = -1; }
            }
            caller.ThrowIfCancellationRequested();
            const CommandBehavior known = CommandBehavior.SingleResult | CommandBehavior.KeyInfo | CommandBehavior.SingleRow |
                CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection;
            if ((behavior & ~known) != 0) throw new ArgumentOutOfRangeException(nameof(behavior));
            if (batchCommands is null)
            {
                if (_type is not (CommandType.Text or CommandType.StoredProcedure or CommandType.TableDirect))
                    throw new NotSupportedException("Only Text, StoredProcedure and TableDirect commands are implemented.");
                if (string.IsNullOrWhiteSpace(_text)) throw new InvalidOperationException("Kingbase CommandText is empty.");
            }
            else if (batchCommands.Length == 0) throw new InvalidOperationException("The Kingbase batch has no commands.");
            connection = _connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
            transaction = _transaction;
            text = _type switch
            {
                CommandType.StoredProcedure => RoutineSql(_text, _parameters, _procedureCall),
                CommandType.TableDirect => TableSql(_text, _parameters),
                _ => _text
            };
            timeout = _timeout ?? connection.DefaultCommandTimeout;
            prepared = _prepared; preparedGeneration = _preparedGeneration;
            binaryResults = _binaryResults;
            cancel = new CancellationTokenSource(); _cancel = cancel; _executing = true;
        }
        var execution = new KingbaseReaderExecution(this, connection, cancel, caller, timeout, behavior);
        try
        {
            var (session, generation) = connection.BeginExecution(this, cancel, transaction);
            execution.Attach(session, generation);
            if (batchCommands is not null)
                await execution.StartBatchAsync(_batch!, batchCommands, transaction).ConfigureAwait(false);
            else
            {
            await session.ValidateTargetRoleAsync(caller).ConfigureAwait(false);
            if (RequiresPgMetadata && session.Identity.EffectiveMode != KingbaseCompatibilityMode.PostgreSql)
                throw new NotSupportedException("PG-generated commands require PostgreSql compatibility mode.");
            var queries = session.Queries;
            bool? conforming = queries.Parameters.TryGetValue("standard_conforming_strings", out var status)
                ? status switch { "on" => true, "off" => false, _ => null } : null;
            var routine = _type == CommandType.StoredProcedure;
            var bindings = PgParameterBindings.Create(text, _parameters, session.Catalog, session.Identity.EffectiveMode, conforming,
            routine ? _parameters.Cast<KingbaseParameter>().Where(p => p.Direction is ParameterDirection.Input or ParameterDirection.InputOutput && !(p.Direction == ParameterDirection.Input && p.UseDefault)) : null, routine,
            allowMultipleStatements: _type == CommandType.Text);
            if (bindings.IsMultiStatement)
            {
                lock (_sync) _prepared = null;
                var internalBatch = new KingbaseBatch(connection, transaction);
                var steps = new KingbaseBatchCommand[bindings.Statements.Count];
                for (var i = 0; i < steps.Length; i++)
                {
                    var step = internalBatch.CreateBatchCommand();
                    step.CommandText = bindings.Statements[i];
                    step.CommandType = CommandType.Text;
                    foreach (KingbaseParameter parameter in _parameters) step.Parameters.Add(parameter.Snapshot());
                    steps[i] = step;
                }
                await execution.StartBatchAsync(internalBatch, steps, transaction, allowUnusedParameters: true).ConfigureAwait(false);
            }
            else
            {
                IReadOnlyList<short>? resultFormats = null;
                if (binaryResults)
                {
                    if (bindings.Parameters.Any(p => p.Value is PgParameterInput))
                        throw new NotSupportedException("BinaryResults with streaming input parameters is not implemented.");
                    var described = await queries.DescribeAsync(bindings.Sql, session.Catalog,
                        bindings.Parameters.Select(p => p.TypeOid).ToArray(), caller).ConfigureAwait(false);
                    if (described.Count == 1 && described[0].Columns.Count > 0)
                    {
                        var dateStyle = queries.Parameters.TryGetValue("DateStyle", out var style) ? style : null;
                        var intervalStyle = queries.Parameters.TryGetValue("IntervalStyle", out var interval) ? interval : null;
                        var candidate = described[0].Columns.Select(column =>
                            (short)(PgBinaryResultCodecs.Supports(session.Catalog, column.TypeOid, dateStyle, intervalStyle) ? 1 : 0)).ToArray();
                        if (candidate.Any(format => format == 1)) resultFormats = candidate;
                    }
                }
                var usePrepared = !binaryResults && prepared is not null && prepared.IsValid && ReferenceEquals(prepared.Owner, queries) &&
                    preparedGeneration == generation && prepared.Sql == bindings.Sql && prepared.LexicalStatus == status &&
                    prepared.TypeOids.SequenceEqual(bindings.Parameters.Select(p => p.TypeOid));
                if (!usePrepared) lock (_sync) _prepared = null;
                await execution.StartAsync(bindings, usePrepared ? prepared : null, statement =>
                {
                    lock (_sync) if (!_disposed) { _prepared = statement; _preparedGeneration = generation; }
                }, resultFormats).ConfigureAwait(false);
            }
            }
            var reader = new KingbaseDataReader(execution, session.Catalog, behavior,
                r => connection.ReleaseReader(r, session, generation, (behavior & CommandBehavior.CloseConnection) != 0));
            execution.Publish(reader);
            lock (_sync) if (ReferenceEquals(_cancel, cancel)) _streamingPublished = true;
            return reader;
        }
        catch (Exception error) { throw execution.FailStart(error); }
    }

    internal void ReleaseStreamingExecution(CancellationTokenSource cancel)
    {
        lock (_sync)
            if (ReferenceEquals(_cancel, cancel)) { _cancel = null; _executing = false; _streamingPublished = false; }
    }
}
