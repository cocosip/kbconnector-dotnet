using System.Data;
using System.Globalization;

namespace KingbaseConnector.Protocol;

/// <summary>Adapts native MySQL results into the PG-shaped text representation used by KingbaseDataReader.</summary>
internal static class PgMySqlResultAdapter
{
    internal static IReadOnlyList<PgTextResult> Adapt(IReadOnlyList<PgMySqlResult> results, CommandBehavior behavior)
    {
        if (results is null) throw new ArgumentNullException(nameof(results));
        var singleResult = (behavior & (CommandBehavior.SingleResult | CommandBehavior.SingleRow)) != 0;
        var singleRow = (behavior & CommandBehavior.SingleRow) != 0;
        var adapted = new List<PgTextResult>();
        foreach (var result in results)
        {
            if (result.Columns.Count == 0)
            {
                adapted.Add(new PgTextResult(Array.Empty<PgColumnDescription>(), Array.Empty<IReadOnlyList<string?>>(),
                    "UPDATE " + result.AffectedRows.ToString(CultureInfo.InvariantCulture)));
            }
            else
            {
                var shape = new PgMySqlStreamShape(result.ColumnDefinitions);
                for (var rowIndex = 0; rowIndex < result.Rows.Count; rowIndex++)
                {
                    if (singleRow && rowIndex > 0) break;
                    shape.Rows.Add(shape.ConvertRow(result.RawRows[rowIndex]));
                }
                adapted.Add(shape.Header);
            }
            if (singleResult) break;
        }
        return adapted;
    }

    internal static IReadOnlyList<PgTextResult> AdaptSchemaOnly(IReadOnlyList<PgMySqlColumn> columns, CommandBehavior behavior)
    {
        if (columns is null) throw new ArgumentNullException(nameof(columns));
        if (columns.Count == 0) return Array.Empty<PgTextResult>();
        var names = new string[columns.Count];
        for (var i = 0; i < names.Length; i++) names[i] = columns[i].Name;
        return Adapt(new[] { new PgMySqlResult(names, Array.Empty<string?[]>(), 0, 0, columns) }, behavior);
    }

    internal static PgMySqlStreamShape CreateStreamShape(IReadOnlyList<PgMySqlColumn> definitions) => new(definitions);

    internal static PgTypeDescription TypeFor(PgTypeCatalog catalog, PgMySqlColumn column)
    {
        var clr = PgMySqlTypeMap.GetClrType(column);
        var name = clr == typeof(byte[]) ? "bytea"
            : clr == typeof(DateTime) ? "timestamp"
            : clr == typeof(TimeSpan) ? "interval"
            : clr == typeof(decimal) ? "numeric"
            : clr == typeof(float) ? "float4"
            : clr == typeof(double) ? "float8"
            : clr == typeof(sbyte) || clr == typeof(short) ? "int2"
            : clr == typeof(byte) || clr == typeof(ushort) || clr == typeof(int) ? "int4"
            : clr == typeof(uint) || clr == typeof(long) ? "int8"
            : clr == typeof(ulong) ? "numeric"
            : "text";
        return catalog.ByName["pg_catalog." + name];
    }
}

/// <summary>Incrementally converts raw native MySQL rows into the PG-shaped text representation used by the reader.</summary>
internal sealed class PgMySqlStreamShape
{
    internal readonly PgMySqlColumn[] Definitions;
    readonly PgTypeDescription[] _types;
    readonly PgTextCodecs _codecs;
    internal readonly List<IReadOnlyList<string?>> Rows = new();
    internal readonly PgTextResult Header;

    internal PgMySqlStreamShape(IReadOnlyList<PgMySqlColumn> definitions)
    {
        Definitions = definitions.ToArray();
        var catalog = PgTypeCatalog.MySqlText();
        _codecs = new PgTextCodecs(catalog);
        _types = new PgTypeDescription[Definitions.Length];
        var columns = new PgColumnDescription[Definitions.Length];
        for (var i = 0; i < Definitions.Length; i++)
        {
            _types[i] = PgMySqlResultAdapter.TypeFor(catalog, Definitions[i]);
            columns[i] = new PgColumnDescription(Definitions[i].Name, 0, 0, _types[i].Oid, _types[i].Size, -1);
        }
        Header = new PgTextResult(columns, Rows, null, "ISO, MDY", "postgres");
    }

    internal IReadOnlyList<string?> ConvertRow(IReadOnlyList<byte[]?> raw)
    {
        var row = new string?[Definitions.Length];
        for (var column = 0; column < row.Length; column++) row[column] = ConvertScalar(column, raw[column]);
        return row;
    }

    internal string? ConvertScalar(int column, byte[]? raw)
    {
        if (raw is null) return null;
        var value = PgMySqlValueConverter.Convert(Definitions[column], raw);
        if (value is null) return null;
        var type = _types[column];
        var converted = type.Name switch
        {
            "int2" => (object)System.Convert.ToInt16(value, CultureInfo.InvariantCulture),
            "int4" => System.Convert.ToInt32(value, CultureInfo.InvariantCulture),
            "int8" => System.Convert.ToInt64(value, CultureInfo.InvariantCulture),
            "numeric" => value is ulong unsigned ? (decimal)unsigned : System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            _ => value
        };
        return _codecs.Encode(type.Oid, converted);
    }
}
