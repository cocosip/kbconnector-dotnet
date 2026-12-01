using System.Data;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E98: DeriveParameters fills the collection from declared routine arguments.</summary>
public sealed class DeriveParametersTests
{
    static DataTable Table()
    {
        var table = new DataTable();
        table.Columns.Add("ORDINAL_POSITION", typeof(int));
        table.Columns.Add("PARAMETER_NAME", typeof(string));
        table.Columns.Add("PARAMETER_MODE", typeof(string));
        table.Columns.Add("UDT_NAME", typeof(string));
        return table;
    }

    static void Add(DataTable table, int ordinal, string? name, string mode, string? udt) =>
        table.Rows.Add(ordinal, name, mode, udt);

    [Fact]
    public void DeclaredDirectionsAndTypesBecomeParametersInOrdinalOrder()
    {
        var table = Table();
        Add(table, 3, "output", "OUT", "text");
        Add(table, 1, "first", "IN", "int4");
        Add(table, 2, "second", "INOUT", "int8");
        using var connection = new KingbaseConnection("Host=localhost;Database=test;Username=test");
        using var command = new KingbaseCommand("r", connection) { CommandType = CommandType.StoredProcedure };
        KingbaseCommandBuilder.Populate(command, table);
        Assert.Equal(["first", "second", "output"], command.Parameters.Cast<KingbaseParameter>().Select(p => p.ParameterName!));
        Assert.Equal(ParameterDirection.Input, command.Parameters[0].Direction);
        Assert.Equal(ParameterDirection.InputOutput, command.Parameters[1].Direction);
        Assert.Equal(ParameterDirection.Output, command.Parameters[2].Direction);
        Assert.Equal("int4", Assert.IsType<KingbaseParameter>(command.Parameters[0]).DataTypeName);
        Assert.Equal("int8", Assert.IsType<KingbaseParameter>(command.Parameters[1]).DataTypeName);
    }

    [Fact]
    public void TableColumnsAreSkippedAndUnnamedArgumentsGetPositionalNames()
    {
        var table = Table();
        Add(table, 1, null, "IN", "int4");
        Add(table, 2, "rows", "TABLE", "text");
        Add(table, 3, null, "VARIADIC", null);
        using var connection = new KingbaseConnection("Host=localhost;Database=test;Username=test");
        using var command = new KingbaseCommand("r", connection) { CommandType = CommandType.StoredProcedure };
        KingbaseCommandBuilder.Populate(command, table);
        Assert.Equal(["p1", "p3"], command.Parameters.Cast<KingbaseParameter>().Select(p => p.ParameterName!));
        Assert.Equal(ParameterDirection.Input, command.Parameters[1].Direction);
        Assert.Null(Assert.IsType<KingbaseParameter>(command.Parameters[1]).DataTypeName);
    }

    [Fact]
    public async Task DeriveParametersRequiresAConnectionWithoutParameters()
    {
        using var connection = new KingbaseConnection("Host=localhost;Database=test;Username=test");
        using var unbound = new KingbaseCommand("r", null);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Task.Run(() => KingbaseCommandBuilder.DeriveParameters(unbound)));
        using var filled = new KingbaseCommand("r", connection);
        filled.Parameters.AddWithValue("p", 1);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Task.Run(() => KingbaseCommandBuilder.DeriveParameters(filled)));
        using var empty = new KingbaseCommand("", connection);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Task.Run(() => KingbaseCommandBuilder.DeriveParameters(empty)));
        Assert.Throws<ArgumentNullException>(() => KingbaseCommandBuilder.DeriveParameters(null!));
    }
}
