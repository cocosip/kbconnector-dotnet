using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using KingbaseConnector;
using KingbaseConnector.Tests.Differential;

// Isolated driver probe for G08: one process loads either the new driver or one official Kdbndp.dll.
try
{
    var options = ParseArguments(args);
    var request = JsonSerializer.Deserialize<DifferentialRequest>(File.ReadAllText(options.Request),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Empty request.");
    var response = new DifferentialResponse { Driver = options.Driver };
    DbConnection? connection = null;
    try
    {
        connection = options.Driver == "ours"
            ? new KingbaseConnection(request.ConnectionString)
            : CreateOfficialConnection(options.OfficialPath!, request.ConnectionString);
        connection.Open();
    }
    catch (Exception error)
    {
        response.OpenSqlState = SqlState(error);
        response.OpenErrorType = error.GetType().Name;
    }
    if (connection is { State: ConnectionState.Open })
    {
        try
        {
            foreach (var item in request.Cases)
                response.Cases.Add(ExecuteCase(connection, request.CommandTimeout, item));
        }
        finally { connection.Dispose(); }
    }
    var json = JsonSerializer.Serialize(response, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(options.Response, json);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("Differential probe failed: " + error.GetType().Name);
    return 2;
}

static ProbeOptions ParseArguments(string[] args)
{
    string? request = null, response = null, driver = null, official = null;
    for (var i = 0; i < args.Length; i++)
    {
        if (i + 1 >= args.Length) throw new ArgumentException("Probe arguments require values.");
        switch (args[i])
        {
            case "--request": request = args[++i]; break;
            case "--response": response = args[++i]; break;
            case "--driver": driver = args[++i]; break;
            case "--official": official = args[++i]; break;
            default: throw new ArgumentException("Unknown probe argument: " + args[i]);
        }
    }
    if (string.IsNullOrWhiteSpace(request) || string.IsNullOrWhiteSpace(response)) throw new ArgumentException("Request and response paths are required.");
    if (driver is not ("ours" or "official")) throw new ArgumentException("Driver must be ours or official.");
    if (driver == "official" && (string.IsNullOrWhiteSpace(official) || !File.Exists(official)))
        throw new ArgumentException("The official Kdbndp.dll path is required and must exist.");
    return new ProbeOptions(request, response, driver, official);
}

static DbConnection CreateOfficialConnection(string officialPath, string connectionString)
{
    var directory = Path.GetDirectoryName(Path.GetFullPath(officialPath))!;
    AssemblyLoadContext.Default.Resolving += (_, name) =>
    {
        var candidate = Path.Combine(directory, name.Name + ".dll");
        return File.Exists(candidate) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate) : null;
    };
    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(officialPath));
    var connectionType = assembly.GetType("Kdbndp.KdbndpConnection", throwOnError: true)
        ?? throw new InvalidOperationException("The official assembly has no Kdbndp.KdbndpConnection type.");
    try
    {
        return (DbConnection)(Activator.CreateInstance(connectionType, connectionString)
            ?? throw new InvalidOperationException("The official connection could not be created."));
    }
    catch (TargetInvocationException error) when (error.InnerException is not null)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
        throw;
    }
}

static DifferentialCaseResult ExecuteCase(DbConnection connection, int commandTimeout, DifferentialCase item)
{
    var result = new DifferentialCaseResult { Id = item.Id };
    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = item.Sql;
        command.CommandTimeout = commandTimeout;
        foreach (var parameter in item.Parameters)
            command.Parameters.Add(CreateParameter(command, parameter));
        using var reader = command.ExecuteReader();
        do
        {
            var set = new DifferentialResultSet();
            for (var index = 0; index < reader.FieldCount; index++)
            {
                var name = reader.GetName(index);
                var clrType = SafeFieldType(reader, index);
                var dataTypeName = SafeDataTypeName(reader, index);
                set.Columns.Add(new DifferentialColumn { Name = name, ClrType = clrType, DataTypeName = dataTypeName });
            }
            while (reader.Read())
            {
                var row = new List<DifferentialValue>(reader.FieldCount);
                for (var index = 0; index < reader.FieldCount; index++)
                    row.Add(ReadValue(reader, index));
                set.Rows.Add(row);
            }
            result.Results.Add(set);
        } while (reader.NextResult());
        result.Success = true;
    }
    catch (Exception error)
    {
        result.Success = false;
        result.SqlState = SqlState(error);
        result.ErrorType = error.GetType().Name;
    }
    return result;
}

static DbParameter CreateParameter(DbCommand command, DifferentialParameter item)
{
    var parameter = command.CreateParameter();
    parameter.ParameterName = item.Name;
    if (item.Kind == "null")
    {
        parameter.Value = DBNull.Value;
        if (!string.IsNullOrWhiteSpace(item.DbType) && Enum.TryParse<DbType>(item.DbType, true, out var dbType))
            parameter.DbType = dbType;
        return parameter;
    }
    parameter.Value = item.Kind switch
    {
        "text" => item.Value ?? "",
        "int32" => int.Parse(item.Value ?? "", CultureInfo.InvariantCulture),
        "int64" => long.Parse(item.Value ?? "", CultureInfo.InvariantCulture),
        "decimal" => decimal.Parse(item.Value ?? "", NumberStyles.Number, CultureInfo.InvariantCulture),
        "boolean" => bool.Parse(item.Value ?? ""),
        "double" => double.Parse(item.Value ?? "", NumberStyles.Float, CultureInfo.InvariantCulture),
        "datetime" => DateTime.Parse(item.Value ?? "", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        "bytea" => Convert.FromHexString(item.Value ?? ""),
        _ => throw new ArgumentException("Unknown differential parameter kind: " + item.Kind)
    };
    return parameter;
}

static DifferentialValue ReadValue(DbDataReader reader, int ordinal)
{
    if (reader.IsDBNull(ordinal)) return new DifferentialValue { IsNull = true };
    var value = reader.GetValue(ordinal);
    return new DifferentialValue
    {
        Value = FormatValue(value),
        ClrType = value.GetType().FullName ?? ""
    };
}

static string FormatValue(object? value) => value switch
{
    null => "",
    byte[] bytes => Convert.ToHexString(bytes),
    DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
    DateTimeOffset offset => offset.ToString("O", CultureInfo.InvariantCulture),
    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
    _ => value.ToString() ?? ""
};

static string SafeFieldType(DbDataReader reader, int ordinal)
{
    try { return reader.GetFieldType(ordinal)?.FullName ?? ""; }
    catch { return ""; }
}

static string SafeDataTypeName(DbDataReader reader, int ordinal)
{
    try { return reader.GetDataTypeName(ordinal) ?? ""; }
    catch { return ""; }
}

static string? SqlState(Exception error)
{
    if (error is DbException exception && !string.IsNullOrWhiteSpace(exception.SqlState)) return exception.SqlState;
    for (Exception? current = error; current is not null; current = current.InnerException)
    {
        var property = current.GetType().GetProperty("SqlState", BindingFlags.Public | BindingFlags.Instance);
        if (property?.GetValue(current) is string state && !string.IsNullOrWhiteSpace(state)) return state;
    }
    return null;
}

readonly record struct ProbeOptions(string Request, string Response, string Driver, string? OfficialPath);
