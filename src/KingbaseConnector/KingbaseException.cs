using System.Data.Common;
using KingbaseConnector.Protocol;
namespace KingbaseConnector;
public sealed class KingbaseException : DbException
{
    readonly PgServerError _error;
    internal KingbaseException(PgServerError error, KingbaseBatchCommand? batchCommand = null) : base($"Kingbase server error (SQLSTATE {error.SqlState}).") { _error = error; BatchCommand = batchCommand; }
#if NET6_0_OR_GREATER
    protected override DbBatchCommand? DbBatchCommand => BatchCommand;
    public new KingbaseBatchCommand? BatchCommand { get; }
#else
    public KingbaseBatchCommand? BatchCommand { get; }
#endif
#if NET8_0_OR_GREATER
    public override string SqlState => _error.SqlState;
#else
    public string SqlState => _error.SqlState;
#endif
#if NET8_0_OR_GREATER
    /// <summary>True when the failure is a connection, resource, shutdown, serialization or deadlock class that a retry strategy may repeat.</summary>
    public override bool IsTransient => IsTransientState(_error.SqlState);
#else
    /// <summary>True when the failure is a connection, resource, shutdown, serialization or deadlock class that a retry strategy may repeat.</summary>
    public bool IsTransient => IsTransientState(_error.SqlState);
#endif
    /// <summary>Raw server text. Treat as sensitive and avoid including it in logs.</summary>
    public string MessageText => _error.MessageText;
    /// <summary>Raw server detail, when supplied.</summary>
    public string? Detail => _error.Detail;
    /// <summary>Raw server hint, when supplied.</summary>
    public string? Hint => _error.Hint;

    /// <summary>Retryable SQLSTATE classes: 08 (connection), 53 (resources), 57P01-57P04 (shutdown), 40001/40P01 and 58030.</summary>
    internal static bool IsTransientState(string? sqlState) => sqlState is not null && sqlState.Length == 5 &&
        (sqlState.StartsWith("08", StringComparison.Ordinal) ||
            sqlState is "40001" or "40P01" or "53000" or "53100" or "53200" or "53300" or "57P01" or "57P02" or "57P03" or "57P04" or "58030");
}
