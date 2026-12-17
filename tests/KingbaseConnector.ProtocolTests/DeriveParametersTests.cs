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
        table.Columns.Add("PARAMETER_DEFAULT", typeof(string));
        return table;
    }

    static void Add(DataTable table, int ordinal, string? name, string mode, string? udt, string? defaultValue = null) =>
        table.Rows.Add(ordinal, name, mode, udt, defaultValue);

    static DataTable Functions(params string[] specifics)
    {
        var table = new DataTable();
        table.Columns.Add("SPECIFIC_NAME", typeof(string));
        foreach (var specific in specifics) table.Rows.Add(specific);
        return table;
    }

    static DataTable Parameters(params (int Ordinal, string Mode, string? Udt)[] rows)
    {
        var table = Table();
        foreach (var row in rows) Add(table, row.Ordinal, "arg" + row.Ordinal, row.Mode, row.Udt);
        return table;
    }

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

    [Fact]
    public void ExplicitArgumentTypesSelectOneOverloadAndNormalizeAliases()
    {
        var functions = Functions("f_int4", "f_text", "f_empty");
        var parameters = new Dictionary<string, DataTable>
        {
            ["f_int4"] = Parameters((1, "IN", "int4"), (2, "OUT", "text")),
            ["f_text"] = Parameters((1, "IN", "text")),
            ["f_empty"] = Parameters((1, "OUT", "int4"))
        };

        var numeric = KingbaseCommandBuilder.FindMatchingOverload(functions, ["integer"], name => parameters[name], out var numericSpecific);
        Assert.Same(parameters["f_int4"], numeric);
        Assert.Equal("f_int4", numericSpecific);

        var text = KingbaseCommandBuilder.FindMatchingOverload(functions, ["text"], name => parameters[name], out var textSpecific);
        Assert.Same(parameters["f_text"], text);
        Assert.Equal("f_text", textSpecific);

        var none = KingbaseCommandBuilder.FindMatchingOverload(functions, [], name => parameters[name], out var noneSpecific);
        Assert.Same(parameters["f_empty"], none);
        Assert.Equal("f_empty", noneSpecific);
    }

    [Fact]
    public void ExplicitArgumentTypesReportMissingAndAmbiguousOverloads()
    {
        var functions = Functions("f_first", "f_second");
        var parameters = new Dictionary<string, DataTable>
        {
            ["f_first"] = Parameters((1, "IN", "int4"), (2, "INOUT", "text")),
            ["f_second"] = Parameters((1, "IN", "int4"), (2, "IN", "text"))
        };
        var missing = KingbaseCommandBuilder.FindMatchingOverload(functions, ["int4"], name => parameters[name], out var missingSpecific);
        Assert.Null(missing);
        Assert.Null(missingSpecific);
        Assert.Throws<InvalidOperationException>(() =>
            KingbaseCommandBuilder.FindMatchingOverload(functions, ["int4", "text"], name => parameters[name], out _));
    }

    [Fact]
    public void TrailingDefaultedArgumentsMayBeOmittedButRequiredArgumentsMayNot()
    {
        var table = Table();
        Add(table, 1, "required", "IN", "int4");
        Add(table, 2, "optional", "IN", "text", "'fallback'::text");
        Add(table, 3, "out", "OUT", "int4");
        var functions = Functions("f_defaults");
        var parameters = new Dictionary<string, DataTable> { ["f_defaults"] = table };

        var one = KingbaseCommandBuilder.FindMatchingOverload(functions, ["integer"], name => parameters[name], out var oneSpecific);
        Assert.Same(table, one);
        Assert.Equal("f_defaults", oneSpecific);
        var two = KingbaseCommandBuilder.FindMatchingOverload(functions, ["int4", "text"], name => parameters[name], out var twoSpecific);
        Assert.Same(table, two);
        Assert.Equal("f_defaults", twoSpecific);
        Assert.Null(KingbaseCommandBuilder.FindMatchingOverload(functions, [], name => parameters[name], out _));
        Assert.Null(KingbaseCommandBuilder.FindMatchingOverload(functions, ["int4", "int4"], name => parameters[name], out _));
        Assert.Null(KingbaseCommandBuilder.FindMatchingOverload(functions,
            ["int4", "text", "int4"], name => parameters[name], out _));

        var allDefaulted = Table();
        Add(allDefaulted, 1, "optional", "IN", "int4", "42");
        Assert.Same(allDefaulted, KingbaseCommandBuilder.FindMatchingOverload(Functions("f_zero"),
            [], _ => allDefaulted, out var zeroSpecific));
        Assert.Equal("f_zero", zeroSpecific);
    }

    [Fact]
    public void MissingDefaultMetadataDoesNotAllowOmissionAndDefaultedOverloadsStayAmbiguous()
    {
        var noDefault = Table();
        Add(noDefault, 1, "first", "IN", "int4");
        Add(noDefault, 2, "second", "IN", "int4");
        Assert.Null(KingbaseCommandBuilder.FindMatchingOverload(Functions("f_required"), ["int4"],
            _ => noDefault, out _));

        var exact = Table();
        Add(exact, 1, "value", "IN", "int4");
        var defaulted = Table();
        Add(defaulted, 1, "value", "IN", "int4");
        Add(defaulted, 2, "extra", "IN", "int4", "0");
        var overloads = Functions("f_exact", "f_defaulted");
        Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.FindMatchingOverload(overloads, ["int4"],
            name => name == "f_exact" ? exact : defaulted, out _));
    }
}
