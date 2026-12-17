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
    public void PopulatedDefaultedInputsOmitTrailingArgumentsUntilAValueIsSet()
    {
        var table = Table();
        Add(table, 1, "required", "IN", "int4");
        Add(table, 2, "optional", "IN", "text", "'fallback'::text");
        Add(table, 3, "out", "OUT", "int4");
        var command = new KingbaseCommand("f_defaults", null);
        KingbaseCommandBuilder.Populate(command, table);
        var required = Assert.IsType<KingbaseParameter>(command.Parameters[0]);
        var optional = Assert.IsType<KingbaseParameter>(command.Parameters[1]);
        var output = Assert.IsType<KingbaseParameter>(command.Parameters[2]);
        Assert.False(required.UseDefault);
        Assert.True(optional.UseDefault);
        Assert.False(output.UseDefault);
        Assert.Equal("SELECT * FROM \"f_defaults\"(@required)", KingbaseCommand.RoutineSql("f_defaults", command.Parameters, false));
        Assert.Equal("CALL \"f_defaults\"(@required)", KingbaseCommand.RoutineSql("f_defaults", command.Parameters, true));
        optional.Value = "x";
        Assert.False(optional.UseDefault);
        Assert.Equal("SELECT * FROM \"f_defaults\"(@required, @optional)", KingbaseCommand.RoutineSql("f_defaults", command.Parameters, false));
        optional.Value = DBNull.Value;
        Assert.False(optional.UseDefault);
        optional.UseDefault = true;
        Assert.Equal("CALL \"f_defaults\"(@required)", KingbaseCommand.RoutineSql("f_defaults", command.Parameters, true));
        Assert.Throws<InvalidOperationException>(() =>
            KingbaseCommand.RoutineSql("f_defaults", new KingbaseParameterCollection
            {
                new KingbaseParameter("first", 1) { UseDefault = true },
                new KingbaseParameter("second", 2)
            }, false));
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

    [Fact]
    public void NamedArgumentsMatchDeclaredNamesOutOfOrderAndAllowDefaultedOmissions()
    {
        var table = Table();
        Add(table, 1, "required", "IN", "int4");
        Add(table, 2, "optional", "IN", "text", "'fallback'::text");
        Add(table, 3, "tail", "IN", "int4", "0");
        Add(table, 4, "out", "OUT", "text");
        var functions = Functions("f_named");
        DataTable ParametersFor(string name) => table;

        Assert.Same(table, KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["required"] = "integer" }, ParametersFor, out var oneSpecific));
        Assert.Equal("f_named", oneSpecific);
        Assert.Same(table, KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["TAIL"] = "int4", ["required"] = "int4" }, ParametersFor, out _));
        Assert.Same(table, KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["optional"] = "text", ["required"] = "int4", ["tail"] = "int4" }, ParametersFor, out _));
        Assert.Null(KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["optional"] = "text" }, ParametersFor, out _));
        Assert.Null(KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string>(), ParametersFor, out _));
    }

    [Fact]
    public void NamedArgumentsRejectUnknownWrongTypeAndAmbiguousDeclarations()
    {
        var table = Table();
        Add(table, 1, "x", "IN", "int4");
        var functions = Functions("f_named");
        Assert.Null(KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["x"] = "int4", ["missing"] = "int4" }, _ => table, out _));
        Assert.Null(KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["x"] = "text" }, _ => table, out _));
        Assert.Null(KingbaseCommandBuilder.FindMatchingNamedOverload(functions,
            new Dictionary<string, string> { ["out"] = "text" }, _ => table, out _));

        var second = Table();
        Add(second, 1, "x", "IN", "numeric");
        var overloads = Functions("f_int", "f_text");
        Assert.Same(table, KingbaseCommandBuilder.FindMatchingNamedOverload(overloads,
            new Dictionary<string, string> { ["x"] = "int4" },
            name => name == "f_int" ? table : second, out var matchedSpecific));
        Assert.Equal("f_int", matchedSpecific);

        var ambiguousFirst = Table(); Add(ambiguousFirst, 1, "x", "IN", "int4");
        var ambiguousSecond = Table(); Add(ambiguousSecond, 1, "x", "IN", "int4");
        Assert.Throws<InvalidOperationException>(() => KingbaseCommandBuilder.FindMatchingNamedOverload(Functions("f_a", "f_b"),
            new Dictionary<string, string> { ["x"] = "int4" },
            name => name == "f_a" ? ambiguousFirst : ambiguousSecond, out _));
    }

    [Fact]
    public void NamedArgumentDictionaryIsValidatedBeforeUse()
    {
        using var connection = new KingbaseConnection("Host=localhost;Database=test;Username=test");
        using var command = new KingbaseCommand("r", connection);
        Assert.Throws<ArgumentNullException>(() => KingbaseCommandBuilder.DeriveParameters(command, (IReadOnlyDictionary<string, string>)null!));
        Assert.Throws<ArgumentException>(() => KingbaseCommandBuilder.DeriveParameters(command, new Dictionary<string, string> { [" "] = "int4" }));
        Assert.Throws<ArgumentException>(() => KingbaseCommandBuilder.DeriveParameters(command, new Dictionary<string, string> { ["x"] = " " }));
        Assert.Throws<ArgumentException>(() => KingbaseCommandBuilder.DeriveParameters(command,
            new Dictionary<string, string> { ["x"] = "int4", ["X"] = "int4" }));
    }
}
