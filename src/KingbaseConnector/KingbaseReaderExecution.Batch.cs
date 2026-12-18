using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

internal sealed partial class KingbaseReaderExecution
{
    KingbaseBatch? _batch;
    KingbaseBatchCommand[]? _batchCommands;
    KingbaseTransaction? _transaction;
    int _batchIndex = -1;
    long _batchWrites;
    bool _resultError;
    bool _acknowledgmentError;
    bool _allowUnusedBatchParameters;
    bool HasMoreBatchItems => _batchCommands is not null && _batchIndex + 1 < _batchCommands.Length;

    internal async Task StartBatchAsync(KingbaseBatch batch, KingbaseBatchCommand[] commands, KingbaseTransaction? transaction,
        bool allowUnusedParameters = false)
    {
        _batch = batch; _batchCommands = commands; _transaction = transaction; _allowUnusedBatchParameters = allowUnusedParameters;
        _caller.ThrowIfCancellationRequested();
        using var startAbort = _caller.CanBeCanceled ? _caller.Register(Abort) : default;
        await StartNextBatchItemAsync(_token).ConfigureAwait(false); _header = DecorateHeader(_rows!.Header);
        if (_connection.HasCallbackFailure(_session!, _generation))
        { await DrainAsync().ConfigureAwait(false); ThrowCallbacks(); }
        CheckCancellation(CancellationToken.None);
    }
    async Task StartNextBatchItemAsync(CancellationToken token)
    {
        try { await StartNextBatchItemCoreAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (StatementDeadlineElapsed && !_caller.IsCancellationRequested && !_cancel.IsCancellationRequested)
        { _failed = true; throw new TimeoutException("The Kingbase batch deadline elapsed before the next statement completed."); }
        catch { _failed = true; throw; }
    }
    async Task StartNextBatchItemCoreAsync(CancellationToken token)
    {
        _token.ThrowIfCancellationRequested();
        CheckStatementDeadline();
        _connection.ValidateReaderOwner(_command, _session!, _generation, _reader);
        using var start = CancellationTokenSource.CreateLinkedTokenSource(token, _token, _caller);
        token = start.Token;
        lock (_terminal)
        {
            if (_failed || Volatile.Read(ref _finished) != 0) throw new InvalidOperationException("The streaming batch has terminated.");
            _connection.ValidateReaderOwner(_command, _session!, _generation, _reader);
            _batchIndex++; _batch!.FailedCommandIndex = _batchIndex; _acknowledged = false; _rows = null; _bindings = null;
            _capturedFirstRow = null; _capturedFirstRowPending = false; _servingCapturedRow = false;
            _batchWrites = _queries!.ExecutionWriteAttempts;
        }
        token.ThrowIfCancellationRequested(); ValidateSession();
        var command = _batchCommands![_batchIndex];
        if (command.RequiresPgMetadata && _session!.Identity.EffectiveMode != KingbaseCompatibilityMode.PostgreSql)
            throw new NotSupportedException("PG-generated commands require PostgreSql compatibility mode.");
        if (_transaction is not null && !_connection.OwnsTransaction(_transaction)) throw new InvalidOperationException("The batch transaction is no longer active on this connection.");
        if (command.CommandType is not (CommandType.Text or CommandType.StoredProcedure or CommandType.TableDirect))
            throw new NotSupportedException("Only Text, StoredProcedure and TableDirect batch commands are implemented.");
        if (string.IsNullOrWhiteSpace(command.CommandText)) throw new InvalidOperationException("Kingbase batch CommandText is empty.");
        var routine = command.CommandType == CommandType.StoredProcedure;
        var retried = false;
        while (true)
        {
            _queries.Parameters.TryGetValue("standard_conforming_strings", out var status);
            bool? conforming = status switch { "on" => true, "off" => false, _ => null };
            var commandText = command.CommandType switch
            {
                CommandType.StoredProcedure => KingbaseCommand.RoutineSql(command.CommandText, command.Parameters, command.ProcedureCall),
                CommandType.TableDirect => KingbaseCommand.TableSql(command.CommandText, command.Parameters),
                _ => command.CommandText
            };
            var bindings = PgParameterBindings.Create(commandText, command.Parameters, _session!.Catalog, _session.Identity.EffectiveMode, conforming,
            routine ? command.Parameters.Cast<KingbaseParameter>().Where(p => p.Direction is ParameterDirection.Input or ParameterDirection.InputOutput && !(p.Direction == ParameterDirection.Input && p.UseDefault)) : null, routine,
            allowUnusedParameters: _allowUnusedBatchParameters);
            _bindings = bindings;
            var binaryResults = command.BinaryResults;
            if (binaryResults && (command.CommandType != CommandType.Text || bindings.IsMultiStatement))
                throw new NotSupportedException("Batch BinaryResults supports single-statement Text commands.");
            if (binaryResults && bindings.Parameters.Any(p => p.Value is PgParameterInput))
                throw new NotSupportedException("Batch BinaryResults with streaming input parameters is not implemented.");
            var statement = command.Prepared;
            var usePrepared = !binaryResults && statement is not null && statement.IsValid && ReferenceEquals(statement.Owner, _queries) &&
                command.PreparedGeneration == _generation && statement.Sql == bindings.Sql && statement.LexicalStatus == status &&
                statement.TypeOids.SequenceEqual(bindings.Parameters.Select(p => p.TypeOid));
            if (!usePrepared) command.Prepared = null;
            // Each batch item carries its own described shape, so KeyInfo is resolved per statement rather than once.
            _metadata = null;
            IReadOnlyList<PgTextResult>? discovery = null;
            try
            {
                if ((_behavior & CommandBehavior.KeyInfo) != 0)
                {
                    discovery = await _queries.DescribeAsync(bindings.Sql, _session.Catalog,
                        bindings.Parameters.Select(p => p.TypeOid).ToArray(), token, _caller).ConfigureAwait(false);
                    _metadata = await KingbaseCommand.EnrichMetadataCoreAsync(_session, discovery, bindings.Sql, token).ConfigureAwait(false);
                }
                IReadOnlyList<short>? resultFormats = null;
                if (binaryResults)
                {
                    var described = discovery ?? await _queries.DescribeAsync(bindings.Sql, _session.Catalog,
                        bindings.Parameters.Select(p => p.TypeOid).ToArray(), token, _caller).ConfigureAwait(false);
                    if (described.Count == 1 && described[0].Columns.Count > 0)
                    {
                        var dateStyle = _queries.Parameters.TryGetValue("DateStyle", out var style) ? style : null;
                        var intervalStyle = _queries.Parameters.TryGetValue("IntervalStyle", out var interval) ? interval : null;
                        var candidate = described[0].Columns.Select(column =>
                            (short)(PgBinaryResultCodecs.Supports(_session.Catalog, column.TypeOid, dateStyle, intervalStyle) ? 1 : 0)).ToArray();
                        if (candidate.Any(format => format == 1)) resultFormats = candidate;
                    }
                }
                _rows = await _queries.BeginRowsAsync(bindings.Sql, _session.Catalog, bindings.Parameters, token, ValidateSession, usePrepared ? statement : null,
                    prepared => { lock (_command.SyncRoot) if (Volatile.Read(ref _finished) == 0) { command.Prepared = prepared; command.PreparedGeneration = _generation; } },
                    CheckStatementDeadline, _caller, resultFormats).ConfigureAwait(false);
                break;
            }
            catch (PgQueryException error) when (!retried && routine && !command.ProcedureCall && error.ServerError.SqlState == "42809")
            {
                command.ProcedureCall = true;
                command.Prepared = null;
                retried = true;
            }
        }
        if (_metadata is not null) PgColumnMetadata.VerifyStable(_metadata, [DecorateHeader(_rows.Header)]);
        if (routine && KingbaseCommand.HasOutputParameters(command.Parameters))
        {
            await ValidateHeaderAsync().ConfigureAwait(false);
            await CaptureFirstRowAsync(command.Parameters, token).ConfigureAwait(false);
            if (_rows.IsSynchronized) AcknowledgeCurrent();
        }
        else
        {
            if (_rows.IsSynchronized) AcknowledgeCurrent();
            await ValidateHeaderAsync().ConfigureAwait(false);
        }
    }
    async Task ValidateHeaderAsync()
    {
        var codecs = new PgTextCodecs(_session!.Catalog);
        try
        {
            foreach (var column in _rows!.Header.Columns)
            {
                _ = codecs.GetFieldType(column.TypeOid);
                if (column.TypeSize != _session.Catalog.ByOid[column.TypeOid].Size)
                    throw new NotSupportedException("PG result type size does not match its catalog.");
            }
        }
        catch (NotSupportedException)
        { _resultError = true; await DrainCurrentBoundedAsync().ConfigureAwait(false); throw; }
    }
    void AcknowledgeCurrent()
    {
        lock (_terminal) AcknowledgeCurrentOwned();
    }
    void AcknowledgeCurrentOwned(bool observe = true)
    {
        if (_acknowledged || Volatile.Read(ref _finished) != 0) return;
        if (_rows?.IsSynchronized != true) return;
        _acknowledged = true;
        if (_batchCommands is not null)
        {
            _batchCommands[_batchIndex].ExecutionStatus = KingbaseBatchCommandStatus.Succeeded;
        }
        try
        {
            var affected = KingbaseDataReader.AffectedCount(_rows.Header.CommandTag);
            if (_batchCommands is not null) _batchCommands[_batchIndex].Affected = affected ?? -1;
            if (affected is { } count) _recordsAffected = _recordsAffected < 0 ? count : checked(_recordsAffected + count);
            if (observe) Observe();
        }
        catch { _acknowledgmentError = true; _failed = true; throw; }
    }
    async Task DrainAllCoreAsync(CancellationToken token)
    {
        while (true)
        {
            await _rows!.DrainAsync(token).ConfigureAwait(false); AcknowledgeCurrent();
            if (!HasMoreBatchItems) break;
            if (_cleaning && (_token.IsCancellationRequested || !_connection.OwnsReaderExecution(_command, _session!, _generation, _reader)))
            { RecordBatchFailure(); if (StatementDeadlineElapsed && !_caller.IsCancellationRequested && !_cancel.IsCancellationRequested) CheckStatementDeadline(); return; }
            await StartNextBatchItemAsync(token).ConfigureAwait(false);
        }
        lock (_terminal) if (_batch is not null && !_failed && Volatile.Read(ref _finished) == 0) _batch.FailedCommandIndex = null;
    }
    async Task DrainCurrentBoundedAsync()
    {
        _cleaning = true; _abort.Dispose(); _connection.SuppressReaderCallbacks(_command, _session!, _generation);
        using var cleanup = new CancellationTokenSource(); using var stop = new CancellationTokenSource();
        var timer = KingbaseCommand.WatchDeadline((long)_connection.CleanupTimeout * 1000, System.Diagnostics.Stopwatch.StartNew(), cleanup, stop.Token);
        using var abort = cleanup.Token.Register(Abort);
        try { await _rows!.DrainAsync(cleanup.Token).ConfigureAwait(false); AcknowledgeCurrent(); }
        catch (Exception) when (cleanup.IsCancellationRequested) { throw new TimeoutException("The Kingbase Reader cleanup deadline elapsed; the session was retired."); }
        finally { stop.Cancel(); await timer.ConfigureAwait(false); }
    }
    void RecordBatchFailure()
    {
        lock (_terminal) if (Volatile.Read(ref _finished) == 0) RecordBatchFailureOwned();
    }
    void RecordBatchFailureOwned()
    {
        if (_batchCommands is null || _batchIndex < 0) return;
        if (_rows?.IsSynchronized == true && _queries!.CommandRejection is null && _queries.UncertainError is null)
        {
            try { AcknowledgeCurrentOwned(observe: false); } catch { }
            if (_acknowledged && !HasMoreBatchItems && !_resultError && !_acknowledgmentError)
            { _batch!.FailedCommandIndex = null; return; }
        }
        if (_callbackFailed && _acknowledged && !HasMoreBatchItems) return;
        _batch!.FailedCommandIndex = _acknowledged && HasMoreBatchItems && (_token.IsCancellationRequested || StatementDeadlineElapsed ||
            !_connection.OwnsReaderExecution(_command, _session!, _generation, _reader)) ? _batchIndex + 1 : _batchIndex;
        var command = _batchCommands[_batchIndex];
        if (command.ExecutionStatus != KingbaseBatchCommandStatus.NotExecuted) return;
        command.ExecutionStatus = _queries!.ExecutionWriteAttempts != _batchWrites && (_session?.IsUsable != true || _queries.UncertainError is not null) &&
            !(_rows?.IsSynchronized == true && _queries.CommandRejection is not null)
            ? KingbaseBatchCommandStatus.OutcomeUnknown : KingbaseBatchCommandStatus.Failed;
    }
    bool StatementDeadlineElapsed => (_timeout != 0 && _elapsed.ElapsedMilliseconds >= (long)_timeout * 1000) ||
        (_command.SharedDeadline is { } shared && shared.Elapsed.ElapsedMilliseconds >= shared.Budget);
    void CheckStatementDeadline()
    { if (StatementDeadlineElapsed) throw new TimeoutException("The Kingbase batch deadline elapsed before the next statement was sent."); }
}
