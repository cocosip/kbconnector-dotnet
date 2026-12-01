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
    public static void DeriveParameters(KingbaseCommand command)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        var connection = command.Connection ?? throw new InvalidOperationException("The Kingbase command has no connection.");
        if (command.Parameters.Count != 0)
            throw new InvalidOperationException("Deriving parameters requires a command without parameters.");
        var name = (command.CommandText ?? "").Trim();
        if (name.Length == 0) throw new InvalidOperationException("Kingbase CommandText is empty.");
        var parts = name.Split('.');
        if (parts.Length > 2) throw new InvalidOperationException("A routine name accepts at most a schema and a name.");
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
        // Overloads cannot be resolved before the argument values exist, so the caller declares those parameters.
        if (found.Rows.Count > 1)
            throw new NotSupportedException("Deriving parameters for an overloaded routine is unsupported; declare them explicitly.");
        var specific = (string)found.Rows[0]["SPECIFIC_NAME"];
        command.CommandType = CommandType.StoredProcedure;
        Populate(command, connection.GetSchema("ProcedureParameters", [null, schemas[0], routine, specific, null]));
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
            command.Parameters.Add(parameter);
        }
    }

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
