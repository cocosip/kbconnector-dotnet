namespace KingbaseConnector.Protocol;

// Binary result fields are converted to the text representation the existing codecs already own.
// Unsupported column types are left on the text result format; no unknown binary layout is guessed.
internal static class PgBinaryResultCodecs
{
    static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "bool", "int2", "int4", "int8", "oid", "float4", "float8", "text", "varchar", "bpchar",
        "bytea", "uuid", "numeric", "date", "time", "timetz", "timestamp", "timestamptz",
        "json", "jsonb", "bit", "varbit", "xml", "money", "binary", "varbinary", "sqlserver_money",
        "sqlserver_bit", "int16", "sbyte", "byte", "uint4", "uint8", "inet", "cidr", "macaddr", "macaddr8",
        "oracle_date", "sqlserver_date", "sqlserver_datetime", "sqlserver_datetime2", "sqlserver_smalldatetime",
        "sqlserver_time", "mysql_date", "mysql_datetime", "mysql_time", "mysql_timestamp", "mysql_year"
    };

    static string? Codec(PgTypeCatalog catalog, PgTypeDescription type)
    {
        var codec = new PgTextCodecs(catalog).EffectiveCodec(type);
        return Supported.Contains(codec) ? codec : null;
    }

    internal static bool Supports(PgTypeCatalog catalog, uint oid) =>
        catalog.ByOid.TryGetValue(oid, out var type) && Codec(catalog, type) is not null;

    internal static string ToText(PgTypeCatalog catalog, uint oid, ReadOnlySpan<byte> bytes)
    {
        if (!catalog.ByOid.TryGetValue(oid, out var type))
            throw new NotSupportedException("The binary PG result column type is not in the session catalog.");
        var codec = Codec(catalog, type) ?? throw new NotSupportedException("This binary PG result column type has no implemented decoder.");
        object value;
        try { value = PgBinaryCopyCodec.Decode(codec, bytes.ToArray()); }
        catch (Exception error) when (error is IOException or FormatException or OverflowException or ArgumentException or InvalidCastException)
        { throw new IOException("Invalid binary PG result value."); }
        string? text;
        try { text = new PgTextCodecs(catalog).Encode(oid, value); }
        catch (Exception error) when (error is FormatException or OverflowException or ArgumentException or InvalidCastException or NotSupportedException)
        { throw new IOException("Invalid binary PG result value."); }
        return text ?? throw new IOException("Invalid binary PG result value.");
    }
}
