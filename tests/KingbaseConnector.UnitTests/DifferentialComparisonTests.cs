using KingbaseConnector.Tests.Differential;

namespace KingbaseConnector.UnitTests;

public sealed class DifferentialComparisonTests
{
    [Fact]
    public void EquivalentResponsesNormalizeProviderTypeNames()
    {
        var official = Response(Case(true, Column("n", "integer"), [Value("1")]));
        var ours = Response(Case(true, Column("n", "int4"), [Value("1")]));
        var comparison = DifferentialComparer.Compare(official, ours);
        Assert.True(comparison.Equivalent);
        Assert.Equal("No differences.", comparison.Describe("official", "ours"));
    }

    [Fact]
    public void ValueAndSqlStateDifferencesAreReported()
    {
        var official = Response(
            Case(true, Column("n", "integer"), [Value("1")]),
            Case(false, sqlState: "22012"));
        var ours = Response(
            Case(true, Column("n", "integer"), [Value("2")]),
            Case(false, sqlState: "22003"));
        var comparison = DifferentialComparer.Compare(official, ours);
        Assert.False(comparison.Equivalent);
        Assert.Contains(comparison.Differences, diff => diff.CaseId == "a" && diff.Kind == DifferentialDiffKind.Value);
        Assert.Contains(comparison.Differences, diff => diff.CaseId == "b" && diff.Kind == DifferentialDiffKind.SqlState);
    }

    [Fact]
    public void MetadataShapeAndMissingCasesAreReported()
    {
        var officialCase = Case(true, Column("n", "integer"), [Value("1")]);
        officialCase.Results[0].Rows.Add([new DifferentialValue { Value = "2" }]);
        var official = Response(officialCase);
        var ours = Response(Case(true, Column("other", "text"), [Value("1")]));
        var comparison = DifferentialComparer.Compare(official, ours);
        Assert.Contains(comparison.Differences, diff => diff.Kind == DifferentialDiffKind.ColumnName);
        Assert.Contains(comparison.Differences, diff => diff.Kind == DifferentialDiffKind.DataTypeName);
        Assert.Contains(comparison.Differences, diff => diff.Kind == DifferentialDiffKind.RowCount);

        var missing = DifferentialComparer.Compare(official, new DifferentialResponse { Driver = "ours" });
        Assert.Contains(missing.Differences, diff => diff.Kind == DifferentialDiffKind.CaseMissing);
    }

    [Fact]
    public void OpenErrorsAreComparedBySqlStateAndType()
    {
        var left = new DifferentialResponse { Driver = "official", OpenSqlState = "28P01", OpenErrorType = "KdbndpException" };
        var right = new DifferentialResponse { Driver = "ours", OpenSqlState = "28P01", OpenErrorType = "KingbaseException" };
        var mismatch = DifferentialComparer.Compare(left, right);
        Assert.Contains(mismatch.Differences, diff => diff.Kind == DifferentialDiffKind.OpenError);
        var same = DifferentialComparer.Compare(left, new DifferentialResponse { Driver = "ours", OpenSqlState = "28P01", OpenErrorType = "KdbndpException" });
        Assert.True(same.Equivalent);
    }

    [Theory]
    [InlineData("integer", "int4")]
    [InlineData("smallint", "int2")]
    [InlineData("bigint", "int8")]
    [InlineData("boolean", "bool")]
    [InlineData("character varying", "varchar")]
    [InlineData("character", "bpchar")]
    [InlineData("timestamp without time zone", "timestamp")]
    [InlineData("timestamp with time zone", "timestamptz")]
    [InlineData("pg_catalog.numeric", "numeric")]
    [InlineData("numeric(10, 2)", "numeric")]
    [InlineData("double precision", "float8")]
    public void DataTypeSynonymsNormalize(string left, string right) =>
        Assert.Equal(DifferentialComparer.NormalizeDataTypeName(right), DifferentialComparer.NormalizeDataTypeName(left));

    static DifferentialResponse Response(params DifferentialCaseResult[] cases) =>
        new() { Driver = "test", Cases = cases.ToList() };

    static DifferentialCaseResult Case(bool success, DifferentialColumn? column = null, string?[]? values = null, string? sqlState = null)
    {
        var result = new DifferentialCaseResult { Id = values is null && sqlState is not null ? "b" : "a", Success = success, SqlState = sqlState };
        if (column is not null)
        {
            var set = new DifferentialResultSet { Columns = [column] };
            if (values is not null)
                set.Rows.Add(values.Select(value => value is null
                    ? new DifferentialValue { IsNull = true }
                    : new DifferentialValue { Value = value }).ToList());
            result.Results.Add(set);
        }
        return result;
    }

    static DifferentialColumn Column(string name, string dataTypeName) =>
        new() { Name = name, ClrType = "System.Int32", DataTypeName = dataTypeName };

    static string? Value(string value) => value;
}
