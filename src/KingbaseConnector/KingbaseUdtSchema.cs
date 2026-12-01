using static KingbaseConnector.KingbaseObjectSchema;

namespace KingbaseConnector;

internal static class KingbaseUdtSchema
{
    const string Identity = "pg_catalog.current_database() AS udt_catalog, n.nspname AS udt_schema, t.typname AS udt_name, ";
    const string TypeFrom = " FROM pg_catalog.pg_type t JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) t.typnamespace ";
    const string Visible = "t.typisdefined AND NOT pg_catalog.pg_is_other_temp_schema(t.typnamespace) AND " +
        "(pg_catalog.pg_has_role(t.typowner,'USAGE') OR pg_catalog.has_type_privilege(t.oid,'USAGE'))";
    // The attribute's own type, resolving a domain to its base type, as the information_schema helpers expect.
    const string AttributeType = "CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN t.typbasetype ELSE a.atttypid END";
    const string AttributeMod = "CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN t.typtypmod ELSE a.atttypmod END";
    static readonly string[] Restrictions = ["Catalog", "Schema", "Type"];
    static readonly string[] Filters = ["udt_catalog", "udt_schema", "udt_name"];

    internal static readonly Definition[] All =
    [
        new("UserDefinedTypes", 3, Restrictions, Filters,
            [.. IdentityFields(), Text("TYPE_KIND_CODE", true), Text("TYPE_KIND", true), Text("OWNER", true),
                Text("BASE_TYPE_CATALOG"), Text("BASE_TYPE_SCHEMA"), Text("BASE_TYPE_NAME"), Text("DOMAIN_DEFAULT"), Flag("DOMAIN_IS_NULLABLE", false),
                .. TypeLimits(), .. CollationFields()],
            "(SELECT " + Identity + "t.typtype AS type_kind_code, CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'e'::pg_catalog.\"char\" THEN 'ENUM' " +
            "WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN 'DOMAIN' WHEN t.typtype OPERATOR(pg_catalog.=) 'c'::pg_catalog.\"char\" " +
            "THEN 'COMPOSITE' END AS type_kind, pg_catalog.pg_get_userbyid(t.typowner) AS owner, " +
            "d.udt_catalog AS base_type_catalog, d.udt_schema AS base_type_schema, d.udt_name AS base_type_name, d.domain_default, " +
            "CASE WHEN t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" THEN CASE WHEN t.typnotnull THEN 'NO' ELSE 'YES' END END AS domain_is_nullable, " +
            Limits("d") + ", d.collation_catalog, d.collation_schema, d.collation_name" + TypeFrom +
            "LEFT JOIN pg_catalog.pg_class c ON c.oid OPERATOR(pg_catalog.=) t.typrelid LEFT JOIN information_schema.domains d ON " +
            Exact("d.domain_schema", "n.nspname") + " AND " + Exact("d.domain_name", "t.typname") +
            " WHERE " + Visible + " AND (t.typtype OPERATOR(pg_catalog.=) 'e'::pg_catalog.\"char\" OR " +
            "t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" OR (t.typtype OPERATOR(pg_catalog.=) 'c'::pg_catalog.\"char\" AND " +
            "c.relkind OPERATOR(pg_catalog.=) 'c'::pg_catalog.\"char\"))) AS udt_metadata"),
        new("TypeAttributes", 4, [.. Restrictions, "Attribute"], [.. Filters, "attribute_name"],
            [.. IdentityFields(), Number("ORDINAL_POSITION", true), Text("ATTRIBUTE_NAME", true), Text("ATTRIBUTE_DEFAULT"), Flag("IS_NULLABLE"),
                Text("DATA_TYPE", true), .. TypeLimits(), Text("ATTRIBUTE_UDT_CATALOG", true), Text("ATTRIBUTE_UDT_SCHEMA", true), Text("ATTRIBUTE_UDT_NAME", true), .. CollationFields()],
            // The SQL Server mode has no information_schema.attributes view, so the attribute rows and their type
            // facts are derived from the catalog exactly as that view derives them.
            "(SELECT pg_catalog.current_database() AS udt_catalog, n.nspname AS udt_schema, c.relname AS udt_name, " +
            "a.attname AS attribute_name, a.attnum AS ordinal_position, " +
            "pg_catalog.pg_get_expr(ad.adbin, ad.adrelid) AS attribute_default, " +
            "CASE WHEN a.attnotnull OR (t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\" AND t.typnotnull) " +
            "THEN 'NO' ELSE 'YES' END AS is_nullable, " +
            "CASE WHEN t.typelem OPERATOR(pg_catalog.<>) 0::pg_catalog.oid AND t.typlen OPERATOR(pg_catalog.=) (-1)::pg_catalog.int2 " +
            "THEN 'ARRAY' WHEN nt.nspname OPERATOR(pg_catalog.=) 'pg_catalog'::pg_catalog.name " +
            "THEN pg_catalog.format_type(a.atttypid, NULL::pg_catalog.int4) ELSE 'USER-DEFINED' END AS data_type, " +
            "information_schema._pg_char_max_length(" + AttributeType + ", " + AttributeMod + ") AS character_maximum_length, " +
            "information_schema._pg_char_octet_length(" + AttributeType + ", " + AttributeMod + ") AS character_octet_length, " +
            "information_schema._pg_numeric_precision(" + AttributeType + ", " + AttributeMod + ") AS numeric_precision, " +
            "information_schema._pg_numeric_precision_radix(" + AttributeType + ", " + AttributeMod + ") AS numeric_precision_radix, " +
            "information_schema._pg_numeric_scale(" + AttributeType + ", " + AttributeMod + ") AS numeric_scale, " +
            "information_schema._pg_datetime_precision(" + AttributeType + ", " + AttributeMod + ") AS datetime_precision, " +
            "information_schema._pg_interval_type(" + AttributeType + ", " + AttributeMod + ") AS interval_type, " +
            "NULL::pg_catalog.int4 AS interval_precision, " +
            "CASE WHEN nco.nspname IS NOT NULL THEN pg_catalog.current_database() END AS collation_catalog, " +
            "nco.nspname AS collation_schema, co.collname AS collation_name, " +
            "pg_catalog.current_database() AS attribute_udt_catalog, nt.nspname AS attribute_udt_schema, t.typname AS attribute_udt_name " +
            "FROM pg_catalog.pg_attribute a " +
            "LEFT JOIN pg_catalog.pg_attrdef ad ON a.attrelid OPERATOR(pg_catalog.=) ad.adrelid AND a.attnum OPERATOR(pg_catalog.=) ad.adnum " +
            "JOIN pg_catalog.pg_class c ON a.attrelid OPERATOR(pg_catalog.=) c.oid " +
            "JOIN pg_catalog.pg_namespace n ON c.relnamespace OPERATOR(pg_catalog.=) n.oid " +
            "JOIN pg_catalog.pg_type t ON a.atttypid OPERATOR(pg_catalog.=) t.oid " +
            "JOIN pg_catalog.pg_namespace nt ON t.typnamespace OPERATOR(pg_catalog.=) nt.oid " +
            "LEFT JOIN (pg_catalog.pg_collation co JOIN pg_catalog.pg_namespace nco ON co.collnamespace OPERATOR(pg_catalog.=) nco.oid) " +
            "ON a.attcollation OPERATOR(pg_catalog.=) co.oid AND (nco.nspname OPERATOR(pg_catalog.<>) 'pg_catalog'::pg_catalog.name " +
            "OR co.collname OPERATOR(pg_catalog.<>) 'default'::pg_catalog.name) " +
            "WHERE c.relkind OPERATOR(pg_catalog.=) 'c'::pg_catalog.\"char\" AND a.attnum OPERATOR(pg_catalog.>) 0 AND NOT a.attisdropped " +
            "AND NOT pg_catalog.pg_is_other_temp_schema(n.oid) " +
            "AND (pg_catalog.pg_has_role(c.relowner,'USAGE') OR pg_catalog.has_type_privilege(c.reltype,'USAGE'))) AS udt_attributes",
            [.. Filters, "ordinal_position"]),
        new("EnumLabels", 4, [.. Restrictions, "Label"], [.. Filters, "enum_label"],
            [.. IdentityFields(), Number("ORDINAL_POSITION", true), Text("ENUM_LABEL", true)],
            "(SELECT " + Identity + "pg_catalog.row_number() OVER (PARTITION BY t.oid ORDER BY e.enumsortorder)::pg_catalog.int4 AS ordinal_position, " +
            "e.enumlabel AS enum_label" + TypeFrom + "JOIN pg_catalog.pg_enum e ON e.enumtypid OPERATOR(pg_catalog.=) t.oid WHERE " + Visible +
            " AND t.typtype OPERATOR(pg_catalog.=) 'e'::pg_catalog.\"char\") AS enum_labels", [.. Filters, "ordinal_position"]),
        new("DomainConstraints", 4, [.. Restrictions, "Constraint"], [.. Filters, "constraint_name"],
            [.. IdentityFields(), Text("CONSTRAINT_NAME", true), Text("CONSTRAINT_CATALOG", true), Text("CONSTRAINT_SCHEMA", true),
                Text("CONSTRAINT_TYPE_CODE", true), Text("CONSTRAINT_TYPE"), Flag("IS_DEFERRABLE"), Flag("INITIALLY_DEFERRED"), Flag("IS_VALIDATED"), Text("DEFINITION")],
            "(SELECT " + Identity + "c.conname AS constraint_name, pg_catalog.current_database() AS constraint_catalog, cn.nspname AS constraint_schema, " +
            "c.contype AS constraint_type_code, CASE WHEN c.contype OPERATOR(pg_catalog.=) 'c'::pg_catalog.\"char\" THEN 'CHECK' END AS constraint_type, " +
            Yes("c.condeferrable") + " AS is_deferrable, " + Yes("c.condeferred") + " AS initially_deferred, " + Yes("c.convalidated") + " AS is_validated, " +
            "CASE WHEN pg_catalog.pg_has_role(t.typowner,'USAGE') THEN pg_catalog.pg_get_constraintdef(c.oid,true) END AS definition" + TypeFrom +
            "JOIN pg_catalog.pg_constraint c ON c.contypid OPERATOR(pg_catalog.=) t.oid JOIN pg_catalog.pg_namespace cn ON " +
            "cn.oid OPERATOR(pg_catalog.=) c.connamespace WHERE " + Visible + " AND t.typtype OPERATOR(pg_catalog.=) 'd'::pg_catalog.\"char\") AS domain_constraints")
    ];

    static (string, Type, bool)[] IdentityFields() => [Text("UDT_CATALOG", true), Text("UDT_SCHEMA", true), Text("UDT_NAME", true)];
    static (string, Type, bool)[] TypeLimits() =>
        [LongNumber("CHARACTER_MAXIMUM_LENGTH"), LongNumber("CHARACTER_OCTET_LENGTH"), Number("NUMERIC_PRECISION"), Number("NUMERIC_PRECISION_RADIX"),
            Number("NUMERIC_SCALE"), Number("DATETIME_PRECISION"), Text("INTERVAL_TYPE"), Number("INTERVAL_PRECISION")];
    static (string, Type, bool)[] CollationFields() => [Text("COLLATION_CATALOG"), Text("COLLATION_SCHEMA"), Text("COLLATION_NAME")];
    static string Limits(string alias) => string.Join(", ", TypeLimits().Select(field => alias + "." + field.Item1.ToLowerInvariant()));
    static string Exact(string left, string right) => left + "::pg_catalog.text COLLATE pg_catalog.\"C\" OPERATOR(pg_catalog.=) " + right + "::pg_catalog.text";
    static string Yes(string expression) => "CASE WHEN " + expression + " THEN 'YES' ELSE 'NO' END";
}

