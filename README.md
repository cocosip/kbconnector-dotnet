# KingbaseConnector

KingbaseConnector is an independent, managed ADO.NET driver for KingbaseES. It targets V9.0 and exposes connections, commands, transactions, parameters, readers, batches, DataAdapters and pooling through the standard .NET data APIs.

PG-wire execution covers PostgreSQL, Oracle, MySQL and SQL Server compatibility modes. An explicit native MySQL wire backend is also available for a bounded implementation verified with loopback peers. This is an early development build: package identity and licensing are provisional, and complete server compatibility remains in progress. See the [development progress tracker](docs/kbconnector-development-progress.md) for delivered features, evidence and open limits.

## Requirements and verification

The core targets `netstandard2.0`, `netstandard2.1`, `net8.0`, `net9.0` and `net10.0`. Install an SDK that supports `net10.0` and `.slnx`, plus the .NET 8/9/10 runtimes, then run:

```powershell
./eng/verify.ps1
```

This restores, builds, runs offline tests, packs and checks the package assets. Tests do not contact a database by default. The separate [private live suite](docs/live-testing.md) reads process environment configuration.

## Quick start

```csharp
using KingbaseConnector;

var connectionString =
    "Host=localhost;Port=54321;Database=app;Username=user;Password=secret;" +
    "SSL Mode=Require";

await using var connection = new KingbaseConnection(connectionString);
await connection.OpenAsync(cancellationToken);

using var command = new KingbaseCommand(
    "SELECT id, name FROM app_items WHERE id = :id", connection);
command.Parameters.AddWithValue("id", 42);
await using var reader = await command.ExecuteReaderAsync(cancellationToken);
while (await reader.ReadAsync(cancellationToken))
{
    Console.WriteLine($"{reader.GetInt32(0)}: {reader.GetString(1)}");
}
```

Use `ExecuteScalarAsync` for a single value and `ExecuteNonQueryAsync` for a statement that returns an affected-row count.

The default wire protocol is PostgreSQL-derived PG-wire in all four compatibility modes. `CompatibilityMode` selects server SQL semantics; `Wire Protocol` selects the client protocol.

## DataSource and dependency injection

```csharp
using var dataSource = new KingbaseDataSourceBuilder(
    "Host=localhost;Port=54321;Database=app;Username=user;Password=secret;" +
    "SSL Mode=Require;Maximum Pool Size=20")
    .Build();

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
```

The optional `KingbaseConnector.DependencyInjection` package registers connections and DataSources:

```csharp
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddKingbaseDataSource(
    "Host=localhost;Port=54321;Database=app;Username=user;Password=secret;" +
    "SSL Mode=Require");
await using var provider = services.BuildServiceProvider();
var source = provider.GetRequiredService<KingbaseDataSource>();
await using var connection = await source.OpenConnectionAsync(cancellationToken);
```

## Transactions and parameters

```csharp
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

using var update = new KingbaseCommand(
    "UPDATE app_items SET amount = :amount WHERE id = :id", connection)
{
    Transaction = transaction
};
update.Parameters.AddWithValue("amount", 12.50m);
update.Parameters.AddWithValue("id", 42);
await update.ExecuteNonQueryAsync(cancellationToken);

await transaction.CommitAsync(cancellationToken);
```

Parameters are added to a `KingbaseParameterCollection` and bound separately from SQL. Use explicit `KingbaseDbType` or `DataTypeName` values for database types that cannot be inferred, including typed NULL values. Transactions support commit, rollback and savepoints; see the [feature guide](docs/feature-guide.md) for mode-specific contracts.

## Prepared commands and streaming readers

```csharp
using var query = new KingbaseCommand("SELECT id, payload FROM app_items", connection);
await query.PrepareAsync(cancellationToken);
await using var reader = await query.ExecuteReaderAsync(
    CommandBehavior.SequentialAccess, cancellationToken);
while (await reader.ReadAsync(cancellationToken))
{
    var id = reader.GetInt32(0);
    using var payload = reader.GetStream(1);
    await payload.CopyToAsync(destination, 81920, cancellationToken);
}

await query.UnprepareAsync(cancellationToken);
```

`SequentialAccess` reads result rows and fields on demand. For native MySQL Text commands, prepared handles use `COM_STMT_EXECUTE` binary rows; unprepared commands use `COM_QUERY`. `GetStream` and `GetTextReader` can consume large BLOB/text fields incrementally. Scalar getters materialize the current field. Native MySQL stored procedures (including `InputOutput`/`Output` mapping) and sequential batches can stream results on demand; batch procedure output parameters and batch SchemaOnly combinations remain open. Check the [progress tracker](docs/kbconnector-development-progress.md) before relying on mode-specific contracts.

## Native MySQL wire

Select the native backend explicitly:

```csharp
var connectionString =
    "Host=127.0.0.1;Port=3306;Database=app;Username=user;Password=secret;" +
    "Wire Protocol=MySql;SSL Mode=Require";
```

Native MySQL currently covers handshake/authentication, text and prepared binary execution, parameter binding, transactions, sequential and streaming readers, bounded pooling with warmup, continuous replenishment and Keep Alive heartbeats, stored-procedure user variables, preparation and batches. It is verified with loopback peers only; a real native MySQL server is still required for final acceptance. `Wire Protocol=MySql` requires an explicit `Port`.

## Connection string settings

Common settings; all canonical keys are case-insensitive and accept the common aliases listed in the [connection-string parameter reference](docs/connection-strings.md).

| Key | Default | Purpose |
| --- | --- | --- |
| `Host` | required | Host name or comma-separated host list |
| `Port` | `54321` | Port, comma-separated port list, or one port for every host |
| `Database` | required | Database name |
| `Username` | required | Login user |
| `Password` | empty | Password; may be supplied by `PGPASSWORD`, a passfile or a password provider |
| `Wire Protocol` | `PostgreSql` | `PostgreSql` or `MySql` |
| `Compatibility Mode` | `Auto` | `Auto`, `PostgreSql`, `Oracle`, `MySql` or `SqlServer` |
| `SSL Mode` | `VerifyFull` | `Disable`, `Require` or `VerifyFull` |
| `Root Certificate` | empty | Private CA file for `VerifyFull` |
| `Pooling` | `true` | Enable the provider connection pool |
| `Maximum Pool Size` | `100` | Maximum concurrent leases / configured pool capacity |
| `Minimum Pool Size` | `0` | Target idle count; warmed and replenished within available capacity |
| `Timeout` | `15` | Connection/open timeout in seconds; `0` is unlimited |
| `Command Timeout` | `30` | Default command lifetime in seconds; `0` is unlimited |
| `Cleanup Timeout` | `5` | Bounded synchronization/retirement budget in seconds |
| `Keep Alive` | `0` | Pool-idle SQL heartbeat interval in seconds; `0` disables it |
| `Tcp Keepalive` | `false` | Enable OS-level TCP keepalive on sockets |
| `Max Auto Prepare` | `0` | Maximum automatic prepared statements (0–64) |
| `Auto Prepare Min Usages` | `5` | Usage threshold before automatic preparation |
| `Connection Idle Lifetime` | `300` | Idle lifetime in seconds; `0` disables it |
| `Connection Lifetime` | `0` | Maximum pooled connection lifetime in seconds; `0` disables it |
| `Connection Pruning Interval` | `10` | Background pruning interval in seconds |
| `Application Name` | empty | Application identifier |
| `Client Encoding` | `UTF8` | Protocol encoding; `UTF8`/`UTF-8` only |
| `Search Path` | empty | Startup search path where supported |
| `Timezone` | empty | Startup timezone where supported |
| `Target Session Attributes` | `Any` | Primary/standby routing preference |

## Documentation

| Document | Contents |
| --- | --- |
| [Connection string parameters](docs/connection-strings.md) | All keys, aliases, defaults, enum values and validation rules |
| [Detailed feature guide](docs/feature-guide.md) | COPY, LOBs, notifications, type bindings, readers, batches, routines, transactions and pooling contracts |
| [Live testing](docs/live-testing.md) | Private opt-in server profiles and test configuration |
| [Development progress](docs/kbconnector-development-progress.md) | Current status, evidence, gaps and incremental history |
| [Unified driver design](docs/kbconnector-design.md) | Architecture, compatibility, types and design decisions |
| [Feature and version matrix](docs/kbconnector-feature-matrix.md) | Stable feature IDs and acceptance requirements |
| [Development guide](docs/kbconnector-development.md) | Setup, implementation order and validation workflow |
| [CI/CD and releases](docs/ci-cd.md) | Offline gates, package consumption and NuGet publishing setup |

Project documentation is maintained in English. Official reference DLLs are comparison inputs only and are excluded from product references and packages.
