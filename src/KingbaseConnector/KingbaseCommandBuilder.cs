using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KingbaseConnector.Protocol;
#if !NETSTANDARD2_0
using System.Diagnostics.CodeAnalysis;
#endif

namespace KingbaseConnector;

/// <summary>Generates commands for proven direct PG table projections.</summary>
public sealed class KingbaseCommandBuilder : DbCommandBuilder
{
    DataTable? _refreshSnapshot;
    bool _namesGenerated;
    bool _refreshNames;
    bool _only;
    public KingbaseCommandBuilder() { }
    public KingbaseCommandBuilder(KingbaseDataAdapter? adapter) => DataAdapter = adapter;

    /// <summary>Fills the command's parameters from the declared arguments of a routine, in ordinal order.</summary>
    public static void DeriveParameters(KingbaseCommand command) => DeriveParametersCore(command, null, null);

    /// <summary>Fills the command's parameters from the one overload matching the supplied call-argument type names.</summary>
    public static void DeriveParameters(KingbaseCommand command, params string[] argumentTypes)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        if (argumentTypes is null) throw new ArgumentNullException(nameof(argumentTypes));
        foreach (var type in argumentTypes)
            if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("Argument type names must not be empty.", nameof(argumentTypes));
        DeriveParametersCore(command, argumentTypes, null);
    }

    /// <summary>Fills the command's parameters from the one overload matching the supplied call-argument names and type names.</summary>
    public static void DeriveParameters(KingbaseCommand command, IReadOnlyDictionary<string, string> namedArgumentTypes)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        if (namedArgumentTypes is null) throw new ArgumentNullException(nameof(namedArgumentTypes));
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in namedArgumentTypes)
        {
            if (string.IsNullOrWhiteSpace(argument.Key))
                throw new ArgumentException("Named argument names must not be empty.", nameof(namedArgumentTypes));
            if (string.IsNullOrWhiteSpace(argument.Value))
                throw new ArgumentException("Argument type names must not be empty.", nameof(namedArgumentTypes));
            if (normalized.ContainsKey(argument.Key))
                throw new ArgumentException("Named arguments cannot contain names differing only by case.", nameof(namedArgumentTypes));
            normalized.Add(argument.Key, argument.Value);
        }
        DeriveParametersCore(command, null, normalized);
    }

    static void DeriveParametersCore(KingbaseCommand command, string[]? argumentTypes, IReadOnlyDictionary<string, string>? namedArgumentTypes)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        var connection = command.Connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
        if (command.Parameters.Count != 0)
            throw new InvalidOperationException("Deriving parameters requires a command without parameters.");
        var name = (command.CommandText ?? "").Trim();
        if (name.Length == 0) throw new InvalidOperationException("Kingbase CommandText is empty.");
        var parts = name.Split('.');
        if (parts.Length > 3) throw new InvalidOperationException("A routine name accepts at most a schema, a package and a name.");
        foreach (var part in parts)
            if (part.Length == 0 || part.Trim().Length != part.Length)
                throw new InvalidOperationException("A routine name cannot contain empty or whitespace-padded parts.");
        if (parts.Length == 3)
        {
            DerivePackageParameters(command, connection, Strip(parts[0]), Strip(parts[1]), Strip(parts[2]), argumentTypes, namedArgumentTypes);
            return;
        }
        var schema = parts.Length == 2 ? Strip(parts[0]) : null;
        // pg_temp is an alias for the session's temporary schema (pg_temp_<n>), so the catalog filter needs the
        // unrestricted search; the visible-session rule already excludes other sessions' temporary schemas.
        if (schema is not null && schema.Equals("pg_temp", StringComparison.OrdinalIgnoreCase)) schema = null;
        var routine = Strip(parts[parts.Length - 1]);
        DataTable? found = null;
        foreach (var collection in new[] { "Functions", "Procedures" })
        {
            found = connection.GetSchema(collection, [null, schema, routine, null]);
            if (found.Rows.Count > 0) break;
        }
        if (found is null || found.Rows.Count == 0)
            throw new InvalidOperationException($"The routine '{routine}' was not found.");
        var schemas = found.Rows.Cast<DataRow>().Select(row => (string)row["ROUTINE_SCHEMA"]).Distinct().ToArray();
        if (schemas.Length > 1)
            throw new InvalidOperationException($"The routine '{routine}' exists in several schemas; qualify it with a schema name.");
        if (argumentTypes is null && namedArgumentTypes is null)
        {
            if (found.Rows.Count > 1)
                throw new NotSupportedException("Deriving parameters for an overloaded routine is unsupported; supply explicit call-argument type names.");
            var specific = (string)found.Rows[0]["SPECIFIC_NAME"];
            command.CommandType = CommandType.StoredProcedure;
            Populate(command, connection.GetSchema("ProcedureParameters", [null, schemas[0], routine, specific, null]));
            return;
        }
        var parametersFor = new Func<string, DataTable>(specificName =>
            connection.GetSchema("ProcedureParameters", [null, schemas[0], routine, specificName, null]));
        var selected = namedArgumentTypes is not null
            ? FindMatchingNamedOverload(found, namedArgumentTypes, parametersFor, out _)
            : FindMatchingOverload(found, argumentTypes!, parametersFor, out _);
        if (selected is null)
            throw new InvalidOperationException(namedArgumentTypes is not null
                ? $"No overload of routine '{routine}' matches the supplied argument names and types."
                : $"No overload of routine '{routine}' matches the supplied argument types.");
        command.CommandType = CommandType.StoredProcedure;
        Populate(command, selected);
    }

    const string PackageRoutineQuery =
        "SELECT p.oid::pg_catalog.text AS SPECIFIC_NAME, p.proname::pg_catalog.text AS ROUTINE_NAME, " +
        "p.prokind::pg_catalog.text AS ROUTINE_KIND, x.position::pg_catalog.int4 AS ORDINAL_POSITION, " +
        "x.parameter_name, x.parameter_mode, t.typname::pg_catalog.text AS UDT_NAME, x.parameter_default " +
        "FROM sys_catalog.sys_get_package_function_detail(:p_schema, :p_package) p " +
        "JOIN sys_catalog.sys_proc pr ON pr.oid OPERATOR(pg_catalog.=) p.oid " +
        "LEFT JOIN LATERAL (" +
        "SELECT a.position, a.typeoid, NULLIF(pr.proargnames[a.position::pg_catalog.int4], '')::pg_catalog.text AS parameter_name, " +
        "CASE WHEN pr.proargmodes IS NULL THEN 'IN' " +
        "WHEN pr.proargmodes[a.position::pg_catalog.int4]::pg_catalog.text IN ('i', 'v') THEN 'IN' " +
        "WHEN pr.proargmodes[a.position::pg_catalog.int4]::pg_catalog.text = 'o' THEN 'OUT' " +
        "WHEN pr.proargmodes[a.position::pg_catalog.int4]::pg_catalog.text = 'b' THEN 'INOUT' " +
        "WHEN pr.proargmodes[a.position::pg_catalog.int4]::pg_catalog.text = 't' THEN 'TABLE' END AS parameter_mode, " +
        "CASE WHEN pg_catalog.pg_has_role(pr.proowner, 'USAGE') THEN pg_catalog.pg_get_function_arg_default(pr.oid, a.position::pg_catalog.int4) END AS parameter_default " +
        "FROM pg_catalog.unnest(COALESCE(pr.proallargtypes, CAST(pr.proargtypes AS pg_catalog.oid ARRAY))) " +
        "WITH ORDINALITY a(typeoid, position)) x ON true " +
        "LEFT JOIN sys_catalog.sys_type t ON t.oid OPERATOR(pg_catalog.=) x.typeoid " +
        "WHERE p.proname::pg_catalog.text = :p_routine " +
        "ORDER BY p.oid, x.position";

    static void DerivePackageParameters(KingbaseCommand command, KingbaseConnection connection,
        string schema, string package, string routine, string[]? argumentTypes, IReadOnlyDictionary<string, string>? namedArgumentTypes)
    {
        var found = new DataTable();
        found.Columns.Add("SPECIFIC_NAME", typeof(string));
        var bySpecific = new Dictionary<string, DataTable>(StringComparer.Ordinal);
        using (var lookup = new KingbaseCommand(PackageRoutineQuery, connection))
        {
            lookup.Parameters.AddWithValue("p_schema", schema);
            lookup.Parameters.AddWithValue("p_package", package);
            lookup.Parameters.AddWithValue("p_routine", routine);
            using var reader = lookup.ExecuteReader();
            while (reader.Read())
            {
                var specific = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)
                    ?? throw new InvalidOperationException("The package routine lookup returned no identity.");
                if (!bySpecific.TryGetValue(specific, out var table))
                {
                    table = new DataTable();
                    table.Columns.Add("ORDINAL_POSITION", typeof(int));
                    table.Columns.Add("PARAMETER_NAME", typeof(string));
                    table.Columns.Add("PARAMETER_MODE", typeof(string));
                    table.Columns.Add("UDT_NAME", typeof(string));
                    table.Columns.Add("PARAMETER_DEFAULT", typeof(string));
                    bySpecific.Add(specific, table);
                    found.Rows.Add(specific);
                }
                if (reader.IsDBNull(3)) continue;
                table.Rows.Add(
                    Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                    reader.IsDBNull(4) ? null : Convert.ToString(reader.GetValue(4), CultureInfo.InvariantCulture),
                    reader.IsDBNull(5) ? null : Convert.ToString(reader.GetValue(5), CultureInfo.InvariantCulture),
                    reader.IsDBNull(6) ? null : Convert.ToString(reader.GetValue(6), CultureInfo.InvariantCulture),
                    reader.IsDBNull(7) ? null : Convert.ToString(reader.GetValue(7), CultureInfo.InvariantCulture));
            }
        }
        if (found.Rows.Count == 0)
            throw new InvalidOperationException($"The routine '{routine}' was not found.");
        DataTable parameters;
        if (argumentTypes is null && namedArgumentTypes is null)
        {
            if (found.Rows.Count > 1)
                throw new NotSupportedException("Deriving parameters for an overloaded routine is unsupported; supply explicit call-argument type names.");
            parameters = bySpecific[(string)found.Rows[0]["SPECIFIC_NAME"]];
        }
        else if (namedArgumentTypes is not null)
        {
            parameters = FindMatchingNamedOverload(found, namedArgumentTypes, specific => bySpecific[specific], out _)
                ?? throw new InvalidOperationException($"No overload of routine '{routine}' matches the supplied argument names and types.");
        }
        else
        {
            parameters = FindMatchingOverload(found, argumentTypes!, specific => bySpecific[specific], out _)
                ?? throw new InvalidOperationException($"No overload of routine '{routine}' matches the supplied argument types.");
        }
        command.CommandType = CommandType.StoredProcedure;
        Populate(command, parameters);
    }

    internal static void Populate(KingbaseCommand command, DataTable table)
    {
        foreach (var row in table.Rows.Cast<DataRow>().OrderBy(row => Convert.ToInt32(row["ORDINAL_POSITION"], CultureInfo.InvariantCulture)))
        {
            ParameterDirection direction;
            switch (row["PARAMETER_MODE"] as string)
            {
                case "OUT": direction = ParameterDirection.Output; break;
                case "INOUT": direction = ParameterDirection.InputOutput; break;
                // A TABLE column is a result column of a table function, not a call argument.
                case "TABLE": continue;
                default: direction = ParameterDirection.Input; break;
            }
            var parameter = new KingbaseParameter
            {
                ParameterName = row["PARAMETER_NAME"] as string ?? "p" + row["ORDINAL_POSITION"],
                Direction = direction
            };
            if (row["UDT_NAME"] as string is { Length: > 0 } udt) parameter.DataTypeName = udt;
            if (direction == ParameterDirection.Input && HasParameterDefault(row)) parameter.UseDefault = true;
            command.Parameters.Add(parameter);
        }
    }

    internal static DataTable? FindMatchingOverload(DataTable found, string[] argumentTypes,
        Func<string, DataTable> parametersFor, out string? specific)
    {
        DataTable? selected = null;
        specific = null;
        foreach (var row in found.Rows.Cast<DataRow>())
        {
            var candidate = (string)row["SPECIFIC_NAME"];
            var parameters = parametersFor(candidate);
            if (!CallArgumentsMatch(parameters, argumentTypes)) continue;
            if (selected is not null)
                throw new InvalidOperationException("More than one routine overload matches the supplied argument types.");
            selected = parameters;
            specific = candidate;
        }
        return selected;
    }

    static bool CallArgumentsMatch(DataTable parameters, string[] argumentTypes)
    {
        var callArguments = parameters.Rows.Cast<DataRow>()
            .OrderBy(row => Convert.ToInt32(row["ORDINAL_POSITION"], CultureInfo.InvariantCulture))
            .Where(row => row["PARAMETER_MODE"] as string is not ("OUT" or "TABLE"))
            .ToArray();
        if (argumentTypes.Length > callArguments.Length) return false;
        for (var index = 0; index < argumentTypes.Length; index++)
            if (!TypeNameMatches(callArguments[index]["UDT_NAME"] as string, argumentTypes[index])) return false;
        for (var index = argumentTypes.Length; index < callArguments.Length; index++)
            if (!HasParameterDefault(callArguments[index])) return false;
        return true;
    }

    static bool HasParameterDefault(DataRow row) =>
        row.Table.Columns.Contains("PARAMETER_DEFAULT") && row["PARAMETER_DEFAULT"] is string { Length: > 0 };

    internal static DataTable? FindMatchingNamedOverload(DataTable found, IReadOnlyDictionary<string, string> argumentTypes,
        Func<string, DataTable> parametersFor, out string? specific)
    {
        DataTable? selected = null;
        specific = null;
        foreach (var row in found.Rows.Cast<DataRow>())
        {
            var candidate = (string)row["SPECIFIC_NAME"];
            var parameters = parametersFor(candidate);
            if (!NamedArgumentsMatch(parameters, argumentTypes)) continue;
            if (selected is not null)
                throw new InvalidOperationException("More than one routine overload matches the supplied argument names and types.");
            selected = parameters;
            specific = candidate;
        }
        return selected;
    }

    static bool NamedArgumentsMatch(DataTable parameters, IReadOnlyDictionary<string, string> argumentTypes)
    {
        var callArguments = parameters.Rows.Cast<DataRow>()
            .OrderBy(row => Convert.ToInt32(row["ORDINAL_POSITION"], CultureInfo.InvariantCulture))
            .Where(row => row["PARAMETER_MODE"] as string is not ("OUT" or "TABLE"))
            .ToArray();
        var matched = new bool[callArguments.Length];
        foreach (var argument in argumentTypes)
        {
            var position = Array.FindIndex(callArguments, row =>
                row["PARAMETER_NAME"] is string name && string.Equals(name, argument.Key, StringComparison.OrdinalIgnoreCase));
            if (position < 0 || matched[position] ||
                !TypeNameMatches(callArguments[position]["UDT_NAME"] as string, argument.Value)) return false;
            matched[position] = true;
        }
        for (var index = 0; index < callArguments.Length; index++)
            if (!matched[index] && !HasParameterDefault(callArguments[index])) return false;
        return true;
    }

    static bool TypeNameMatches(string? actual, string expected) =>
        actual is not null && NormalizeTypeName(actual) == NormalizeTypeName(expected);

    static string NormalizeTypeName(string name) => name.Trim().Trim('"').ToLowerInvariant() switch
    {
        "integer" or "int" or "int4" => "int4",
        "smallint" or "int2" => "int2",
        "bigint" or "int8" => "int8",
        "boolean" or "bool" => "bool",
        "real" or "float4" => "float4",
        "double precision" or "float8" => "float8",
        "decimal" or "numeric" => "numeric",
        "character varying" or "varchar" => "varchar",
        "character" or "char" or "bpchar" => "bpchar",
        "timestamp without time zone" or "timestamp" => "timestamp",
        "timestamp with time zone" or "timestamptz" => "timestamptz",
        "time without time zone" or "time" => "time",
        "time with time zone" or "timetz" => "timetz",
        var other => other
    };

    static string Strip(string identifier) =>
        identifier.Length >= 2 && identifier[0] == '"' && identifier[identifier.Length - 1] == '"'
            ? identifier.Substring(1, identifier.Length - 2).Replace("\"\"", "\"")
            : identifier;

    public new KingbaseDataAdapter? DataAdapter { get => (KingbaseDataAdapter?)base.DataAdapter; set => base.DataAdapter = value; }
#if !NETSTANDARD2_0
    [AllowNull]
#endif
    public override string QuotePrefix { get => "U&\""; set { if (value != "U&\"") throw new NotSupportedException("PG command generation requires Unicode-quoted identifiers."); } }
#if !NETSTANDARD2_0
    [AllowNull]
#endif
    public override string QuoteSuffix { get => "\""; set { if (value != "\"") throw new NotSupportedException("PG command generation requires Unicode-quoted identifiers."); } }
    public override string QuoteIdentifier(string unquotedIdentifier)
    {
        ValidateIdentifier(unquotedIdentifier);
        return "U&\"" + EscapeIdentifier(unquotedIdentifier) + "\"";
    }
    public override string UnquoteIdentifier(string quotedIdentifier)
    {
        ValidateIdentifier(quotedIdentifier);
        if (quotedIdentifier.StartsWith("U&\"", StringComparison.OrdinalIgnoreCase))
        {
            if (quotedIdentifier.Length < 4 || !quotedIdentifier.EndsWith("\"", StringComparison.Ordinal)) throw new ArgumentException("Invalid quoted identifier.");
            var decoded = PgUnicodeIdentifier.Decode(quotedIdentifier.Substring(3, quotedIdentifier.Length - 4));
            ValidateIdentifier(decoded);
            return decoded;
        }
        if (quotedIdentifier.Length >= 2 && quotedIdentifier[0] == '"' && quotedIdentifier[quotedIdentifier.Length - 1] == '"')
        {
            var value = quotedIdentifier.Substring(1, quotedIdentifier.Length - 2);
            for (var i = 0; i < value.Length; i++)
                if (value[i] == '"' && (++i == value.Length || value[i] != '"')) throw new ArgumentException("Invalid quoted identifier.", nameof(quotedIdentifier));
            return value.Replace("\"\"", "\"");
        }
        return quotedIdentifier;
    }
    static void ValidateIdentifier(string value) => PgUnicodeIdentifier.Validate(value);
    static string EscapeIdentifier(string value) => value.Replace("\\", "\\005c").Replace("\"", "\\0022");
    public new KingbaseCommand GetInsertCommand() => (KingbaseCommand)base.GetInsertCommand();
    public new KingbaseCommand GetInsertCommand(bool useColumnsForParameterNames) => (KingbaseCommand)base.GetInsertCommand(useColumnsForParameterNames);
    public new KingbaseCommand GetUpdateCommand() => RestrictOnly((KingbaseCommand)base.GetUpdateCommand());
    public new KingbaseCommand GetUpdateCommand(bool useColumnsForParameterNames) => RestrictOnly((KingbaseCommand)base.GetUpdateCommand(useColumnsForParameterNames));
    public new KingbaseCommand GetDeleteCommand() => RestrictOnly((KingbaseCommand)base.GetDeleteCommand());
    public new KingbaseCommand GetDeleteCommand(bool useColumnsForParameterNames) => RestrictOnly((KingbaseCommand)base.GetDeleteCommand(useColumnsForParameterNames));
    public override void RefreshSchema()
    {
        base.RefreshSchema();
        _refreshNames = _namesGenerated;
    }

    protected override string GetParameterName(int parameterOrdinal) => "p" + parameterOrdinal.ToString(CultureInfo.InvariantCulture);
    protected override string GetParameterPlaceholder(int parameterOrdinal) => "@" + GetParameterName(parameterOrdinal);
    protected override string GetParameterName(string parameterName)
    {
        _namesGenerated = true;
        using var hash = SHA256.Create();
        return "c" + BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(parameterName))).Replace("-", "").ToLowerInvariant();
    }
    protected override DbCommand InitializeCommand(DbCommand? command)
    {
        var result = base.InitializeCommand(command);
        ((KingbaseCommand)result).RequiresPgMetadata = true;
        // BCL regeneration can rename parameters in an order that temporarily duplicates existing names.
        result.Parameters.Clear();
        return result;
    }
    protected override void ApplyParameterInfo(DbParameter parameter, DataRow row, StatementType statementType, bool whereClause)
    {
        var target = (KingbaseParameter)parameter;
        target.ResetDbType();
        if (target.SourceColumnNullMapping) target.DbType = DbType.Int32;
        else
        {
            // Reader metadata reports pg_catalog base names bare and other catalog types qualified.
            var name = (string)row["DataTypeName"];
            target.DataTypeName = name.Contains('.') ? name : "pg_catalog." + name;
        }
    }
    protected override DataTable GetSchemaTable(DbCommand sourceCommand)
    {
        if (_refreshSnapshot is { } snapshot) return snapshot;
        var schema = base.GetSchemaTable(sourceCommand) ?? throw new InvalidOperationException("Command generation requires column metadata.");
        // An ONLY projection keeps generated UPDATE/DELETE on the named relation instead of its inheritance children.
        _only = PgDirectProjection.Parse(sourceCommand.CommandText)?.Only == true;
        var origins = new HashSet<(uint, short)>();
        schema.Columns.Add(SchemaTableColumn.IsLong, typeof(bool));
        foreach (DataRow row in schema.Rows)
        {
            foreach (var field in new[] { "BaseCatalogName", "BaseSchemaName", "BaseTableName", "BaseColumnName", "DataTypeName", "AllowDBNull", "IsKey", "IsUnique", "IsAutoIncrement", "IsReadOnly" })
                if (row.IsNull(field)) { schema.Dispose(); throw new InvalidOperationException("Command generation requires proven direct table column metadata."); }
            if (!origins.Add(((uint)row["BaseTableOID"], (short)row["ColumnAttributeNumber"])))
            { schema.Dispose(); throw new NotSupportedException("Command generation requires distinct base columns."); }
            row[SchemaTableColumn.IsLong] = (string)row["DataTypeName"] is "xml" or "json";
        }
        // BCL rejects literal quote characters in table names; PG Unicode escapes preserve each identifier without them.
        foreach (DataRow row in schema.Rows)
            foreach (var field in new[] { "BaseCatalogName", "BaseSchemaName", "BaseTableName", "BaseColumnName" })
                row[field] = EscapeIdentifier((string)row[field]);
        if (_refreshNames)
        {
            // BCL RefreshSchema retains its old name array; rebuild it before the outer cache installs this snapshot.
            _refreshNames = false; _refreshSnapshot = schema;
            try { base.GetInsertCommand(true); }
            finally { _refreshSnapshot = null; }
        }
        return schema;
    }
    // The BCL quotes the resolved relation itself, so ONLY is inserted between the verb and the target.
    KingbaseCommand RestrictOnly(KingbaseCommand command)
    {
        if (!_only) return command;
        const string update = "UPDATE ", delete = "DELETE FROM ";
        var text = command.CommandText;
        if (text.StartsWith("UPDATE ONLY ", StringComparison.Ordinal) || text.StartsWith("DELETE FROM ONLY ", StringComparison.Ordinal)) return command;
        if (text.StartsWith(update, StringComparison.Ordinal)) command.CommandText = update + "ONLY " + text.Substring(update.Length);
        else if (text.StartsWith(delete, StringComparison.Ordinal)) command.CommandText = delete + "ONLY " + text.Substring(delete.Length);
        return command;
    }
    protected override void SetRowUpdatingHandler(DbDataAdapter adapter)
    {
        if (adapter is not KingbaseDataAdapter target) throw new ArgumentException("The command builder requires a KingbaseDataAdapter.", nameof(adapter));
        if (ReferenceEquals(adapter, base.DataAdapter)) target.RowUpdating -= HandleRowUpdating;
        else target.RowUpdating += HandleRowUpdating;
    }
    // The BCL rebuilds the statement during row updating, so the adapter path needs the same restriction here.
    void HandleRowUpdating(object? sender, KingbaseRowUpdatingEventArgs args)
    {
        RowUpdatingHandler(args);
        if (args.Command is { } command) RestrictOnly(command);
    }
}
