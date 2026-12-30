using System.Globalization;
using System.Text;

namespace KingbaseConnector.Tests.Differential;

/// <summary>One isolated differential probe run: a connection string and synthetic SQL cases.</summary>
public sealed class DifferentialRequest
{
    public string ConnectionString { get; set; } = "";
    public int CommandTimeout { get; set; } = 30;
    public List<DifferentialCase> Cases { get; set; } = new();
}

public sealed class DifferentialCase
{
    public string Id { get; set; } = "";
    public string Sql { get; set; } = "";
    public List<DifferentialParameter> Parameters { get; set; } = new();
}

public sealed class DifferentialParameter
{
    public string Name { get; set; } = "";
    /// <summary>text, int32, int64, decimal, boolean, double, datetime, bytea or null.</summary>
    public string Kind { get; set; } = "text";
    public string? Value { get; set; }
    /// <summary>Optional System.Data.DbType name, used with the null kind for typed NULLs.</summary>
    public string? DbType { get; set; }
}

public sealed class DifferentialResponse
{
    public string Driver { get; set; } = "";
    public string? OpenSqlState { get; set; }
    public string? OpenErrorType { get; set; }
    public List<DifferentialCaseResult> Cases { get; set; } = new();
}

public sealed class DifferentialCaseResult
{
    public string Id { get; set; } = "";
    public bool Success { get; set; }
    public string? SqlState { get; set; }
    public string? ErrorType { get; set; }
    public List<DifferentialResultSet> Results { get; set; } = new();
}

public sealed class DifferentialResultSet
{
    public List<DifferentialColumn> Columns { get; set; } = new();
    public List<List<DifferentialValue>> Rows { get; set; } = new();
}

public sealed class DifferentialColumn
{
    public string Name { get; set; } = "";
    public string ClrType { get; set; } = "";
    public string DataTypeName { get; set; } = "";
}

public sealed class DifferentialValue
{
    public bool IsNull { get; set; }
    public string Value { get; set; } = "";
    public string ClrType { get; set; } = "";
}

public enum DifferentialDiffKind
{
    OpenError,
    CaseMissing,
    Success,
    SqlState,
    ResultSetCount,
    ColumnCount,
    ColumnName,
    DataTypeName,
    RowCount,
    Value
}

public sealed record DifferentialDiff(string CaseId, DifferentialDiffKind Kind, string Path, string Baseline, string Candidate);

public sealed class DifferentialComparison
{
    internal DifferentialComparison(IReadOnlyList<DifferentialDiff> differences) => Differences = differences;
    public IReadOnlyList<DifferentialDiff> Differences { get; }
    public bool Equivalent => Differences.Count == 0;

    public string Describe(string baselineLabel, string candidateLabel)
    {
        if (Equivalent) return "No differences.";
        var text = new StringBuilder();
        foreach (var diff in Differences)
            text.AppendLine($"{diff.CaseId}: {diff.Kind} at {diff.Path} ({baselineLabel}='{diff.Baseline}', {candidateLabel}='{diff.Candidate}')");
        return text.ToString().TrimEnd();
    }
}

public static class DifferentialComparer
{
    public static DifferentialComparison Compare(DifferentialResponse baseline, DifferentialResponse candidate)
    {
        var differences = new List<DifferentialDiff>();
        if (!SameOpenError(baseline, candidate))
        {
            differences.Add(new DifferentialDiff("<open>", DifferentialDiffKind.OpenError, "open",
                DescribeOpen(baseline), DescribeOpen(candidate)));
            return new DifferentialComparison(differences);
        }
        if (!string.IsNullOrEmpty(baseline.OpenSqlState) || !string.IsNullOrEmpty(baseline.OpenErrorType))
            return new DifferentialComparison(differences);

        var baselineCases = baseline.Cases.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var candidateCases = candidate.Cases.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var expected in baseline.Cases)
        {
            if (!candidateCases.TryGetValue(expected.Id, out var actual))
            {
                differences.Add(new DifferentialDiff(expected.Id, DifferentialDiffKind.CaseMissing, "case", "present", "missing"));
                continue;
            }
            CompareCase(expected, actual, differences);
        }
        foreach (var extra in candidate.Cases)
            if (!baselineCases.ContainsKey(extra.Id))
                differences.Add(new DifferentialDiff(extra.Id, DifferentialDiffKind.CaseMissing, "case", "missing", "present"));
        return new DifferentialComparison(differences);
    }

    static bool SameOpenError(DifferentialResponse baseline, DifferentialResponse candidate) =>
        string.Equals(baseline.OpenSqlState ?? "", candidate.OpenSqlState ?? "", StringComparison.Ordinal) &&
        string.Equals(NormalizeErrorType(baseline.OpenErrorType), NormalizeErrorType(candidate.OpenErrorType), StringComparison.Ordinal);

    static string NormalizeErrorType(string? type) => string.IsNullOrEmpty(type) ? "" : type;

    static string DescribeOpen(DifferentialResponse response) =>
        (response.OpenSqlState ?? "") + "/" + (response.OpenErrorType ?? "");

    static void CompareCase(DifferentialCaseResult baseline, DifferentialCaseResult candidate, List<DifferentialDiff> differences)
    {
        var id = baseline.Id;
        if (baseline.Success != candidate.Success)
        {
            differences.Add(new DifferentialDiff(id, DifferentialDiffKind.Success, "success",
                baseline.Success.ToString(), candidate.Success.ToString()));
            return;
        }
        if (!baseline.Success)
        {
            if (!string.Equals(baseline.SqlState ?? "", candidate.SqlState ?? "", StringComparison.Ordinal))
                differences.Add(new DifferentialDiff(id, DifferentialDiffKind.SqlState, "sqlstate",
                    baseline.SqlState ?? "", candidate.SqlState ?? ""));
            return;
        }
        if (baseline.Results.Count != candidate.Results.Count)
        {
            differences.Add(new DifferentialDiff(id, DifferentialDiffKind.ResultSetCount, "results",
                baseline.Results.Count.ToString(CultureInfo.InvariantCulture), candidate.Results.Count.ToString(CultureInfo.InvariantCulture)));
            return;
        }
        for (var resultIndex = 0; resultIndex < baseline.Results.Count; resultIndex++)
        {
            var expected = baseline.Results[resultIndex];
            var actual = candidate.Results[resultIndex];
            var resultPath = $"results[{resultIndex}]";
            if (expected.Columns.Count != actual.Columns.Count)
            {
                differences.Add(new DifferentialDiff(id, DifferentialDiffKind.ColumnCount, resultPath + ".columns",
                    expected.Columns.Count.ToString(CultureInfo.InvariantCulture), actual.Columns.Count.ToString(CultureInfo.InvariantCulture)));
                continue;
            }
            for (var column = 0; column < expected.Columns.Count; column++)
            {
                var left = expected.Columns[column];
                var right = actual.Columns[column];
                if (!string.Equals(left.Name, right.Name, StringComparison.Ordinal))
                    differences.Add(new DifferentialDiff(id, DifferentialDiffKind.ColumnName, $"{resultPath}.columns[{column}].name", left.Name, right.Name));
                if (!string.Equals(NormalizeDataTypeName(left.DataTypeName), NormalizeDataTypeName(right.DataTypeName), StringComparison.Ordinal))
                    differences.Add(new DifferentialDiff(id, DifferentialDiffKind.DataTypeName, $"{resultPath}.columns[{column}].type",
                        left.DataTypeName, right.DataTypeName));
            }
            if (expected.Rows.Count != actual.Rows.Count)
            {
                differences.Add(new DifferentialDiff(id, DifferentialDiffKind.RowCount, resultPath + ".rows",
                    expected.Rows.Count.ToString(CultureInfo.InvariantCulture), actual.Rows.Count.ToString(CultureInfo.InvariantCulture)));
                continue;
            }
            for (var row = 0; row < expected.Rows.Count; row++)
            {
                if (expected.Rows[row].Count != actual.Rows[row].Count)
                {
                    differences.Add(new DifferentialDiff(id, DifferentialDiffKind.ColumnCount, $"{resultPath}.rows[{row}]",
                        expected.Rows[row].Count.ToString(CultureInfo.InvariantCulture), actual.Rows[row].Count.ToString(CultureInfo.InvariantCulture)));
                    continue;
                }
                for (var column = 0; column < expected.Rows[row].Count; column++)
                {
                    var left = expected.Rows[row][column];
                    var right = actual.Rows[row][column];
                    var same = left.IsNull == right.IsNull && (left.IsNull || string.Equals(left.Value, right.Value, StringComparison.Ordinal));
                    if (!same)
                        differences.Add(new DifferentialDiff(id, DifferentialDiffKind.Value, $"{resultPath}.rows[{row}][{column}]",
                            left.IsNull ? "<null>" : left.Value, right.IsNull ? "<null>" : right.Value));
                }
            }
        }
    }

    internal static string NormalizeDataTypeName(string? name)
    {
        var value = (name ?? "").Trim().ToLowerInvariant();
        var modifier = value.IndexOf('(');
        if (modifier >= 0) value = value.Substring(0, modifier).TrimEnd();
        if (value.StartsWith("pg_catalog.", StringComparison.Ordinal)) value = value.Substring("pg_catalog.".Length);
        if (value.StartsWith("sys.", StringComparison.Ordinal)) value = value.Substring("sys.".Length);
        return value switch
        {
            "smallint" => "int2",
            "integer" or "int" => "int4",
            "bigint" => "int8",
            "boolean" => "bool",
            "real" => "float4",
            "double precision" => "float8",
            "decimal" => "numeric",
            "character varying" => "varchar",
            "character" or "char" => "bpchar",
            "timestamp without time zone" => "timestamp",
            "timestamp with time zone" => "timestamptz",
            "time without time zone" => "time",
            "time with time zone" => "timetz",
            "xml" => "xml",
            _ => value
        };
    }
}
