namespace KingbaseConnector.Protocol;

/// <summary>Maps MySQL wire column type codes and flags to CLR and provider types.</summary>
internal static class PgMySqlTypeMap
{
    internal const ushort UnsignedFlag = 0x0020;
    internal const ushort BinaryFlag = 0x0080;
    internal const ushort BlobFlag = 0x0010;
    internal const ushort EnumFlag = 0x0100;
    internal const ushort SetFlag = 0x0800;
    const byte BinaryCharacterSet = 63;

    internal static bool IsUnsigned(PgMySqlColumn column) => (column.Flags & UnsignedFlag) != 0;
    internal static bool IsBinary(PgMySqlColumn column) =>
        (column.Flags & BinaryFlag) != 0 || column.CharacterSet == BinaryCharacterSet;

    internal static Type GetClrType(PgMySqlColumn column)
    {
        if (column is null) throw new ArgumentNullException(nameof(column));
        return column.TypeCode switch
        {
            0 or 246 => typeof(decimal), // DECIMAL, NEWDECIMAL
            1 => IsUnsigned(column) ? typeof(byte) : typeof(sbyte),
            2 => IsUnsigned(column) ? typeof(ushort) : typeof(short),
            3 or 9 => IsUnsigned(column) ? typeof(uint) : typeof(int), // LONG, INT24
            4 => typeof(float),
            5 => typeof(double),
            6 => typeof(object), // NULL
            7 or 10 or 12 or 14 or 17 or 18 => typeof(DateTime), // TIMESTAMP/DATE/DATETIME/NEWDATE/2
            8 => IsUnsigned(column) ? typeof(ulong) : typeof(long),
            11 or 19 => typeof(TimeSpan), // TIME/TIME2
            13 => typeof(int), // YEAR
            245 => typeof(string), // JSON
            15 or 253 or 254 => IsBinary(column) && !IsEnumOrSet(column) ? typeof(byte[]) : typeof(string),
            16 => typeof(ulong), // BIT text representation
            247 or 248 => typeof(string), // ENUM/SET names
            249 or 250 or 251 or 252 or 255 => typeof(byte[]), // BLOB family / GEOMETRY
            _ => typeof(string)
        };
    }

    internal static KingbaseDbType GetProviderType(PgMySqlColumn column)
    {
        if (column is null) throw new ArgumentNullException(nameof(column));
        return column.TypeCode switch
        {
            0 or 246 => KingbaseDbType.Numeric,
            1 => IsUnsigned(column) ? KingbaseDbType.UnsignedTinyint : KingbaseDbType.SignedTinyint,
            2 => IsUnsigned(column) ? KingbaseDbType.UnsignedInteger : KingbaseDbType.Smallint,
            3 or 9 => IsUnsigned(column) ? KingbaseDbType.UnsignedInteger : KingbaseDbType.Integer,
            4 => KingbaseDbType.Real,
            5 => KingbaseDbType.Double,
            6 => KingbaseDbType.Text,
            7 or 10 or 12 or 14 or 17 or 18 => KingbaseDbType.Timestamp,
            8 => IsUnsigned(column) ? KingbaseDbType.UnsignedBigint : KingbaseDbType.Bigint,
            11 or 19 => KingbaseDbType.Time,
            13 => KingbaseDbType.Integer,
            15 or 253 => IsBinary(column) && !IsEnumOrSet(column) ? KingbaseDbType.Bytea : KingbaseDbType.Varchar,
            254 => IsBinary(column) && !IsEnumOrSet(column) ? KingbaseDbType.Bytea : KingbaseDbType.Char,
            245 => KingbaseDbType.Json,
            16 => KingbaseDbType.Bit,
            247 or 248 => KingbaseDbType.Text,
            249 or 250 or 251 or 252 or 255 => KingbaseDbType.Bytea,
            _ => KingbaseDbType.Text
        };
    }

    internal static bool IsEnumOrSet(PgMySqlColumn column) =>
        (column.Flags & (EnumFlag | SetFlag)) != 0 || column.TypeCode is 247 or 248;

    internal static bool IsBlobOrGeometry(PgMySqlColumn column) =>
        (column.Flags & BlobFlag) != 0 || column.TypeCode is 249 or 250 or 251 or 252 or 255;
}
