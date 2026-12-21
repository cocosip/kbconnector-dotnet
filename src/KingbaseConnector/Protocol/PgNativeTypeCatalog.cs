namespace KingbaseConnector.Protocol;

internal static class PgNativeTypeCatalog
{
    static readonly string[] Names = ["varcharbyte", "bpcharbyte", "nchar", "nvarchar", "bit", "tinyint", "uint4", "uint8", "binary", "varbinary",
        "date", "datetime", "datetime2", "smalldatetime", "time", "timestamp", "year", "blob", "clob", "nclob", "money",
        // Mode-native alias domains: a proven base scalar behind the mode's spelling (E117).
        "ora_date", "sysname", "json", "int1", "int3", "mediumint", "middleint", "mediumtext", "longtext", "tinytext",
        "uniqueidentifier",
        "longblob", "mediumblob", "tinyblob",
        "simple_integer", "SIMPLE_INTEGER", "binary_integer", "BINARY_INTEGER", "natural", "NATURAL", "naturaln", "NATURALN",
        "positive", "POSITIVE", "positiven", "POSITIVEN", "signtype", "SIGNTYPE", "simple_float", "SIMPLE_FLOAT",
        "simple_double", "SIMPLE_DOUBLE", "string", "STRING", "dbms_id", "DBMS_ID", "dbms_id_30", "DBMS_ID_30",
        "dbms_quoted_id", "DBMS_QUOTED_ID", "dbms_quoted_id_30", "DBMS_QUOTED_ID_30",
        "time_unconstrained", "TIME_UNCONSTRAINED", "time_tz_unconstrained", "TIME_TZ_UNCONSTRAINED",
        "timestamp_unconstrained", "TIMESTAMP_UNCONSTRAINED", "timestamp_ltz_unconstrained", "TIMESTAMP_LTZ_UNCONSTRAINED",
        "timestamp_tz_unconstrained", "TIMESTAMP_TZ_UNCONSTRAINED", "yminterval", "dsinterval"];
    const string LobPredicate = "(pg_catalog.nameeq(t.typname,'blob'::pg_catalog.name) OR pg_catalog.nameeq(t.typname,'clob'::pg_catalog.name) OR pg_catalog.nameeq(t.typname,'nclob'::pg_catalog.name))";
    readonly struct Spec(string codec, short size, char category, string input, string output, char kind = 'b', string? baseType = null,
        bool internalIo = true)
    {
        internal string Codec { get; } = codec;
        internal short Size { get; } = size;
        internal char Category { get; } = category;
        internal string Input { get; } = input;
        internal string Output { get; } = output;
        internal char Kind { get; } = kind;
        internal string? Base { get; } = baseType;
        // A native C-language type (SQL Server uniqueidentifier) has exact IO names but not the internal-language flag.
        internal bool InternalIo { get; } = internalIo;
    }
    static string Sql(KingbaseCompatibilityMode mode) => "SELECT t.oid,t.typnamespace,n.nspname,t.typname,t.typlen,t.typtype,t.typcategory,t.typisdefined,t.typbasetype,t.typelem,t.typarray,t.typtypmod," +
        "ni.nspname::pg_catalog.text OPERATOR(pg_catalog.||) '.'::pg_catalog.text OPERATOR(pg_catalog.||) pi.proname::pg_catalog.text," +
        "no.nspname::pg_catalog.text OPERATOR(pg_catalog.||) '.'::pg_catalog.text OPERATOR(pg_catalog.||) po.proname::pg_catalog.text," +
        "(li.lanname OPERATOR(pg_catalog.=) 'internal'::pg_catalog.name AND lo.lanname OPERATOR(pg_catalog.=) 'internal'::pg_catalog.name),(rt.rolsuper AND rn.rolsuper) " +
        "FROM sys_catalog.sys_type t JOIN sys_catalog.sys_namespace n ON n.oid OPERATOR(pg_catalog.=) t.typnamespace " +
        "JOIN sys_catalog.sys_proc pi ON pi.oid OPERATOR(pg_catalog.=) t.typinput JOIN sys_catalog.sys_namespace ni ON ni.oid OPERATOR(pg_catalog.=) pi.pronamespace " +
        "JOIN sys_catalog.sys_proc po ON po.oid OPERATOR(pg_catalog.=) t.typoutput JOIN sys_catalog.sys_namespace no ON no.oid OPERATOR(pg_catalog.=) po.pronamespace " +
        "JOIN sys_catalog.sys_language li ON li.oid OPERATOR(pg_catalog.=) pi.prolang JOIN sys_catalog.sys_language lo ON lo.oid OPERATOR(pg_catalog.=) po.prolang " +
        "JOIN pg_catalog.pg_roles rt ON rt.oid OPERATOR(pg_catalog.=) t.typowner JOIN pg_catalog.pg_roles rn ON rn.oid OPERATOR(pg_catalog.=) n.nspowner " +
        "WHERE ((n.nspname OPERATOR(pg_catalog.=) 'sys'::pg_catalog.name" + (mode == KingbaseCompatibilityMode.Oracle ? " AND NOT " + LobPredicate : "") + ")" +
        (mode == KingbaseCompatibilityMode.Oracle ? " OR (n.nspname OPERATOR(pg_catalog.=) 'pg_catalog'::pg_catalog.name AND " + LobPredicate + ")" : "") +
        ") AND t.typisdefined AND (" +
        string.Join(" OR ", Names.Select(name => "pg_catalog.nameeq(t.typname,'" + name + "'::pg_catalog.name)")) + ")";

    internal static async Task AddAsync(PgQuerySession session, PgIdentityResult identity,
        Dictionary<uint, PgTypeDescription> byOid, Dictionary<string, PgTypeDescription> byName, HashSet<uint> seenOids, CancellationToken token)
    {
        PgTypeCatalog.CheckMode(session, identity);
        IReadOnlyList<PgTextResult> results;
        try { results = await session.ExecuteAsync(Sql(identity.EffectiveMode), token).ConfigureAwait(false); }
        catch (PgQueryException error) when (!session.IsDisposed && session.TransactionStatus == PgTransactionStatus.Idle &&
            ReferenceEquals(session.CommandRejection, error.ServerError) &&
            error.ServerError.SqlState is "42501" or "42P01" or "42703" or "42883" or "0A000")
        {
            token.ThrowIfCancellationRequested(); PgTypeCatalog.CheckMode(session, identity); return;
        }
        if (session.TransactionStatus != PgTransactionStatus.Idle || results.Count != 1 || results[0].Columns.Count != 16 || results[0].Rows.Count > Names.Length ||
            results[0].CommandTag != "SELECT " + results[0].Rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw PgTypeCatalog.InvalidCatalog();
        PgTypeCatalog.CheckMode(session, identity);
        uint? namespaceOid = null;
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var nativeOids = new HashSet<uint>();
        foreach (var row in results[0].Rows)
        {
            if (row.Count != 16 || row.Any(value => value is null) || !Names.Contains(row[3], StringComparer.Ordinal)) throw PgTypeCatalog.InvalidCatalog();
            var lob = row[3] is "blob" or "clob" or "nclob";
            var schema = identity.EffectiveMode == KingbaseCompatibilityMode.Oracle && lob && row[2] == "pg_catalog" ? "pg_catalog" : "sys";
            var type = PgTypeCatalog.ReadType(row, schema); var pgNamespace = byName["pg_catalog.text"].NamespaceOid;
            if ((schema == "pg_catalog" ? type.NamespaceOid != pgNamespace : type.NamespaceOid == pgNamespace || (namespaceOid.HasValue && namespaceOid.Value != type.NamespaceOid)))
                throw PgTypeCatalog.InvalidCatalog();
            // The base catalog now lists every base, domain and composite type by text; a native row refines that entry.
            var name = schema + "." + type.Name;
            if (byOid.TryGetValue(type.Oid, out var loaded) &&
                (loaded.Kind != type.Kind || loaded.BaseTypeOid != type.BaseTypeOid || loaded.ElementTypeOid != type.ElementTypeOid ||
                 loaded.Size != type.Size || loaded.NamespaceOid != type.NamespaceOid || loaded.Name != type.Name))
                throw PgTypeCatalog.InvalidCatalog();
            if (byName.TryGetValue(name, out var named) && named.Oid != type.Oid) throw PgTypeCatalog.InvalidCatalog();
            // The base catalog reserves every OID it reported, including rows it skipped for a mismatched layout.
            if (!byOid.ContainsKey(type.Oid) && !seenOids.Add(type.Oid)) throw PgTypeCatalog.InvalidCatalog();
            if (!nativeOids.Add(type.Oid)) throw PgTypeCatalog.InvalidCatalog();
            if (!seenNames.Add(name)) throw PgTypeCatalog.InvalidCatalog();
            if (schema == "sys") namespaceOid = type.NamespaceOid;
            if (identity.EffectiveMode == KingbaseCompatibilityMode.Oracle && lob && schema != "pg_catalog") continue;
            var internalIo = Flag(row[14]!); var trustedOwner = Flag(row[15]!);
            var spec = Specification(identity.EffectiveMode, type.Name);
            if (spec is not { } supported || (!internalIo && supported.InternalIo) || !trustedOwner || type.Kind != supported.Kind || type.ElementTypeOid != 0 ||
                type.Size != supported.Size || type.Category != supported.Category || row[12] != supported.Input || row[13] != supported.Output) continue;
            if (supported.Base is { } baseName)
            {
                // An alias domain may sit on a native domain (MySQL's longblob over sys.blob), so a 'd' base is allowed
                // when it has its own link, while a plain 'b' base must be the root.
                if (!byName.TryGetValue(baseName, out var baseType) || type.BaseTypeOid != baseType.Oid || baseType.Kind is not ('b' or 'd') ||
                    baseType.ElementTypeOid != 0 || baseType.Size != type.Size || baseType.Category != type.Category ||
                    baseType.Kind == 'b' && baseType.BaseTypeOid != 0) continue;
            }
            else if (type.BaseTypeOid != 0) continue;
            type = PgTypeCatalog.ReadType(row, schema, supported.Codec);
            byOid[type.Oid] = type; byName[name] = type;
        }
    }

    static Spec? Specification(KingbaseCompatibilityMode mode, string name) => name switch
    {
        "blob" when mode is KingbaseCompatibilityMode.Oracle or KingbaseCompatibilityMode.MySql => new("bytea", -1, 'U', "pg_catalog.byteain", "pg_catalog.blobout", 'd', "pg_catalog.bytea"),
        "clob" or "nclob" when mode is KingbaseCompatibilityMode.Oracle or KingbaseCompatibilityMode.MySql => new("text", -1, 'S', "pg_catalog.textin", "pg_catalog.textout", 'd', "pg_catalog.text"),
        "varcharbyte" => new("varchar", -1, 'S', "sys.varcharbytein", "sys.varcharbyteout"),
        "binary" when mode == KingbaseCompatibilityMode.MySql => new("binary", -1, 'S', "sys.binaryin", "sys.binaryout"),
        "varbinary" when mode == KingbaseCompatibilityMode.MySql => new("varbinary", -1, 'S', "sys.varbinaryin", "sys.varbinaryout"),
        "binary" when mode == KingbaseCompatibilityMode.SqlServer => new("binary", -1, 'U', "sys.sqlserver_binaryin", "sys.sqlserver_binaryout"),
        "money" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_money", 8, 'N', "sys.sqlserver_money_in", "sys.sqlserver_money_out"),
        "varbinary" when mode == KingbaseCompatibilityMode.SqlServer => new("varbinary", -1, 'U', "sys.sqlserver_varbinaryin", "sys.sqlserver_varbinaryout"),
        "bpcharbyte" => new("bpchar", -1, 'S', "sys.bpcharbytein", "sys.bpcharbyteout"),
        "nchar" when mode == KingbaseCompatibilityMode.SqlServer => new("bpchar", -1, 'S', "sys.nchar_in", "sys.nchar_out"),
        "nvarchar" when mode == KingbaseCompatibilityMode.SqlServer => new("varchar", -1, 'S', "sys.nvarchar_in", "sys.nvarchar_out"),
        "bit" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_bit", 1, 'B', "sys.sqlserver_bit_in", "sys.sqlserver_bit_out"),
        "bit" when mode == KingbaseCompatibilityMode.MySql => new("mysql_bit", -1, 'V', "sys.mysql_bit_in", "sys.mysql_bit_out"),
        "tinyint" when mode == KingbaseCompatibilityMode.SqlServer => new("byte", 1, 'N', "sys.sqlserver_tinyint_in", "sys.sqlserver_tinyint_out"),
        "tinyint" when mode == KingbaseCompatibilityMode.MySql => new("sbyte", 1, 'N', "pg_catalog.tinyintin", "pg_catalog.tinyintout"),
        "uint4" when mode == KingbaseCompatibilityMode.MySql => new("uint4", 4, 'N', "pg_catalog.uint4in", "pg_catalog.uint4out"),
        "uint8" when mode == KingbaseCompatibilityMode.MySql => new("uint8", 8, 'N', "pg_catalog.uint8in", "pg_catalog.uint8out"),
        "date" when mode == KingbaseCompatibilityMode.Oracle => new("oracle_date", 8, 'D', "pg_catalog.ora_date_in", "sys.ora_date_out", 'd', "pg_catalog.timestamp"),
        // The Oracle-compatibility DATE alias keeps the same whole-second calendar as sys.date.
        "ora_date" when mode == KingbaseCompatibilityMode.Oracle => new("oracle_date", 8, 'D', "pg_catalog.domain_in", "sys.ora_date_out", 'd', "sys.date"),
        "ora_date" when mode == KingbaseCompatibilityMode.MySql => new("oracle_date", 8, 'D', "pg_catalog.domain_in", "sys.ora_date_out", 'd', "pg_catalog.timestamp"),
        "sysname" when mode == KingbaseCompatibilityMode.SqlServer => new("varchar", -1, 'S', "pg_catalog.domain_in", "sys.nvarchar_out", 'd', "sys.nvarchar"),
        "uniqueidentifier" when mode == KingbaseCompatibilityMode.SqlServer =>
            new("uuid", 16, 'U', "sys.uniqueidentifier_in", "sys.uniqueidentifier_out", internalIo: false),
        "string" or "STRING" or "dbms_id" or "DBMS_ID" or "dbms_id_30" or "DBMS_ID_30" or "dbms_quoted_id" or "DBMS_QUOTED_ID" or
            "dbms_quoted_id_30" or "DBMS_QUOTED_ID_30" =>
            new("varchar", -1, 'S', "pg_catalog.domain_in", "pg_catalog.varcharout", 'd', "pg_catalog.varchar"),
        "simple_integer" or "SIMPLE_INTEGER" or "binary_integer" or "BINARY_INTEGER" or "natural" or "NATURAL" or "naturaln" or "NATURALN" or
            "positive" or "POSITIVE" or "positiven" or "POSITIVEN" or "signtype" or "SIGNTYPE" or "int1" or "int3" or "mediumint" or "middleint" =>
            new("int4", 4, 'N', "pg_catalog.domain_in", "pg_catalog.int4out", 'd', "pg_catalog.int4"),
        "simple_float" or "SIMPLE_FLOAT" => new("float4", 4, 'N', "pg_catalog.domain_in", "pg_catalog.float4out", 'd', "pg_catalog.float4"),
        "simple_double" or "SIMPLE_DOUBLE" => new("float8", 8, 'N', "pg_catalog.domain_in", "pg_catalog.float8out", 'd', "pg_catalog.float8"),
        "time_unconstrained" or "TIME_UNCONSTRAINED" => new("time", 8, 'D', "pg_catalog.domain_in", "pg_catalog.time_out", 'd', "pg_catalog.time"),
        "time_tz_unconstrained" or "TIME_TZ_UNCONSTRAINED" => new("timetz", 12, 'D', "pg_catalog.domain_in", "pg_catalog.timetz_out", 'd', "pg_catalog.timetz"),
        "timestamp_unconstrained" or "TIMESTAMP_UNCONSTRAINED" or "timestamp_ltz_unconstrained" or "TIMESTAMP_LTZ_UNCONSTRAINED" =>
            new("timestamp", 8, 'D', "pg_catalog.domain_in", "pg_catalog.timestamp_out", 'd', "pg_catalog.timestamp"),
        "timestamp_tz_unconstrained" or "TIMESTAMP_TZ_UNCONSTRAINED" =>
            new("timestamptz", 8, 'D', "pg_catalog.domain_in", "pg_catalog.timestamptz_out", 'd', "pg_catalog.timestamptz"),
        "mediumtext" or "longtext" or "tinytext" => new("text", -1, 'S', "pg_catalog.domain_in", "pg_catalog.textout", 'd', "pg_catalog.text"),
        "longblob" or "mediumblob" or "tinyblob" => new("bytea", -1, 'U', "pg_catalog.domain_in", "pg_catalog.blobout", 'd', "sys.blob"),
        "json" when mode == KingbaseCompatibilityMode.MySql => new("jsonb", -1, 'U', "pg_catalog.domain_in", "pg_catalog.jsonb_out", 'd', "pg_catalog.jsonb"),
        "date" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_date", 4, 'D', "sys.sqlserver_date_in", "sys.sqlserver_date_out"),
        "datetime" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_datetime", 8, 'D', "sys.sqlserver_datetime_in", "sys.sqlserver_datetime_out"),
        "datetime2" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_datetime2", 8, 'D', "sys.sqlserver_datetime2_in", "sys.sqlserver_datetime2_out"),
        "smalldatetime" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_smalldatetime", 8, 'D', "sys.sqlserver_smalldatetime_in", "sys.sqlserver_smalldatetime_out"),
        "time" when mode == KingbaseCompatibilityMode.SqlServer => new("sqlserver_time", 8, 'D', "sys.sqlserver_time_in", "sys.sqlserver_time_out"),
        "date" when mode == KingbaseCompatibilityMode.MySql => new("mysql_date", 4, 'D', "sys.mysql_date_in", "sys.mysql_date_out"),
        "datetime" when mode == KingbaseCompatibilityMode.MySql => new("mysql_datetime", 8, 'D', "sys.mysql_datetime_in", "sys.mysql_datetime_out"),
        "timestamp" when mode == KingbaseCompatibilityMode.MySql => new("mysql_timestamp", 8, 'D', "sys.mysql_timestamp_in", "sys.mysql_timestamp_out"),
        "time" when mode == KingbaseCompatibilityMode.MySql => new("mysql_time", 8, 'D', "sys.mysql_time_in", "sys.mysql_time_out"),
        "year" when mode == KingbaseCompatibilityMode.MySql => new("mysql_year", 4, 'N', "pg_catalog.domain_in", "pg_catalog.int4out", 'd', "pg_catalog.int4"),
        "yminterval" when mode == KingbaseCompatibilityMode.Oracle =>
            new("oracle_yminterval", 16, 'T', "sys.yminterval_in", "sys.yminterval_out"),
        "dsinterval" when mode == KingbaseCompatibilityMode.Oracle =>
            new("oracle_dsinterval", 16, 'T', "sys.dsinterval_in", "sys.dsinterval_out"),
        _ => null
    };
    static bool Flag(string value) => value.ToLowerInvariant() switch
    { "t" or "true" => true, "f" or "false" => false, _ => throw PgTypeCatalog.InvalidCatalog() };
}
