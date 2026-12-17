using System.Data;
using System.Globalization;

namespace KingbaseConnector.Protocol;

/// <summary>Adapts native MySQL text results into the buffered PG-shaped result list used by KingbaseDataReader.</summary>
internal static class PgMySqlResultAdapter
{
    internal static IReadOnlyList<PgTextResult> Adapt(IReadOnlyList<PgMySqlResult> results, CommandBehavior behavior)
    {
        if (results is null) throw new ArgumentNullException(nameof(results));
        var catalog = PgTypeCatalog.MySqlText();
        var codecs = new PgTextCodecs(catalog);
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
                var columns = new List<PgColumnDescription>(result.Columns.Count);
                var types = new PgTypeDescription[result.Columns.Count];
                for (var i = 0; i < result.Columns.Count; i++)
                {
                    types[i] = TypeFor(catalog, result.ColumnDefinitions[i]);
                    columns.Add(new PgColumnDescription(result.Columns[i], 0, 0, types[i].Oid, types[i].Size, -1));
                }
                var rows = new List<IReadOnlyList<string?>>();
                for (var rowIndex = 0; rowIndex < result.Rows.Count; rowIndex++)
                {
                    if (singleRow && rowIndex > 0) break;
                    var row = new string?[result.Columns.Count];
                    for (var column = 0; column < row.Length; column++)
                    {
                        var value = PgMySqlValueConverter.Convert(result.ColumnDefinitions[column], result.RawRows[rowIndex][column]);
                        if (value is null) continue;
                        var type = types[column];
                        var converted = type.Name switch
                        {
                            "int2" => (object)System.Convert.ToInt16(value, CultureInfo.InvariantCulture),
                            "int4" => System.Convert.ToInt32(value, CultureInfo.InvariantCulture),
                            "int8" => System.Convert.ToInt64(value, CultureInfo.InvariantCulture),
                            "numeric" => value is ulong unsigned ? (decimal)unsigned : System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                            _ => value
                        };
                        row[column] = codecs.Encode(type.Oid, converted);
                    }
                    rows.Add(row);
                }
                adapted.Add(new PgTextResult(columns, rows, null, "ISO, MDY", "postgres"));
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

    static PgTypeDescription TypeFor(PgTypeCatalog catalog, PgMySqlColumn column)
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
