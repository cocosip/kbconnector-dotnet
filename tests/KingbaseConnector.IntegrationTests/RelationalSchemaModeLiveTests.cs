using System.Data;

namespace KingbaseConnector.IntegrationTests;

/// <summary>E104 LIVE acceptance: the relational collections read unnested catalog arrays in the enabled modes.</summary>
public sealed class RelationalSchemaModeLiveTests
{
    [LiveTheory]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task SchemaOwnerComesFromTheCatalogRow(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using var schemas = await connection.GetSchemaAsync("Schemas", [null, "pg_catalog"], token);
            var row = Assert.Single(schemas.Rows.Cast<DataRow>());
            Assert.Equal("pg_catalog", row["SCHEMA_NAME"]);
            // The MySQL mode's schemata view has no owner column, so this value can only come from the catalog.
            Assert.False(string.IsNullOrEmpty((string)row["SCHEMA_OWNER"]));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task ColumnMetadataReadsTheCatalogFacts(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE TEMP TABLE kb_mode_columns(a bigint, b varchar(20), c numeric(10,2))", connection))
                await create.ExecuteNonQueryAsync(token);

            using var columns = await connection.GetSchemaAsync("Columns", [null, null, "kb_mode_columns"], token);
            var rows = columns.Rows.Cast<DataRow>().ToArray();
            Assert.Equal(34, columns.Columns.Count);
            Assert.Equal(new[] { "a", "b", "c" }, rows.Select(row => (string)row["COLUMN_NAME"]));
            Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => (int)row["ORDINAL_POSITION"]));
            Assert.Equal("pg_catalog", rows[0]["UDT_SCHEMA"]);
            Assert.Equal("int8", rows[0]["UDT_NAME"]);
            Assert.Equal(2, rows[0]["NUMERIC_PRECISION_RADIX"]);
            Assert.Equal(10, rows[2]["NUMERIC_PRECISION_RADIX"]);
            Assert.Equal(2, rows[2]["NUMERIC_SCALE"]);
            // The SQL Server mode maps varchar to a base type whose length is not in the type, and its own view agrees.
            if (mode == KingbaseCompatibilityMode.SqlServer) Assert.Equal(DBNull.Value, rows[1]["CHARACTER_MAXIMUM_LENGTH"]);
            else
            {
                Assert.Equal(20L, rows[1]["CHARACTER_MAXIMUM_LENGTH"]);
                Assert.Equal(80L, rows[1]["CHARACTER_OCTET_LENGTH"]);
            }
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task ColumnIdentityAndGenerationReadTheCatalog(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE TEMP TABLE kb_mode_identity(a bigint GENERATED ALWAYS AS IDENTITY (START WITH 7 INCREMENT BY 3 CYCLE), " +
                "b int GENERATED ALWAYS AS (a + 1) STORED)", connection))
                await create.ExecuteNonQueryAsync(token);

            using var columns = await connection.GetSchemaAsync("Columns", [null, null, "kb_mode_identity"], token);
            var rows = columns.Rows.Cast<DataRow>().ToDictionary(row => (string)row["COLUMN_NAME"]);
            Assert.True((bool)rows["a"]["IS_IDENTITY"]);
            Assert.Equal("ALWAYS", rows["a"]["IDENTITY_GENERATION"]);
            Assert.Equal(7L, rows["a"]["IDENTITY_START"]);
            Assert.Equal(3L, rows["a"]["IDENTITY_INCREMENT"]);
            Assert.True((bool)rows["a"]["IDENTITY_CYCLE"]);
            Assert.Equal("NEVER", rows["a"]["IS_GENERATED"]);
            Assert.False((bool)rows["b"]["IS_IDENTITY"]);
            Assert.Equal("ALWAYS", rows["b"]["IS_GENERATED"]);
            Assert.False(string.IsNullOrEmpty((string)rows["b"]["GENERATION_EXPRESSION"]));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RelationalCollectionsReadTheUnnestedCatalogArrays(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            foreach (var sql in new[]
            {
                "CREATE TEMP TABLE kb_mode_parent(a int NOT NULL, b text NOT NULL, CONSTRAINT kb_mode_pk PRIMARY KEY(a,b))",
                "CREATE TEMP TABLE kb_mode_child(x int, y text, CONSTRAINT kb_mode_fk FOREIGN KEY(x,y) REFERENCES kb_mode_parent(a,b))",
                "CREATE INDEX kb_mode_idx ON kb_mode_child (x DESC, lower(y))"
            })
            {
                using var create = new KingbaseCommand(sql, connection);
                await create.ExecuteNonQueryAsync(token);
            }

            using (var keys = await connection.GetSchemaAsync("PrimaryKeys", [null, null, "kb_mode_parent"], token))
            {
                var rows = keys.Rows.Cast<DataRow>().ToArray();
                Assert.Equal(2, rows.Length);
                Assert.Equal(new[] { "a", "b" }, rows.Select(row => (string)row["COLUMN_NAME"]));
                Assert.Equal(new[] { 1, 2 }, rows.Select(row => (int)row["ORDINAL_POSITION"]));
                Assert.All(rows, row => Assert.Equal("kb_mode_pk", row["CONSTRAINT_NAME"]));
            }
            using (var foreign = await connection.GetSchemaAsync("ForeignKeyColumns", [null, null, "kb_mode_child"], token))
            {
                var rows = foreign.Rows.Cast<DataRow>().ToArray();
                Assert.Equal(new[] { "x", "y" }, rows.Select(row => (string)row["COLUMN_NAME"]));
                Assert.Equal(new[] { "a", "b" }, rows.Select(row => (string)row["REFERENCED_COLUMN_NAME"]));
            }
            using (var columns = await connection.GetSchemaAsync("IndexColumns", [null, null, "kb_mode_child", "kb_mode_idx"], token))
            {
                var rows = columns.Rows.Cast<DataRow>().ToArray();
                Assert.Equal(2, rows.Length);
                Assert.Equal("x", rows[0]["COLUMN_NAME"]);
                Assert.True((bool)rows[0]["IS_DESCENDING"]);
                Assert.Equal(DBNull.Value, rows[1]["COLUMN_NAME"]);
                Assert.False(string.IsNullOrEmpty((string)rows[1]["COLUMN_EXPRESSION"]));
            }
            using (var constraints = await connection.GetSchemaAsync("ConstraintColumns", [null, null, "kb_mode_child"], token))
                Assert.Equal(new[] { "x", "y" }, constraints.Rows.Cast<DataRow>().Select(row => (string)row["COLUMN_NAME"]));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task RoutineParametersReadTheUnnestedArgumentModes(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE FUNCTION pg_temp.kb_mode_params(value text, OUT echoed text, OUT size int) " +
                "AS $$ SELECT $1 || '!', length($1::text) $$ LANGUAGE sql", connection))
                await create.ExecuteNonQueryAsync(token);

            using var parameters = await connection.GetSchemaAsync("ProcedureParameters",
                [null, null, "kb_mode_params", null], token);
            var rows = parameters.Rows.Cast<DataRow>().ToArray();
            Assert.Equal(3, rows.Length);
            Assert.Equal(new string?[] { "value", "echoed", "size" }, rows.Select(row => row["PARAMETER_NAME"] as string));
            Assert.Equal(new[] { "IN", "OUT", "OUT" }, rows.Select(row => (string)row["PARAMETER_MODE"]));
            Assert.All(rows, row => Assert.False((bool)row["IS_TABLE_COLUMN"]));
        });

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.PostgreSql)]
    [InlineData(KingbaseCompatibilityMode.Oracle)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    [InlineData(KingbaseCompatibilityMode.SqlServer)]
    public Task TypeAttributesReadTheCatalogAttributes(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand("CREATE TYPE pg_temp.kb_mode_attr AS (a integer, b bigint, c numeric(10,2))", connection))
                await create.ExecuteNonQueryAsync(token);

            using var attributes = await connection.GetSchemaAsync("TypeAttributes", [null, null, "kb_mode_attr"], token);
            var rows = attributes.Rows.Cast<DataRow>().ToArray();
            Assert.Equal(new[] { "a", "b", "c" }, rows.Select(row => (string)row["ATTRIBUTE_NAME"]));
            Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => (int)row["ORDINAL_POSITION"]));
            Assert.Equal(new[] { "int4", "int8", "numeric" }, rows.Select(row => (string)row["ATTRIBUTE_UDT_NAME"]));
            Assert.All(rows, row => Assert.Equal("pg_catalog", row["ATTRIBUTE_UDT_SCHEMA"]));
            Assert.All(rows, row => Assert.True((bool)row["IS_NULLABLE"]));
            Assert.Equal(10, rows[2]["NUMERIC_PRECISION"]);
            Assert.Equal(2, rows[2]["NUMERIC_SCALE"]);
        });
}
