using System.Data;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>A command submitted to a DataSource-level multiplexed execution batch.</summary>
public sealed class KingbaseMultiplexedCommand
{
    public KingbaseMultiplexedCommand() { }
    public KingbaseMultiplexedCommand(string commandText) => CommandText = commandText;
    public string CommandText { get; set; } = "";
    public CommandType CommandType { get; set; } = CommandType.Text;
    public int CommandTimeout { get; set; }
    public KingbaseParameterCollection Parameters { get; } = new();
}

/// <summary>A fully buffered result returned by a multiplexed execution batch.</summary>
public sealed class KingbaseMultiplexedResult
{
    internal KingbaseMultiplexedResult(int recordsAffected, IReadOnlyList<string> columnNames, IReadOnlyList<object?[]> rows)
    {
        RecordsAffected = recordsAffected; ColumnNames = columnNames; Rows = rows;
    }
    public int RecordsAffected { get; }
    public IReadOnlyList<string> ColumnNames { get; }
    public IReadOnlyList<object?[]> Rows { get; }
    public object? Scalar => Rows.Count != 0 && Rows[0].Length != 0 ? Rows[0][0] : null;
}

public sealed partial class KingbaseDataSource
{
    /// <summary>
    /// Executes commands concurrently using independent physical connections leased from this DataSource.
    /// Results preserve input order; no session is shared between commands.
    /// </summary>
    public async Task<IReadOnlyList<KingbaseMultiplexedResult>> ExecuteMultiplexedAsync(
        IReadOnlyList<KingbaseMultiplexedCommand> commands, int maxConcurrency = 0, CancellationToken cancellationToken = default)
    {
        if (commands is null) throw new ArgumentNullException(nameof(commands));
        if (maxConcurrency < 0) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        EnsureAvailable();
        cancellationToken.ThrowIfCancellationRequested();
        if (commands.Count == 0) return Array.Empty<KingbaseMultiplexedResult>();
        var settings = new KingbaseConnectionStringBuilder(_configuration);
        var limit = maxConcurrency == 0 ? (settings.Pooling ? Math.Max(1, settings.MaxPoolSize) : commands.Count) : maxConcurrency;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(limit, limit);
        foreach (var command in commands)
            if (command is null) throw new ArgumentException("A multiplexed command cannot be null.", nameof(commands));
        var tasks = new Task<KingbaseMultiplexedResult>[commands.Count];
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            tasks[i] = ExecuteOneAsync(command, gate, linked.Token);
        }
        try
        {
            return await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            linked.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    async Task<KingbaseMultiplexedResult> ExecuteOneAsync(KingbaseMultiplexedCommand command, SemaphoreSlim gate, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(token).ConfigureAwait(false);
            using var sql = new KingbaseCommand(command.CommandText, connection)
            {
                CommandType = command.CommandType,
                CommandTimeout = command.CommandTimeout
            };
            foreach (var parameter in command.Parameters.Cast<KingbaseParameter>()) sql.Parameters.Add(parameter.Snapshot());
            using var reader = await sql.ExecuteReaderAsync(CommandBehavior.Default, token).ConfigureAwait(false);
            var names = new string[reader.FieldCount];
            for (var i = 0; i < names.Length; i++) names[i] = reader.GetName(i);
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = await reader.IsDBNullAsync(i, token).ConfigureAwait(false) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return new KingbaseMultiplexedResult(reader.RecordsAffected, names, rows);
        }
        finally { gate.Release(); }
    }
}
