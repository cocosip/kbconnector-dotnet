using System.Data;
using System.Globalization;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

internal static class KingbaseObjectSchema
{
    internal sealed class Definition(string name, int identifierParts, string[] restrictions, string[] filterColumns,
        (string Name, Type Type, bool Required)[] fields, string? source = null, string[]? orderColumns = null)
    {
        internal string Name { get; } = name;
        internal int IdentifierParts { get; } = identifierParts;
        internal string[] Restrictions { get; } = restrictions;
        internal string[] FilterColumns { get; } = filterColumns;
        internal (string Name, Type Type, bool Required)[] Fields { get; } = fields;
        internal string Source { get; } = source ?? "information_schema." + (name == "Schemas" ? "schemata" : name.ToLowerInvariant());
        internal string[] OrderColumns { get; } = orderColumns ?? (name == "Columns" ?
            filterColumns.Take(3).Concat(["ordinal_position"]).ToArray() : filterColumns.Take(identifierParts).ToArray());
    }

    internal static readonly Definition[] All =
    [
        new("Schemas", 2, ["Catalog", "Schema"], ["catalog_name", "schema_name"],
            [Text("CATALOG_NAME", true), Text("SCHEMA_NAME", true), Text("SCHEMA_OWNER", true)],
            // The MySQL mode's schemata view has no schema_owner column; the owner always comes from the schema's
            // catalog row, so both shapes resolve it from pg_namespace.
            "(SELECT s.catalog_name, s.schema_name, pg_catalog.pg_get_userbyid(n.nspowner) AS schema_owner " +
            "FROM information_schema.schemata s JOIN pg_catalog.pg_namespace n ON " +
            "n.nspname::pg_catalog.text COLLATE pg_catalog.\"C\" OPERATOR(pg_catalog.=) s.schema_name::pg_catalog.text) AS schemas"),
        new("Tables", 3, ["Catalog", "Schema", "Table", "TableType"], ["table_catalog", "table_schema", "table_name", "table_type"],
            [Text("TABLE_CATALOG", true), Text("TABLE_SCHEMA", true), Text("TABLE_NAME", true), Text("TABLE_TYPE", true)]),
        new("Views", 3, ["Catalog", "Schema", "Table"], ["table_catalog", "table_schema", "table_name"],
            [Text("TABLE_CATALOG", true), Text("TABLE_SCHEMA", true), Text("TABLE_NAME", true), Text("VIEW_DEFINITION"), Text("CHECK_OPTION", true), Flag("IS_UPDATABLE")]),
        new("Columns", 4, ["Catalog", "Schema", "Table", "Column"], ["table_catalog", "table_schema", "table_name", "column_name"],
            [Text("TABLE_CATALOG", true), Text("TABLE_SCHEMA", true), Text("TABLE_NAME", true), Text("COLUMN_NAME", true),
                Number("ORDINAL_POSITION", true), Text("COLUMN_DEFAULT"), Flag("IS_NULLABLE"), Text("DATA_TYPE", true),
                Length("CHARACTER_MAXIMUM_LENGTH"), Length("CHARACTER_OCTET_LENGTH"), Number("NUMERIC_PRECISION"), Number("NUMERIC_PRECISION_RADIX"),
                Number("NUMERIC_SCALE"), Number("DATETIME_PRECISION"), Text("INTERVAL_TYPE"), Number("INTERVAL_PRECISION"),
                Text("UDT_CATALOG", true), Text("UDT_SCHEMA", true), Text("UDT_NAME", true), Text("DOMAIN_CATALOG"), Text("DOMAIN_SCHEMA"), Text("DOMAIN_NAME"),
                Text("COLLATION_CATALOG"), Text("COLLATION_SCHEMA"), Text("COLLATION_NAME"),
                Flag("IS_IDENTITY"), Text("IDENTITY_GENERATION"), LongNumber("IDENTITY_START"), LongNumber("IDENTITY_INCREMENT"),
                LongNumber("IDENTITY_MAXIMUM"), LongNumber("IDENTITY_MINIMUM"), Flag("IDENTITY_CYCLE", false),
                Text("IS_GENERATED", true), Text("GENERATION_EXPRESSION")], ColumnsSource()),
        KingbaseGenerationSchema.Sequences,
        .. KingbaseRelationalSchema.All,
        .. KingbaseDirectorySchema.All,
        .. KingbaseRoutineSchema.All,
        .. KingbaseUdtSchema.All
    ];

    internal static Definition? Find(string name) => All.FirstOrDefault(item => item.Name == name);

    internal static KingbaseCommand Command(Definition definition, string?[]? restrictions, KingbaseConnection connection, KingbaseTransaction? transaction)
    {
        var projection = string.Join(", ", definition.Fields.Select(field => (definition.Name == "Columns" && field.Name == "IDENTITY_CYCLE" ?
            "(CASE WHEN is_identity::pg_catalog.text OPERATOR(pg_catalog.=) 'YES' THEN identity_cycle END)" : "\"" + field.Name.ToLowerInvariant() + "\"") + "::pg_catalog." +
            WireType(field.Type) + " AS \"" + field.Name + "\""));
        var command = new KingbaseCommand { Connection = connection, Transaction = transaction,
            ValidateResultSchema = (results, catalog) => ValidateHeader(definition, results, catalog) };
        var predicates = new List<string>();
        for (var i = 0; i < (restrictions?.Length ?? 0); i++)
        {
            if (restrictions![i] is not { } value) continue;
            var parameter = "r" + i;
            predicates.Add(definition.FilterColumns[i] + "::pg_catalog.text COLLATE pg_catalog.\"C\" OPERATOR(pg_catalog.=) @" + parameter);
            command.Parameters.Add(new KingbaseParameter(parameter, value) { KingbaseDbType = KingbaseDbType.Text });
        }
        var order = definition.OrderColumns.Select(column => column + (definition.Fields.First(field =>
            field.Name.Equals(column, StringComparison.OrdinalIgnoreCase)).Type == typeof(string) ? "::pg_catalog.text COLLATE pg_catalog.\"C\"" : ""));
        command.CommandText = "SELECT " + projection + " FROM " + definition.Source +
            (predicates.Count == 0 ? "" : " WHERE " + string.Join(" AND ", predicates)) + " ORDER BY " + string.Join(", ", order);
        return command;
    }

    // The MySQL mode's columns view reports -1 lengths and omits the UDT, interval, radix, identity and generation
    // columns, so those facts come from the catalog exactly as the information_schema view derives them, while the data
    // type, nullability and default stay the server's own values. The domain indirection is written out because SQL
    // Server mode lacks the record-taking _pg_truetypid/_pg_truetypmod helpers.
    static string ColumnsSource()
    {
        const string type = "CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN t.typbasetype ELSE a.atttypid END";
        const string mod = "CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN t.typtypmod ELSE a.atttypmod END";
        const string domain = "CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN ";
        return "(SELECT i.table_catalog, i.table_schema, i.table_name, i.column_name, i.ordinal_position, " +
            "i.column_default, i.is_nullable, i.data_type, " +
            "information_schema._pg_char_max_length(" + type + ", " + mod + ") AS character_maximum_length, " +
            "information_schema._pg_char_octet_length(" + type + ", " + mod + ") AS character_octet_length, " +
            "information_schema._pg_numeric_precision(" + type + ", " + mod + ") AS numeric_precision, " +
            "information_schema._pg_numeric_precision_radix(" + type + ", " + mod + ") AS numeric_precision_radix, " +
            "information_schema._pg_numeric_scale(" + type + ", " + mod + ") AS numeric_scale, " +
            "information_schema._pg_datetime_precision(" + type + ", " + mod + ") AS datetime_precision, " +
            "information_schema._pg_interval_type(" + type + ", " + mod + ") AS interval_type, " +
            "NULL::pg_catalog.int4 AS interval_precision, " +
            "CASE WHEN co.oid IS NOT NULL THEN pg_catalog.current_database() END AS collation_catalog, " +
            "nco.nspname AS collation_schema, co.collname AS collation_name, " +
            domain + "pg_catalog.current_database() END AS domain_catalog, " +
            domain + "nt.nspname END AS domain_schema, " + domain + "t.typname END AS domain_name, " +
            "pg_catalog.current_database() AS udt_catalog, COALESCE(nbt.nspname, nt.nspname) AS udt_schema, " +
            "COALESCE(bt.typname, t.typname) AS udt_name, " +
            "CASE WHEN a.attidentity OPERATOR(pg_catalog.<>) ''::pg_catalog.\"char\" THEN 'YES' ELSE 'NO' END AS is_identity, " +
            "CASE a.attidentity WHEN 'a'::pg_catalog.\"char\" THEN 'ALWAYS' WHEN 'd'::pg_catalog.\"char\" THEN 'BY DEFAULT' " +
            "END AS identity_generation, " +
            "seq.seqstart AS identity_start, seq.seqincrement AS identity_increment, seq.seqmax AS identity_maximum, " +
            "seq.seqmin AS identity_minimum, CASE WHEN seq.seqcycle THEN 'YES' ELSE 'NO' END AS identity_cycle, " +
            "CASE WHEN a.attgenerated OPERATOR(pg_catalog.<>) ''::pg_catalog.\"char\" THEN 'ALWAYS' ELSE 'NEVER' END AS is_generated, " +
            "CASE WHEN a.attgenerated OPERATOR(pg_catalog.<>) ''::pg_catalog.\"char\" " +
            "THEN pg_catalog.pg_get_expr(ad.adbin, ad.adrelid) END AS generation_expression " +
            "FROM information_schema.columns i " +
            "JOIN pg_catalog.pg_namespace n ON n.nspname::pg_catalog.text COLLATE pg_catalog.\"C\" " +
            "OPERATOR(pg_catalog.=) i.table_schema::pg_catalog.text " +
            "JOIN pg_catalog.pg_class c ON c.relname::pg_catalog.text COLLATE pg_catalog.\"C\" " +
            "OPERATOR(pg_catalog.=) i.table_name::pg_catalog.text AND c.relnamespace OPERATOR(pg_catalog.=) n.oid " +
            "JOIN pg_catalog.pg_attribute a ON a.attrelid OPERATOR(pg_catalog.=) c.oid AND " +
            "a.attname::pg_catalog.text COLLATE pg_catalog.\"C\" OPERATOR(pg_catalog.=) i.column_name::pg_catalog.text " +
            "LEFT JOIN pg_catalog.pg_attrdef ad ON a.attrelid OPERATOR(pg_catalog.=) ad.adrelid AND a.attnum OPERATOR(pg_catalog.=) ad.adnum " +
            "JOIN pg_catalog.pg_type t ON a.atttypid OPERATOR(pg_catalog.=) t.oid " +
            "JOIN pg_catalog.pg_namespace nt ON t.typnamespace OPERATOR(pg_catalog.=) nt.oid " +
            "LEFT JOIN (pg_catalog.pg_type bt JOIN pg_catalog.pg_namespace nbt ON bt.typnamespace OPERATOR(pg_catalog.=) nbt.oid) " +
            "ON t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" AND t.typbasetype OPERATOR(pg_catalog.=) bt.oid " +
            "LEFT JOIN (pg_catalog.pg_collation co JOIN pg_catalog.pg_namespace nco ON co.collnamespace OPERATOR(pg_catalog.=) nco.oid) " +
            "ON a.attcollation OPERATOR(pg_catalog.=) co.oid AND (nco.nspname OPERATOR(pg_catalog.<>) 'pg_catalog'::pg_catalog.name " +
            "OR co.collname OPERATOR(pg_catalog.<>) 'default'::pg_catalog.name) " +
            "LEFT JOIN (pg_catalog.pg_depend dep JOIN pg_catalog.pg_sequence seq ON dep.classid OPERATOR(pg_catalog.=) '_rel'::pg_catalog.regclass::pg_catalog.oid " +
            "AND dep.objid OPERATOR(pg_catalog.=) seq.seqrelid AND dep.deptype OPERATOR(pg_catalog.=) 'i'::pg_catalog.\"char\") " +
            "ON dep.refclassid OPERATOR(pg_catalog.=) '_rel'::pg_catalog.regclass::pg_catalog.oid AND dep.refobjid OPERATOR(pg_catalog.=) c.oid " +
            "AND dep.refobjsubid OPERATOR(pg_catalog.=) a.attnum) AS columns";
    }

    static string WireType(Type type) => type == typeof(int) ? "int4" : type == typeof(long) ? "int8" : "text";

    static void ValidateHeader(Definition definition, IReadOnlyList<PgTextResult> results, PgTypeCatalog catalog)
    {
        if (results.Count != 1 || results[0].Columns.Count != definition.Fields.Length) throw InvalidMetadata();
        for (var i = 0; i < definition.Fields.Length; i++)
        {
            var field = definition.Fields[i];
            var column = results[0].Columns[i];
            var type = catalog.ByName["pg_catalog." + WireType(field.Type)];
            // Oracle compatibility mode folds quoted aliases to lower case, so only the spelling may differ.
            if (!string.Equals(column.Name, field.Name, StringComparison.OrdinalIgnoreCase) || column.TypeOid != type.Oid || column.TypeSize != type.Size)
                throw InvalidMetadata();
        }
    }

    internal static DataTable Read(Definition definition, KingbaseDataReader reader, CancellationToken token)
    {
        var table = KingbaseSchema.Table(definition.Name, definition.Fields.Select(field => (field.Name, field.Type)).ToArray());
        var unique = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (reader.FieldCount != definition.Fields.Length) throw InvalidMetadata();
            for (var i = 0; i < definition.Fields.Length; i++)
                if (reader.GetFieldType(i) != (definition.Fields[i].Type == typeof(bool) ? typeof(string) : definition.Fields[i].Type))
                    throw InvalidMetadata();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var values = new object[definition.Fields.Length];
                for (var i = 0; i < values.Length; i++)
                {
                    var field = definition.Fields[i];
                    var value = reader.GetValue(i);
                    if (value is DBNull)
                    {
                        if (field.Required) throw InvalidMetadata();
                    }
                    else if (field.Type == typeof(bool))
                        value = value is "YES" ? true : value is "NO" ? false : throw InvalidMetadata();
                    else if (field.Required && value is string text && (text.IndexOf('\0') >= 0 || text.Length == 0 &&
                        !(definition.Name == "EnumLabels" && field.Name == "ENUM_LABEL")))
                        throw InvalidMetadata();
                    else if (value is long length &&
                        ((field.Name is "CHARACTER_MAXIMUM_LENGTH" or "CHARACTER_OCTET_LENGTH") && length < 0 ||
                            field.Name == "CACHE_SIZE" && length <= 0 || (field.Name is "INCREMENT" or "IDENTITY_INCREMENT") && length == 0) || value is int number &&
                        (field.Name == "ORDINAL_POSITION" ? number <= 0 : field.Name == "CONNECTION_LIMIT" ?
                            number < (definition.Name == "Databases" ? -2 : -1) : field.Name != "NUMERIC_SCALE" && number < 0))
                        throw InvalidMetadata();
                    values[i] = value;
                }
                if (!unique.Add(string.Join("\0", values.Take(definition.IdentifierParts).Select(value => Convert.ToString(value, CultureInfo.InvariantCulture))))) throw InvalidMetadata();
                table.Rows.Add(values);
            }
            if (reader.NextResult()) throw InvalidMetadata();
            token.ThrowIfCancellationRequested();
            return table;
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        { table.Dispose(); throw InvalidMetadata(); }
        catch { table.Dispose(); throw; }
    }

    internal static (string, Type, bool) Text(string name, bool required = false) => (name, typeof(string), required);
    internal static (string, Type, bool) Number(string name, bool required = false) => (name, typeof(int), required);
    internal static (string, Type, bool) LongNumber(string name, bool required = false) => (name, typeof(long), required);
    static (string, Type, bool) Length(string name) => (name, typeof(long), false);
    internal static (string, Type, bool) Flag(string name, bool required = true) => (name, typeof(bool), required);
    static IOException InvalidMetadata() => new("Invalid Kingbase object schema metadata.");
}
