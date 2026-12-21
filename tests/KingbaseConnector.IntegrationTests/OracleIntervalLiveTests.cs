using System.Data;

namespace KingbaseConnector.IntegrationTests;

public sealed class OracleIntervalLiveTests
{
    [LiveFact]
    public Task NativeYmAndDsIntervalsRoundTripThroughTextParametersAndBinaryResults() =>
        LiveProfile.Run(KingbaseCompatibilityMode.Oracle, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            var ym = new KingbaseIntervalYm(-14);
            var ds = new KingbaseIntervalDs(-1, -7384123456789L);
            using (var command = new KingbaseCommand("SELECT :y, :d, :n", connection))
            {
                command.Parameters.Add(new KingbaseParameter("y", ym) { KingbaseDbType = KingbaseDbType.OracleIntervalYm });
                command.Parameters.Add(new KingbaseParameter("d", ds) { KingbaseDbType = KingbaseDbType.OracleIntervalDs });
                command.Parameters.Add(new KingbaseParameter("n", DBNull.Value) { KingbaseDbType = KingbaseDbType.OracleIntervalYm });
                using var reader = await command.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(typeof(KingbaseIntervalYm), reader.GetFieldType(0));
                Assert.Equal(typeof(KingbaseIntervalDs), reader.GetFieldType(1));
                Assert.Equal(ym, reader.GetFieldValue<KingbaseIntervalYm>(0));
                Assert.Equal(ds, reader.GetFieldValue<KingbaseIntervalDs>(1));
                Assert.True(reader.IsDBNull(2));
            }
            foreach (var sequential in new[] { false, true })
            {
                using var command = new KingbaseCommand("SELECT :y, :d", connection) { BinaryResults = true };
                command.Parameters.Add(new KingbaseParameter("y", ym) { KingbaseDbType = KingbaseDbType.OracleIntervalYm });
                command.Parameters.Add(new KingbaseParameter("d", ds) { KingbaseDbType = KingbaseDbType.OracleIntervalDs });
                using var reader = await command.ExecuteReaderAsync(sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(ym, reader.GetFieldValue<KingbaseIntervalYm>(0));
                Assert.Equal(ds, reader.GetFieldValue<KingbaseIntervalDs>(1));
                Assert.False(await reader.ReadAsync(token));
            }
            using var binary = new KingbaseCommand(
                "SELECT CAST('+000000001-02' AS sys.yminterval), CAST('-000000001 02:03:04.123456789' AS sys.dsinterval)", connection)
                { BinaryResults = true };
            using var literal = await binary.ExecuteReaderAsync(token);
            Assert.True(await literal.ReadAsync(token));
            Assert.Equal(new KingbaseIntervalYm(14), literal.GetValue(0));
            Assert.Equal(new KingbaseIntervalDs(-1, -7384123456789L), literal.GetValue(1));
        });

    [LiveFact(writes: true)]
    public Task NativeYmAndDsIntervalsRoundTripThroughBinaryCopy() =>
        LiveProfile.Run(KingbaseCompatibilityMode.Oracle, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE TEMP TABLE kb_live_oracle_interval(y sys.yminterval, d sys.dsinterval)", connection))
                await create.ExecuteNonQueryAsync(token);
            var ym = new KingbaseIntervalYm(-14);
            var ds = new KingbaseIntervalDs(-1, -7384123456789L);
            var rows = new (object? Ym, object? Ds)[]
            {
                (ym, ds),
                (new KingbaseIntervalYm(KingbaseIntervalYm.MaxMonths), new KingbaseIntervalDs(KingbaseIntervalDs.MaxDays, KingbaseIntervalDs.MaxNanosecondsPerDay - 1)),
                (new KingbaseIntervalYm(KingbaseIntervalYm.MinMonths), new KingbaseIntervalDs(-KingbaseIntervalDs.MaxDays, -(KingbaseIntervalDs.MaxNanosecondsPerDay - 1))),
                (null, null)
            };
            using (var import = connection.BeginBinaryImport(
                "COPY kb_live_oracle_interval FROM STDIN (FORMAT BINARY)",
                KingbaseDbType.OracleIntervalYm, KingbaseDbType.OracleIntervalDs))
            {
                foreach (var row in rows)
                {
                    await import.BeginRowAsync(token);
                    await import.WriteFieldAsync(row.Ym, token);
                    await import.WriteFieldAsync(row.Ds, token);
                    await import.EndRowAsync(token);
                }
                Assert.Equal((ulong)rows.Length, await import.CompleteAsync(token));
            }
            using (var export = connection.BeginBinaryExport(
                "COPY kb_live_oracle_interval TO STDOUT (FORMAT BINARY)",
                KingbaseDbType.OracleIntervalYm, KingbaseDbType.OracleIntervalDs))
            {
                foreach (var expected in rows)
                {
                    var row = Assert.IsType<object[]>(await export.ReadRowAsync(token));
                    Assert.Equal(expected.Ym ?? DBNull.Value, row[0]);
                    Assert.Equal(expected.Ds ?? DBNull.Value, row[1]);
                }
                Assert.Null(await export.ReadRowAsync(token));
            }
            using var check = new KingbaseCommand("SELECT y, d FROM kb_live_oracle_interval", connection);
            using var reader = await check.ExecuteReaderAsync(token);
            foreach (var expected in rows)
            {
                Assert.True(await reader.ReadAsync(token));
                if (expected.Ym is null) Assert.True(reader.IsDBNull(0));
                else Assert.Equal(expected.Ym, reader.GetValue(0));
                if (expected.Ds is null) Assert.True(reader.IsDBNull(1));
                else Assert.Equal(expected.Ds, reader.GetValue(1));
            }
        });

    [LiveFact]
    public Task NativeOracleIntervalExtremesRoundTripAndOverflowFailsSafely() =>
        LiveProfile.Run(KingbaseCompatibilityMode.Oracle, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            var maxYm = new KingbaseIntervalYm(KingbaseIntervalYm.MaxMonths);
            var minYm = new KingbaseIntervalYm(KingbaseIntervalYm.MinMonths);
            var maxDs = new KingbaseIntervalDs(KingbaseIntervalDs.MaxDays, KingbaseIntervalDs.MaxNanosecondsPerDay - 1);
            var minDs = new KingbaseIntervalDs(-KingbaseIntervalDs.MaxDays, -(KingbaseIntervalDs.MaxNanosecondsPerDay - 1));
            var values = new[]
            {
                (maxYm, maxDs), (minYm, minDs), (new KingbaseIntervalYm(0), new KingbaseIntervalDs(0, 0))
            };
            foreach (var (ym, ds) in values)
            {
                using var command = new KingbaseCommand("SELECT :y, :d", connection) { BinaryResults = true };
                command.Parameters.Add(new KingbaseParameter("y", ym) { KingbaseDbType = KingbaseDbType.OracleIntervalYm });
                command.Parameters.Add(new KingbaseParameter("d", ds) { KingbaseDbType = KingbaseDbType.OracleIntervalDs });
                using var reader = await command.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(ym, reader.GetFieldValue<KingbaseIntervalYm>(0));
                Assert.Equal(ds, reader.GetFieldValue<KingbaseIntervalDs>(1));
                Assert.Equal(ym, KingbaseIntervalYm.Parse(ym.ToString()));
                Assert.Equal(ds, KingbaseIntervalDs.Parse(ds.ToString()));
            }
            using (var overflow = new KingbaseCommand(
                "SELECT CAST('+178956971-00' AS sys.yminterval)", connection))
            {
                var error = await Assert.ThrowsAsync<KingbaseException>(() => overflow.ExecuteScalarAsync(token));
                Assert.False(string.IsNullOrEmpty(error.SqlState));
            }
            using (var overflow = new KingbaseCommand(
                "SELECT CAST('+1000000000 00:00:00' AS sys.dsinterval)", connection))
            {
                var error = await Assert.ThrowsAsync<KingbaseException>(() => overflow.ExecuteScalarAsync(token));
                Assert.False(string.IsNullOrEmpty(error.SqlState));
            }
            using var after = new KingbaseCommand("SELECT CAST('+000000001-02' AS sys.yminterval)", connection);
            Assert.Equal(new KingbaseIntervalYm(14), await after.ExecuteScalarAsync(token));
        });
}
