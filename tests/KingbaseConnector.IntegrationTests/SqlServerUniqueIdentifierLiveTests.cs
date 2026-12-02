using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E118 LIVE: SQL Server's uniqueidentifier reads as a Guid and travels through binary COPY.</summary>
public sealed class SqlServerUniqueIdentifierLiveTests
{
    static readonly Guid Value = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");

    [LiveTheory(true)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task NativeUniqueIdentifierReadsAsGuidAndCopies(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        await using var connection = new KingbaseConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        using (var command = new KingbaseCommand("SELECT '6f9619ff-8b86-d011-b42d-00c04fc964ff'::sys.uniqueidentifier", connection))
        using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(Value, reader.GetGuid(0));
            Assert.Equal(typeof(Guid), reader.GetFieldType(0));
        }
        using (var command = new KingbaseCommand("SELECT :p", connection))
        {
            command.Parameters.Add(new KingbaseParameter("p", Value) { KingbaseDbType = KingbaseDbType.SqlServerUniqueIdentifier });
            Assert.Equal(Value, await command.ExecuteScalarAsync(token));
        }
        await using (var create = new KingbaseCommand("CREATE TEMPORARY TABLE kb_native_uid(u sys.uniqueidentifier)", connection))
            await create.ExecuteNonQueryAsync(token);
        await using (var import = await connection.BeginBinaryImportAsync(
            "COPY kb_native_uid(u) FROM STDIN (FORMAT binary)", [KingbaseDbType.SqlServerUniqueIdentifier], token))
        {
            await import.WriteRowAsync([Value], token);
            await import.WriteRowAsync([null], token);
            Assert.Equal(2UL, await import.CompleteAsync(token));
        }
        await using var export = await connection.BeginBinaryExportAsync(
            "COPY (SELECT u FROM kb_native_uid) TO STDOUT (FORMAT binary)", [KingbaseDbType.SqlServerUniqueIdentifier], token);
        var row = await export.ReadRowAsync(token);
        Assert.NotNull(row);
        Assert.Equal(Value, row![0]);
        var empty = await export.ReadRowAsync(token);
        Assert.NotNull(empty);
        Assert.Equal(DBNull.Value, empty![0]);
        Assert.Null(await export.ReadRowAsync(token));
    });
}
