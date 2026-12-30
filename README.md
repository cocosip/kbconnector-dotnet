# KingbaseConnector

[![CI/CD](https://github.com/cocosip/kbconnector-dotnet/actions/workflows/ci-cd.yml/badge.svg)](https://github.com/cocosip/kbconnector-dotnet/actions/workflows/ci-cd.yml)
[![NuGet](https://img.shields.io/nuget/v/KingbaseConnector.svg)](https://www.nuget.org/packages/KingbaseConnector/)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

An independent, managed ADO.NET driver for KingbaseES V9. It exposes connections, commands, transactions, parameters, readers, batches, DataAdapters and pooling through the standard .NET data APIs.

KingbaseES PostgreSQL, Oracle, MySQL and SQL Server compatibility modes all speak PG-wire; `Compatibility Mode` selects the server SQL semantics. The driver does not implement the native MySQL client protocol.

The connector is a preview. Broad V9 feature coverage and four-mode LIVE acceptance are recorded against one private V9 deployment on Windows x64 (`net8.0`, `net9.0` and `net10.0`); full V9 release-gate acceptance, package-name/trademark review, other server builds and non-Windows runtimes remain open. See the [development progress tracker](docs/kbconnector-development-progress.md) for current evidence, delivered features and open limits.

Start with the [documentation index](docs/README.md):

- [Connection strings](docs/connection-strings.md): keywords, defaults, validation rules and examples.
- [Detailed feature guide](docs/feature-guide.md): COPY, LOBs, notifications, type bindings, readers, batches, routines, transactions and pooling contracts.
- [Development progress](docs/kbconnector-development-progress.md): current status, evidence, gaps and limits.
- [Unified driver design](docs/kbconnector-design.md): architecture, compatibility, types and design decisions.

## Packages

| Package | Version | Purpose |
| --- | --- | --- |
| `KingbaseConnector` | [![NuGet](https://img.shields.io/nuget/v/KingbaseConnector.svg)](https://www.nuget.org/packages/KingbaseConnector/) | Connections, commands, parameters, readers, transactions, batching, DataAdapters and pooling. |
| `KingbaseConnector.DependencyInjection` | [![NuGet](https://img.shields.io/nuget/v/KingbaseConnector.DependencyInjection.svg)](https://www.nuget.org/packages/KingbaseConnector.DependencyInjection/) | Optional dependency injection integration. |

Both packages target `netstandard2.0`, `netstandard2.1`, `net8.0`, `net9.0` and `net10.0`. Typed data sources are available on all five assets; `DbDataSource` integration is available on the .NET 8/9/10 assets.

## Usage

The example connects with `Auto` compatibility-mode discovery and binds the `:id` parameter. TLS defaults to `VerifyFull`; see [Connection strings](docs/connection-strings.md) for private-CA and local plain-transport settings.

```csharp
using KingbaseConnector;

await using var connection = new KingbaseConnection(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me");
await connection.OpenAsync();

using var command = new KingbaseCommand(
    "SELECT id, name FROM app_items WHERE id = :id", connection);
command.Parameters.AddWithValue("id", 42);
await using var reader = await command.ExecuteReaderAsync();
while (await reader.ReadAsync())
{
    Console.WriteLine($"{reader.GetInt32(0)}: {reader.GetString(1)}");
}
```

Use `ExecuteScalarAsync` for a single value and `ExecuteNonQueryAsync` for a statement that returns an affected-row count.

### Data sources and dependency injection

```csharp
using KingbaseConnector;

using var dataSource = new KingbaseDataSourceBuilder(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me;" +
    "SSL Mode=VerifyFull;Maximum Pool Size=20")
    .Build();

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
```

The optional `KingbaseConnector.DependencyInjection` package registers connections and data sources:

```csharp
using KingbaseConnector;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddKingbaseDataSource(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me");
await using var provider = services.BuildServiceProvider();
var source = provider.GetRequiredService<KingbaseDataSource>();
await using var connection = await source.OpenConnectionAsync(cancellationToken);
```

`AddKingbaseConnection` registers transient, closed connections owned by the resolving scope. `AddKingbaseDataSource` registers a lazy container-owned singleton data source whose connections are disposed by the caller. See [connection strings](docs/connection-strings.md) for the registration examples and password-provider configuration.

### Transactions and parameters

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

Parameters are bound separately from SQL. Use an explicit `KingbaseDbType` or `DataTypeName` for database types that cannot be inferred, including typed `NULL` values. Transactions support commit, rollback and savepoints; see the [feature guide](docs/feature-guide.md) for mode-specific contracts.

### Prepared commands and streaming readers

```csharp
using var query = new KingbaseCommand(
    "SELECT id, payload FROM app_items", connection);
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

`SequentialAccess` reads result rows and fields on demand. `GetStream` and `GetTextReader` consume large BLOB/text fields incrementally; scalar getters materialize the current field. See the [feature guide](docs/feature-guide.md) for reader, preparation and batch contracts.

## Protocol note

KingbaseES does not use the native MySQL client protocol in its four compatibility modes: Oracle, MySQL, PostgreSQL and SQL Server mode instances all speak PG-wire. Use `Compatibility Mode=MySql` when connecting to a MySQL-mode KingbaseES instance. There is no `Wire Protocol` setting and this connector does not implement the native MySQL client protocol.

Official Kingbase JDBC (`kingbase8`/PostgreSQL JDBC) and ADO.NET (`Kdbndp`) drivers also connect over PG-wire. Some newer KingbaseES MySQL-compatible versions document an optional server-side `kdb_mysql_protocol` plugin on a separate `extension_protocol_port` so standard MySQL clients can connect; that server extension is outside this connector's scope. See the [feature guide](docs/feature-guide.md) for details.

## Connection strings

Connection strings are accepted by `KingbaseConnection`, `KingbaseConnectionStringBuilder` and `KingbaseDataSourceBuilder`. Keys are case-insensitive, spaces inside a key are optional, and unknown keywords or invalid values throw `ArgumentException`. `Host`, `Database` and `Username` are required; `Compatibility Mode` defaults to `Auto`, `SSL Mode` defaults to `VerifyFull` and `Pooling` defaults to `true`. Plain-transport local development requires an explicit `SSL Mode=Disable`.

The [connection string reference](docs/connection-strings.md) documents every keyword, alias, default, enumeration value, validation rule and credential path, with examples for compatibility modes, private CAs, mutual TLS, pooling, multiple hosts, password providers and dependency injection.

## Preview scope and known limits

The preview covers the four PG-wire compatibility modes tested against one private V9 deployment. The [progress tracker](docs/kbconnector-development-progress.md) is the single maintained record of evidence and open limits; the main exclusions are:

- `ReturnValue` is not supported; SQL Server `CALL` has no INOUT row or return code, and Oracle package OUT/INOUT calls are blocked by the server.
- GSS/SSPI, SM4 password encryption/Chinese-cryptographic TLS, two-phase/distributed transactions and V8 support are not implemented. `SCRAM-SHA-256-PLUS` channel binding is implemented.
- Some typed binary layouts and extension families (for example remaining `reg*` layouts and `hstore`) remain on the server-text path or are unimplemented, and SQL Server `datetimeoffset`/`sys.smallmoney` were absent from the supplied profile.
- Letter-code money locales and broader pooling, fault, stress and non-Windows platform acceptance remain open.

## Build and test

The repository requires an SDK that supports `net10.0` and `.slnx`, plus the .NET 8/9/10 runtimes. Run:

```powershell
./eng/verify.ps1
```

This restores, builds, runs the offline tests, packs both packages and checks their assets. Tests do not contact a database by default. Real-server tests are opt-in and configured through process environment variables; see the [live testing guide](docs/live-testing.md).

The optional official-driver differential baseline is a separate LIVE opt-in and requires a private `KINGBASE_TEST_DIFFERENTIAL_OFFICIAL` DLL path; see the same guide for its environment variables and comparison scope.

## Documentation

| Document | Contents |
| --- | --- |
| [Documentation index](docs/README.md) | Entry point for all maintained documents and the current status summary |
| [Connection strings](docs/connection-strings.md) | All keys, aliases, defaults, enum values, validation rules and examples |
| [Detailed feature guide](docs/feature-guide.md) | COPY, LOBs, notifications, type bindings, readers, batches, routines, transactions and pooling contracts |
| [Live testing](docs/live-testing.md) | Private opt-in server profiles and test configuration |
| [Development progress](docs/kbconnector-development-progress.md) | Current status, evidence, gaps and incremental history |
| [Unified driver design](docs/kbconnector-design.md) | Architecture, compatibility, types and design decisions |
| [Feature and version matrix](docs/kbconnector-feature-matrix.md) | Stable feature IDs and acceptance requirements |
| [Development guide](docs/kbconnector-development.md) | Setup, implementation order and validation workflow |
| [CI/CD and releases](docs/ci-cd.md) | Offline gates, package consumption and NuGet publishing setup |
| [Official driver inventory](docs/reference/official-driver-inventory.json) | Paths and SHA-256 identities of the reference Kdbndp binaries |

Project documentation is maintained in English. Official reference DLLs are comparison inputs only and are excluded from product references and packages.

## License

[MIT](LICENSE). See [third-party notices](THIRD-PARTY-NOTICES.md).
