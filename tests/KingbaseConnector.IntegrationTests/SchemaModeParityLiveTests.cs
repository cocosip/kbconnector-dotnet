using System.Data;

namespace KingbaseConnector.IntegrationTests;

public sealed class SchemaModeParityLiveTests
{
    static readonly string[] Standard = ["MetaDataCollections", "Restrictions", "DataSourceInformation", "DataTypes", "ReservedWords"];
    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Schemata"] = "Schemas", ["PrimaryKey"] = "PrimaryKeys"
    };

    // Bounded filters: the exchange limit is 1,024 rows, and an unrestricted Columns read exceeds it.
    static string?[]? Filters(string name) => name switch
    {
        "Schemas" or "Tables" or "Views" or "Sequences" => [null, "pg_catalog"],
        "Columns" or "PrimaryKeys" or "UniqueKeys" or "ForeignKeys" or "ForeignKeyColumns"
            or "Indexes" or "IndexColumns" or "Constraints" or "ConstraintColumns" => [null, "pg_catalog", "pg_class"],
        "Functions" or "Procedures" or "ProcedureParameters" => [null, "pg_catalog", "abs"],
        "UserDefinedTypes" or "TypeAttributes" or "EnumLabels" or "DomainConstraints" => [null, "pg_catalog", "card"],
        _ => null,
    };

    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql, null)]
    [InlineData(KingbaseCompatibilityMode.Oracle, null)]
    [InlineData(KingbaseCompatibilityMode.MySql, "*")]
    [InlineData(KingbaseCompatibilityMode.SqlServer, "TypeAttributes")]
    public Task SchemaCollectionsFollowTheirModeSupport(KingbaseCompatibilityMode mode, string? gated) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            // "*" gates every object collection; otherwise a comma-separated list names the gated collections.
            var gatedNames = gated == "*" ? null : gated?.Split(',') ?? [];
            bool Supported(string name) => gatedNames is not null && !gatedNames.Contains(name, StringComparer.OrdinalIgnoreCase);
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var directory = await connection.GetSchemaAsync(token);
            Assert.Equal(29, directory.Rows.Count);
            var names = directory.Rows.Cast<DataRow>().Select(row => (string)row["CollectionName"]).ToArray();
            foreach (var name in Standard)
            {
                Assert.Contains(name, names);
                using var table = await connection.GetSchemaAsync(name, token);
                Assert.Equal(name, table.TableName);
            }
            foreach (var alias in Aliases)
            {
                Assert.Contains(alias.Key, names);
                if (!Supported(alias.Value)) { Assert.Throws<NotSupportedException>(() => connection.GetSchema(alias.Key)); continue; }
                using var table = await connection.GetSchemaAsync(alias.Key, token);
                Assert.Equal(alias.Value, table.TableName);
            }
            foreach (var name in names.Where(name => !Standard.Contains(name, StringComparer.OrdinalIgnoreCase) && !Aliases.ContainsKey(name)))
            {
                if (!Supported(name)) { Assert.Throws<NotSupportedException>(() => connection.GetSchema(name, Filters(name))); continue; }
                using var table = await connection.GetSchemaAsync(name, Filters(name), token);
                Assert.Equal(name, table.TableName);
            }
            using var command = new KingbaseCommand("SELECT 42", connection);
            Assert.Equal(42, await command.ExecuteScalarAsync(token));
        });
}
