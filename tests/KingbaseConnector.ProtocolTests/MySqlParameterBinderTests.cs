using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E149: MySQL text-command parameter literal formatting and placeholder binding.</summary>
public sealed class MySqlParameterBinderTests
{
    [Fact]
    public void FormatsLiteralsWithMySqlEscapingAndNumericForms()
    {
        Assert.Equal("NULL", PgMySqlParameterBinder.Format(null));
        Assert.Equal("NULL", PgMySqlParameterBinder.Format(DBNull.Value));
        Assert.Equal("'O\\'Reilly\\\\path\\n\\r\\0\\Z'", PgMySqlParameterBinder.Format("O'Reilly\\path\n\r\0\u001a"));
        Assert.Equal("X'00ff80'", PgMySqlParameterBinder.Format(new byte[] { 0, 255, 128 }));
        Assert.Equal("1", PgMySqlParameterBinder.Format(true));
        Assert.Equal("0", PgMySqlParameterBinder.Format(false));
        Assert.Equal("12.5", PgMySqlParameterBinder.Format(12.5m));
        Assert.Equal("-7", PgMySqlParameterBinder.Format(-7));
        Assert.Equal("18446744073709551615", PgMySqlParameterBinder.Format(ulong.MaxValue));
        Assert.Equal("'2024-02-03 04:05:06.000000'", PgMySqlParameterBinder.Format(new DateTime(2024, 2, 3, 4, 5, 6)));
        Assert.Equal("'-01:02:03.5'", PgMySqlParameterBinder.Format(-new TimeSpan(0, 1, 2, 3, 500)));
        Assert.Equal("'01234567-89ab-cdef-0123-456789abcdef'", PgMySqlParameterBinder.Format(Guid.Parse("01234567-89AB-CDEF-0123-456789ABCDEF")));
    }

    [Fact]
    public void BindsQuestionAndNamedPlaceholdersButSkipsQuotedTextAndComments()
    {
        var parameters = new KingbaseParameterCollection
        {
            new KingbaseParameter("b", "x"),
            new KingbaseParameter("a", 5)
        };
        var sql = PgMySqlParameterBinder.Bind(
            "SELECT :A, ':skip', ? /* :skip */ -- :skip\n, \"?\", `?`", parameters);
        Assert.Equal("SELECT 5, ':skip', 'x' /* :skip */ -- :skip\n, \"?\", `?`", sql);
    }

    [Fact]
    public void RejectsMissingUnusedAndDuplicateParameters()
    {
        Assert.Throws<InvalidOperationException>(() => PgMySqlParameterBinder.Bind("SELECT :missing",
            new KingbaseParameterCollection { new KingbaseParameter("a", 1) }));
        Assert.Throws<InvalidOperationException>(() => PgMySqlParameterBinder.Bind("SELECT 1",
            new KingbaseParameterCollection { new KingbaseParameter("a", 1) }));
        Assert.Throws<InvalidOperationException>(() => PgMySqlParameterBinder.Bind("SELECT ?, ?",
            new KingbaseParameterCollection { new KingbaseParameter("a", 1) }));
        Assert.Throws<ArgumentException>(() => new KingbaseParameterCollection
        { new KingbaseParameter("a", 1), new KingbaseParameter("A", 2) });
        Assert.Throws<InvalidOperationException>(() => PgMySqlParameterBinder.Bind("SELECT /* unterminated",
            new KingbaseParameterCollection { new KingbaseParameter("a", 1) }));
        Assert.Equal("SELECT 1", PgMySqlParameterBinder.Bind("SELECT 1", new KingbaseParameterCollection()));
    }

    [Fact]
    public void PreparePlaceholdersRewritesNamedAndPositionalTokensButKeepsQuotedQuestionMarks()
    {
        var parameters = new KingbaseParameterCollection
        {
            new KingbaseParameter("a", 1),
            new KingbaseParameter("b", 2)
        };
        Assert.Equal("SELECT ?, ? + ?, '?', `?`", PgMySqlParameterBinder.PreparePlaceholders(
            "SELECT :a, ? + :b, '?', `?`", parameters));
        Assert.Throws<InvalidOperationException>(() => PgMySqlParameterBinder.PreparePlaceholders(
            "SELECT :missing", new KingbaseParameterCollection { new KingbaseParameter("a", 1) }));
    }

    [Fact]
    public void PrepareReturnsParametersInPlaceholderOrderIncludingDuplicates()
    {
        var a = new KingbaseParameter("a", 1);
        var b = new KingbaseParameter("b", 2);
        var prepared = PgMySqlParameterBinder.Prepare("SELECT :b, :a, ?, :b", new KingbaseParameterCollection { a, b });
        Assert.Equal("SELECT ?, ?, ?, ?", prepared.Sql);
        Assert.Equal(new[] { b, a, a, b }, prepared.Parameters);
    }
}
