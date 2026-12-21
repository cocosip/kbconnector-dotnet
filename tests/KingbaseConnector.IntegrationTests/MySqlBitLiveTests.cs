using System.Collections;
using System.Data;

namespace KingbaseConnector.IntegrationTests;

public sealed class MySqlBitLiveTests
{
    static BitArray Bits(string value)
    {
        var bits = new BitArray(value.Length);
        for (var i = 0; i < value.Length; i++) bits[i] = value[i] == '1';
        return bits;
    }

    static string Text(BitArray bits)
    {
        var chars = new char[bits.Length];
        for (var i = 0; i < bits.Length; i++) chars[i] = bits[i] ? '1' : '0';
        return new string(chars);
    }

    [LiveTheory(writes: true)]
    [InlineData(KingbaseCompatibilityMode.MySql)]
    public Task BitColumnsDecodeTextBinaryStreamingAndPreparedWithDeclaredWidth(KingbaseCompatibilityMode mode) =>
        LiveProfile.Run(mode, async (settings, token) =>
        {
            using var connection = new KingbaseConnection(settings.ConnectionString);
            await connection.OpenAsync(token);
            using (var create = new KingbaseCommand(
                "CREATE TEMP TABLE kb_mysql_bit (id int, b1 BIT(1), b3 BIT(3), b4 BIT(4), b8 BIT(8), b16 BIT(16), b64 BIT(64))", connection))
                await create.ExecuteNonQueryAsync(token);
            using (var insert = new KingbaseCommand(
                "INSERT INTO kb_mysql_bit VALUES (1, 0, 5, 5, 128, 4660, 1234605616436508552), (2, 1, 7, 15, 255, 65535, 1), (3, NULL, NULL, NULL, NULL, NULL, NULL)", connection))
                await insert.ExecuteNonQueryAsync(token);
            var expected = new[]
            {
                new[] { "0", "101", "0101", "10000000", new string('0', 3) + "1001000110100", "0001000100100010001100110100010001010101011001100111011110001000" },
                new[] { "1", "111", "1111", "11111111", new string('1', 16), new string('0', 63) + "1" }
            };
            var sql = "SELECT id, b1, b3, b4, b8, b16, b64 FROM kb_mysql_bit ORDER BY id";
            foreach (var binary in new[] { false, true })
            {
                using (var expression = new KingbaseCommand(
                    "SELECT CAST(0 AS BIT(4)), CAST(5 AS BIT(4)), CAST(128 AS BIT(8)), CAST(4660 AS BIT(16))", connection)
                    { BinaryResults = binary })
                using (var reader = await expression.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
                {
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal("0000", Text(await reader.GetFieldValueAsync<BitArray>(0, token)));
                    Assert.Equal("0101", Text(await reader.GetFieldValueAsync<BitArray>(1, token)));
                    Assert.Equal("10000000", Text(await reader.GetFieldValueAsync<BitArray>(2, token)));
                    Assert.Equal("0001001000110100", Text(await reader.GetFieldValueAsync<BitArray>(3, token)));
                    Assert.False(await reader.ReadAsync(token));
                }
                foreach (var sequential in new[] { false, true })
                {
                    using var command = new KingbaseCommand(sql, connection) { BinaryResults = binary };
                    if (binary && !sequential) await command.PrepareAsync(token);
                    {
                        using var reader = await command.ExecuteReaderAsync(
                            sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default, token);
                        for (var row = 0; row < 2; row++)
                        {
                            Assert.True(await reader.ReadAsync(token));
                            for (var col = 0; col < 6; col++)
                            {
                                var value = sequential
                                    ? await reader.GetFieldValueAsync<BitArray>(col + 1, token)
                                    : (BitArray)reader.GetValue(col + 1);
                                Assert.Equal(expected[row][col], Text(value));
                                Assert.Equal(typeof(BitArray), reader.GetFieldType(col + 1));
                            }
                        }
                        Assert.True(await reader.ReadAsync(token));
                        for (var col = 1; col < 7; col++) Assert.True(await reader.IsDBNullAsync(col, token));
                        Assert.False(await reader.ReadAsync(token));
                    }
                    if (binary && !sequential) await command.UnprepareAsync(token);
                }
            }

            foreach (var prepared in new[] { false, true })
            {
                using var command = new KingbaseCommand(
                    "INSERT INTO kb_mysql_bit (id, b4, b8, b64) VALUES (:id, :b4, :b8, :b64)", connection);
                command.Parameters.AddWithValue("id", 10 + (prepared ? 1 : 0));
                var b4 = new KingbaseParameter("b4", DbType.Object) { DataTypeName = "sys.bit", Value = Bits("0101") };
                var b8 = new KingbaseParameter("b8", DbType.Object) { DataTypeName = "sys.bit", Value = Bits("00000101") };
                var b64 = new KingbaseParameter("b64", DbType.Object) { DataTypeName = "sys.bit", Value = Bits(new string('0', 63) + "1") };
                command.Parameters.Add(b4); command.Parameters.Add(b8); command.Parameters.Add(b64);
                if (prepared) await command.PrepareAsync(token);
                await command.ExecuteNonQueryAsync(token);
                if (prepared) await command.UnprepareAsync(token);
            }
            using (var read = new KingbaseCommand(
                "SELECT b4, b8, b64 FROM kb_mysql_bit WHERE id IN (10, 11) ORDER BY id", connection) { BinaryResults = true })
            using (var reader = await read.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
            {
                for (var row = 0; row < 2; row++)
                {
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal("0101", Text(await reader.GetFieldValueAsync<BitArray>(0, token)));
                    Assert.Equal("00000101", Text(await reader.GetFieldValueAsync<BitArray>(1, token)));
                    Assert.Equal(new string('0', 63) + "1", Text(await reader.GetFieldValueAsync<BitArray>(2, token)));
                }
                Assert.False(await reader.ReadAsync(token));
            }
            using (var nulls = new KingbaseCommand(
                "INSERT INTO kb_mysql_bit (id, b4) VALUES (:id, :b4)", connection))
            {
                nulls.Parameters.AddWithValue("id", 12);
                nulls.Parameters.Add(new KingbaseParameter("b4", DbType.Object) { DataTypeName = "sys.bit", Value = DBNull.Value });
                await nulls.ExecuteNonQueryAsync(token);
            }
            using (var check = new KingbaseCommand("SELECT b4, b8 FROM kb_mysql_bit WHERE id = 12", connection) { BinaryResults = true })
            using (var reader = await check.ExecuteReaderAsync(token))
            {
                Assert.True(await reader.ReadAsync(token));
                Assert.True(await reader.IsDBNullAsync(0, token));
                Assert.True(await reader.IsDBNullAsync(1, token));
            }

            var types = new[] { "pg_catalog.int4", "sys.bit", "sys.bit", "sys.bit" };
            using (var import = await connection.BeginBinaryImportByTypeNameAsync(
                "COPY kb_mysql_bit (id, b4, b8, b64) FROM STDIN (FORMAT BINARY)", types, token))
            {
                await import.WriteRowAsync([20, Bits("0101"), Bits("00000101"), Bits(new string('0', 63) + "1")], token);
                Assert.Equal(1UL, await import.CompleteAsync(token));
            }
            using (var export = await connection.BeginBinaryExportByTypeNameAsync(
                "COPY (SELECT b4, b8, b64 FROM kb_mysql_bit WHERE id = 20) TO STDOUT (FORMAT BINARY)",
                types[1..], token))
            {
                var row = Assert.IsType<object[]>(await export.ReadRowAsync(token));
                Assert.Equal("0101", Text(Assert.IsType<BitArray>(row[0])));
                Assert.Equal("00000101", Text(Assert.IsType<BitArray>(row[1])));
                Assert.Equal(new string('0', 63) + "1", Text(Assert.IsType<BitArray>(row[2])));
            }
        });
}
