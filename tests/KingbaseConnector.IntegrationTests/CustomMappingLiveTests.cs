using System.Data;
using KingbaseConnector;

namespace KingbaseConnector.IntegrationTests;

public sealed class CustomMappingLiveTests
{
    public readonly record struct WrappedInt(int Value);

    sealed class WrappedIntTranslator : IKingbaseNameTranslator
    {
        public string TranslateTypeName(string clrName) => clrName == nameof(WrappedInt) ? "pg_catalog.int4" : clrName;
        public string TranslateMemberName(string clrName) => clrName;
    }

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ExplicitTypeMappingAndNameTranslationRoundTrip(KingbaseCompatibilityMode mode) => LiveProfile.Run(mode, async (settings, token) =>
    {
        var builder = new KingbaseDataSourceBuilder(settings.ConnectionString) { NameTranslator = new WrappedIntTranslator() };
        builder.TypeMappings.Add<WrappedInt>(null, value => value.Value, value => new WrappedInt((int)value!));
        using var dataSource = builder.Build();
        await using var connection = await dataSource.OpenConnectionAsync(token);
        using var command = new KingbaseCommand("SELECT CAST(:p AS pg_catalog.int4)", connection);
        command.Parameters.Add(new KingbaseParameter("p", new WrappedInt(42)));
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(new WrappedInt(42), reader.GetValue(0));
            Assert.Equal(new WrappedInt(42), reader.GetFieldValue<WrappedInt>(0));
            Assert.Equal(42, reader.GetFieldValue<int>(0));
            Assert.False(await reader.ReadAsync(token));
        }
        using var batch = new KingbaseBatch(connection);
        var item = new KingbaseBatchCommand("SELECT CAST(:p AS pg_catalog.int4)");
        item.Parameters.Add(new KingbaseParameter("p", new WrappedInt(7)));
        batch.BatchCommands.Add(item);
        await using (var reader = await batch.ExecuteReaderAsync(token))
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(new WrappedInt(7), reader.GetFieldValue<WrappedInt>(0));
        }
    });
}
