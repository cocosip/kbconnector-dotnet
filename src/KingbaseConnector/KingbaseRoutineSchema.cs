using static KingbaseConnector.KingbaseObjectSchema;

namespace KingbaseConnector;

internal static class KingbaseRoutineSchema
{
    const string Identity = "routine_catalog, routine_schema, routine_name, specific_name, ";
    const string Visible = "NOT pg_catalog.pg_is_other_temp_schema(p.pronamespace) AND " +
        "(pg_catalog.pg_has_role(p.proowner,'USAGE') OR pg_catalog.has_function_privilege(p.oid,'EXECUTE'))";
    const string Kind = "(p.prokind OPERATOR(pg_catalog.=) 'f'::pg_catalog.\"char\" " +
        "OR p.prokind OPERATOR(pg_catalog.=) 'p'::pg_catalog.\"char\")";
    static readonly string[] Restrictions = ["Catalog", "Schema", "Routine", "SpecificName"];
    static readonly string[] Filters = ["routine_catalog", "routine_schema", "routine_name", "specific_name"];

    internal static readonly Definition[] All = [Routine("Functions", "f"), Routine("Procedures", "p"), Parameters()];

    // The MySQL mode's routines view omits specific_schema, the type_udt columns, the radix/interval columns and
    // is_null_call, so the whole projection is derived from the catalog exactly as the information_schema view does.
    static Definition Routine(string name, string kind) => new(name, 4, Restrictions, Filters,
        [.. IdentityFields(), Text("ROUTINE_TYPE", true), Text("DATA_TYPE"), .. TypeLimits(),
            Text("UDT_CATALOG"), Text("UDT_SCHEMA"), Text("UDT_NAME"), Flag("RETURNS_SET"),
            Number("INPUT_PARAMETER_COUNT", true), Number("DEFAULT_PARAMETER_COUNT", true), Text("EXTERNAL_LANGUAGE", true),
            Flag("IS_DETERMINISTIC"), Text("SECURITY_TYPE", true), Flag("IS_NULL_CALL", false)],
        "(SELECT pg_catalog.current_database() AS routine_catalog, n.nspname AS routine_schema, p.proname AS routine_name, " +
        "pg_catalog.nameconcatoid(p.proname,p.oid) AS specific_name, " +
        "CASE p.prokind WHEN 'f'::pg_catalog.\"char\" THEN 'FUNCTION' WHEN 'p'::pg_catalog.\"char\" THEN 'PROCEDURE' END AS routine_type, " +
        "CASE WHEN p.prokind OPERATOR(pg_catalog.=) 'p'::pg_catalog.\"char\" THEN NULL ELSE " +
        "CASE WHEN t.typelem OPERATOR(pg_catalog.<>) 0::pg_catalog.oid AND t.typlen OPERATOR(pg_catalog.=) (-1)::pg_catalog.int2 " +
        "THEN 'ARRAY' WHEN nt.nspname OPERATOR(pg_catalog.=) 'pg_catalog'::pg_catalog.name " +
        "THEN pg_catalog.format_type(t.oid, NULL::pg_catalog.int4) ELSE 'USER-DEFINED' END END AS data_type, " +
        "NULL::pg_catalog.int4 AS character_maximum_length, NULL::pg_catalog.int4 AS character_octet_length, " +
        "NULL::pg_catalog.int4 AS numeric_precision, NULL::pg_catalog.int4 AS numeric_precision_radix, " +
        "NULL::pg_catalog.int4 AS numeric_scale, NULL::pg_catalog.int4 AS datetime_precision, " +
        "NULL::pg_catalog.text AS interval_type, NULL::pg_catalog.int4 AS interval_precision, " +
        "CASE WHEN nt.nspname IS NOT NULL THEN pg_catalog.current_database() END AS udt_catalog, " +
        "nt.nspname AS udt_schema, t.typname AS udt_name, " +
        "CASE WHEN p.proretset THEN 'YES' ELSE 'NO' END AS returns_set, " +
        "p.pronargs AS input_parameter_count, p.pronargdefaults AS default_parameter_count, " +
        "pg_catalog.upper(l.lanname::pg_catalog.text) AS external_language, " +
        "CASE WHEN p.provolatile OPERATOR(pg_catalog.=) 'i'::pg_catalog.\"char\" THEN 'YES' ELSE 'NO' END AS is_deterministic, " +
        "CASE WHEN p.prosecdef THEN 'DEFINER' ELSE 'INVOKER' END AS security_type, " +
        "CASE WHEN p.prokind OPERATOR(pg_catalog.<>) 'p'::pg_catalog.\"char\" " +
        "THEN CASE WHEN p.proisstrict THEN 'YES' ELSE 'NO' END END AS is_null_call " +
        "FROM pg_catalog.pg_namespace n JOIN pg_catalog.pg_proc p ON n.oid OPERATOR(pg_catalog.=) p.pronamespace " +
        "JOIN pg_catalog.pg_language l ON p.prolang OPERATOR(pg_catalog.=) l.oid " +
        "LEFT JOIN (pg_catalog.pg_type t JOIN pg_catalog.pg_namespace nt ON t.typnamespace OPERATOR(pg_catalog.=) nt.oid) " +
        "ON p.prorettype OPERATOR(pg_catalog.=) t.oid AND p.prokind OPERATOR(pg_catalog.<>) 'p'::pg_catalog.\"char\" " +
        "WHERE p.prokind OPERATOR(pg_catalog.=) '" + kind + "'::pg_catalog.\"char\" AND " + Visible + ") AS routines");

    // The MySQL mode's parameters view omits parameter_default and the UDT/interval columns, so the argument list is
    // expanded from the catalog arrays with their ordinal positions instead of read from that view.
    static Definition Parameters() => new("ProcedureParameters", 5, [.. Restrictions, "Parameter"], [.. Filters, "parameter_name"],
        [.. IdentityFields(), Number("ORDINAL_POSITION", true), Text("PARAMETER_NAME"), Text("PARAMETER_MODE"),
            Flag("IS_VARIADIC"), Flag("IS_TABLE_COLUMN"), Text("DATA_TYPE", true), .. TypeLimits(),
            Text("UDT_CATALOG", true), Text("UDT_SCHEMA", true), Text("UDT_NAME", true), Text("PARAMETER_DEFAULT")],
        "(SELECT pg_catalog.current_database() AS routine_catalog, n.nspname AS routine_schema, p.proname AS routine_name, " +
        "pg_catalog.nameconcatoid(p.proname,p.oid) AS specific_name, x.position AS ordinal_position, " +
        "NULLIF(pn.name,'') AS parameter_name, " +
        "CASE WHEN pm.mode IS NULL OR pm.mode OPERATOR(pg_catalog.=) 'i'::pg_catalog.\"char\" " +
        "OR pm.mode OPERATOR(pg_catalog.=) 'v'::pg_catalog.\"char\" THEN 'IN' " +
        "WHEN pm.mode OPERATOR(pg_catalog.=) 'o'::pg_catalog.\"char\" " +
        "OR pm.mode OPERATOR(pg_catalog.=) 't'::pg_catalog.\"char\" THEN 'OUT' " +
        "WHEN pm.mode OPERATOR(pg_catalog.=) 'b'::pg_catalog.\"char\" THEN 'INOUT' END AS parameter_mode, " +
        "CASE WHEN pm.mode OPERATOR(pg_catalog.=) 'v'::pg_catalog.\"char\" THEN 'YES' ELSE 'NO' END AS is_variadic, " +
        "CASE WHEN pm.mode OPERATOR(pg_catalog.=) 't'::pg_catalog.\"char\" THEN 'YES' ELSE 'NO' END AS is_table_column, " +
        "CASE WHEN t.typelem OPERATOR(pg_catalog.<>) 0::pg_catalog.oid AND t.typlen OPERATOR(pg_catalog.=) (-1)::pg_catalog.int2 " +
        "THEN 'ARRAY' WHEN nt.nspname OPERATOR(pg_catalog.=) 'pg_catalog'::pg_catalog.name " +
        "THEN pg_catalog.format_type(t.oid, NULL::pg_catalog.int4) ELSE 'USER-DEFINED' END AS data_type, " +
        "NULL::pg_catalog.int4 AS character_maximum_length, NULL::pg_catalog.int4 AS character_octet_length, " +
        "NULL::pg_catalog.int4 AS numeric_precision, NULL::pg_catalog.int4 AS numeric_precision_radix, " +
        "NULL::pg_catalog.int4 AS numeric_scale, NULL::pg_catalog.int4 AS datetime_precision, " +
        "NULL::pg_catalog.text AS interval_type, NULL::pg_catalog.int4 AS interval_precision, " +
        "pg_catalog.current_database() AS udt_catalog, nt.nspname AS udt_schema, t.typname AS udt_name, " +
        "CASE WHEN pg_catalog.pg_has_role(p.proowner,'USAGE') THEN pg_catalog.pg_get_function_arg_default(p.oid, x.position::pg_catalog.int4) END AS parameter_default " +
        "FROM pg_catalog.pg_namespace n JOIN pg_catalog.pg_proc p ON n.oid OPERATOR(pg_catalog.=) p.pronamespace " +
        "CROSS JOIN LATERAL pg_catalog.unnest(COALESCE(p.proallargtypes,CAST(p.proargtypes AS pg_catalog.oid ARRAY))) WITH ORDINALITY x(typeoid, position) " +
        "JOIN pg_catalog.pg_type t ON t.oid OPERATOR(pg_catalog.=) x.typeoid " +
        "JOIN pg_catalog.pg_namespace nt ON t.typnamespace OPERATOR(pg_catalog.=) nt.oid " +
        "LEFT JOIN LATERAL pg_catalog.unnest(p.proargnames) WITH ORDINALITY pn(name, position) ON pn.position OPERATOR(pg_catalog.=) x.position " +
        "LEFT JOIN LATERAL pg_catalog.unnest(p.proargmodes) WITH ORDINALITY pm(mode, position) ON pm.position OPERATOR(pg_catalog.=) x.position " +
        "WHERE " + Kind + " AND " + Visible + ") AS routine_parameters", [.. Filters, "ordinal_position"]);

    static (string, Type, bool)[] IdentityFields() =>
        [Text("ROUTINE_CATALOG", true), Text("ROUTINE_SCHEMA", true), Text("ROUTINE_NAME", true), Text("SPECIFIC_NAME", true)];
    static (string, Type, bool)[] TypeLimits() =>
        [LongNumber("CHARACTER_MAXIMUM_LENGTH"), LongNumber("CHARACTER_OCTET_LENGTH"), Number("NUMERIC_PRECISION"), Number("NUMERIC_PRECISION_RADIX"),
            Number("NUMERIC_SCALE"), Number("DATETIME_PRECISION"), Text("INTERVAL_TYPE"), Number("INTERVAL_PRECISION")];
}

