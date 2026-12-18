using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

public sealed class GeometryBinaryLiveTests
{
    [LiveFact(writes: true)]
    public Task PgGeometryBinaryResultsAndCopyRoundTrip() => LiveProfile.RunPg(async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        var types = new[] { "point", "line", "lseg", "box", "circle", "path", "polygon" };
        var texts = new[] { "(1,2)", "{1,2,3}", "[(1,2),(3,4)]", "(5,6),(1,2)", "<(1,2),3>", "[(1,2),(3,4)]", "((1,2),(3,4),(5,6))" };
        var select = string.Join(", ", types.Select((type, i) => $"CAST('{texts[i]}' AS pg_catalog.{type})"));
        using (var command = new KingbaseCommand("SELECT " + select, connection) { BinaryResults = true })
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            for (var i = 0; i < types.Length; i++) Assert.Equal(texts[i], reader.GetString(i));
            Assert.False(await reader.ReadAsync(token));
        }
        var columns = string.Join(", ", types.Select((type, i) => $"c{i} pg_catalog.{type}"));
        using (var create = new KingbaseCommand("CREATE TEMPORARY TABLE kb_geometry_copy (" + columns + ")", connection))
            await create.ExecuteNonQueryAsync(token);
        var typeNames = types.Select(type => "pg_catalog." + type).ToArray();
        using (var input = await connection.BeginBinaryImportByTypeNameAsync(
            "COPY kb_geometry_copy FROM STDIN (FORMAT BINARY)", typeNames, token))
        {
            await input.WriteRowAsync(texts, token);
            Assert.Equal(1UL, await input.CompleteAsync(token));
        }
        using var output = await connection.BeginBinaryExportByTypeNameAsync(
            "COPY kb_geometry_copy TO STDOUT (FORMAT BINARY)", typeNames, token);
        var row = Assert.IsType<object[]>(await output.ReadRowAsync(token));
        for (var i = 0; i < types.Length; i++) Assert.Equal(texts[i], row[i]);
    });
}
