using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

public sealed class FullTextBinaryLiveTests
{
    [LiveFact(writes: true)]
    public Task PgFullTextBinaryResultsAndCopyRoundTrip() => LiveProfile.RunPg(async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using (var command = new KingbaseCommand(
            "SELECT 'fat:1A,3B cat:2'::pg_catalog.tsvector, 'fat & (cat | sat)'::pg_catalog.tsquery", connection) { BinaryResults = true })
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("'cat':2 'fat':1A,3B", reader.GetString(0));
            Assert.Equal("'fat' & ( 'cat' | 'sat' )", reader.GetString(1));
        }
        using (var create = new KingbaseCommand(
            "CREATE TEMPORARY TABLE kb_fulltext_copy (v pg_catalog.tsvector, q pg_catalog.tsquery)", connection))
            await create.ExecuteNonQueryAsync(token);
        var types = new[] { "pg_catalog.tsvector", "pg_catalog.tsquery" };
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_fulltext_copy FROM STDIN (FORMAT BINARY)", types, token))
        {
            await input.WriteRowAsync(["'cat':2 'fat':1A,3B", "'fat' & ( 'cat' | 'sat' )"], token);
            Assert.Equal(1UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_fulltext_copy TO STDOUT (FORMAT BINARY)", types, token);
        var row = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        Assert.Equal("'cat':2 'fat':1A,3B", row[0]);
        Assert.Equal("'fat' & ( 'cat' | 'sat' )", row[1]);
    });
}
