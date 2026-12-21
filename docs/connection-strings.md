# Connection Strings

`KingbaseConnection`, `KingbaseConnectionStringBuilder`, `KingbaseDataSource` and `KingbaseDataSourceBuilder` are configured with an ADO.NET connection string parsed by `KingbaseConnectionStringBuilder`. The builder validates each key and value: an unknown keyword, a malformed value, an out-of-range count or an invalid enum name throws `ArgumentException` instead of being silently ignored. Required settings and cross-setting constraints are checked by `Validate()`, on `Open` and by `KingbaseDataSourceBuilder.Build()`.

- Keywords are case-insensitive; spaces inside a keyword are optional, so `Maximum Pool Size` and `MaximumPoolSize` select the same setting.
- Canonical keys and aliases share one setting; when the same setting is assigned more than once, the last assignment wins.
- Booleans are `true` or `false`; enums match names only (numeric strings are rejected); integers use invariant culture; timeouts, lifetimes and intervals are seconds unless noted.
- `Host`, `Database` and `Username` are required and must not be blank.
- `Password` and `Client Certificate Password` are omitted from `ToString()` and `GetRedactedConnectionString()`. Other application values may still be present, so use an allowlist when logging configuration. `ConnectionString` still contains explicitly assigned values.
- Parsing failures throw `ArgumentException` without echoing values or secrets.

## Quick start

`Compatibility Mode` defaults to `Auto`: omit it or set `Compatibility Mode=Auto` to let the driver resolve the server mode from the verified server-mode probe. Explicit `PostgreSql`, `Oracle`, `MySql` or `SqlServer` requires that mode; a mismatch fails `Open`. `Auto` is only a configuration value that selects server SQL semantics and never changes the server mode. All four modes use PG-wire.

```csharp
using KingbaseConnector;

var builder = new KingbaseConnectionStringBuilder(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me");
builder.Validate();

await using var connection = new KingbaseConnection(builder.ConnectionString);
await connection.OpenAsync();
```

PostgreSQL mode with a private CA certificate:

```csharp
await using var connection = new KingbaseConnection(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me;" +
    "Compatibility Mode=PostgreSql;SSL Mode=VerifyFull;Root Certificate=/etc/ssl/kingbase-ca.crt");
await connection.OpenAsync();
```

Local development over plain transport (TLS defaults to `VerifyFull`; disable it only for local endpoints):

```csharp
await using var connection = new KingbaseConnection(
    "Host=127.0.0.1;Port=54321;Database=app;Username=app;Password=replace-me;" +
    "SSL Mode=Disable;Pooling=false");
await connection.OpenAsync();
```

Oracle mode with an explicit mode check, pooling, keepalive and automatic preparation:

```csharp
await using var connection = new KingbaseConnection(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me;" +
    "Compatibility Mode=Oracle;SSL Mode=VerifyFull;Pooling=true;" +
    "Minimum Pool Size=2;Maximum Pool Size=20;Connection Lifetime=600;" +
    "Keep Alive=30;Command Timeout=60;Max Auto Prepare=32;Auto Prepare Min Usages=3");
await connection.OpenAsync();
```

Several endpoints with ordered failover and role preference:

```csharp
await using var connection = new KingbaseConnection(
    "Host=kb1.example,kb2.example;Port=54321;Database=app;Username=app;Password=replace-me;" +
    "Target Session Attributes=PreferPrimary");
await connection.OpenAsync();
```

Mutual TLS with a PKCS#12 client certificate (PEM certificates with an optional `Client Key` require a modern .NET asset):

```csharp
await using var connection = new KingbaseConnection(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me;" +
    "SSL Mode=VerifyFull;Root Certificate=/etc/ssl/kingbase-ca.crt;" +
    "Client Certificate=/etc/ssl/client.pfx;Client Certificate Password=replace-me");
await connection.OpenAsync();
```

Data source with a password provider (owned by the builder after `Build()`):

```csharp
await using var source = new KingbaseDataSourceBuilder(
        "Host=db.example;Port=54321;Database=app;Username=app;Pooling=true")
    {
        PasswordProvider = async (context, cancellationToken) =>
            await secretStore.GetPasswordAsync(context.Username, cancellationToken)
    }
    .Build();

await using var connection = await source.OpenConnectionAsync();
```

Dependency injection:

```csharp
services.AddKingbaseConnection(
    "Host=db.example;Port=54321;Database=app;Username=app;Password=replace-me");
services.AddKingbaseDataSource(
    "Host=db.example;Port=54321;Database=app;Username=app;Pooling=true",
    (_, builder) => builder.PasswordProvider = passwordProvider);
```

`AddKingbaseConnection` registers transient, closed connections owned by the resolving scope. `AddKingbaseDataSource` registers a lazy container-owned singleton data source whose connections the caller disposes. `AddKeyedKingbaseDataSource` registers a keyed singleton data source and its keyed `DbDataSource` alias on the .NET 8/9/10 assets. Resolving a registration does not open a network connection.

## Keywords

### Connection and session

| Keyword | Default | Meaning |
| --- | --- | --- |
| `Host` (aliases `Server`, `Data Source`, `DataSource`; required) | - | Host name or comma-separated host list. Each entry must be nonempty and is trimmed. |
| `Port` | `54321` | Port `1`-`65535`: a comma-separated list with one port per host, or one shared port for every host. |
| `Database` (aliases `Initial Catalog`, `InitialCatalog`; required) | - | Database name. |
| `Username` (aliases `User ID`, `UserID`, `User Name`, `User`, `UID`; required) | - | Login user. |
| `Password` (alias `Pwd`) | empty | Login password. See [password and credential handling](#password-and-credential-handling) for fallbacks and redaction. |
| `Passfile` | empty | Password file consulted when no password is supplied; `PGPASSFILE` is used when this key is empty. No ambient `~/.pgpass` is read. |
| `Compatibility Mode` (alias `CompatibilityMode`) | `Auto` | `Auto`, `PostgreSql`, `Oracle`, `MySql` or `SqlServer`; selects server SQL semantics. All modes use PG-wire. |
| `Application Name` (alias `ApplicationName`) | empty | Optional application identifier. |
| `Search Path` (alias `SearchPath`) | empty | Startup search-path setting where supported by the server. |
| `Client Encoding` (alias `ClientEncoding`) | `UTF8` | Protocol text encoding. Only `UTF8` and `UTF-8` (case-insensitive) are accepted and normalized to `UTF8`. |
| `Timezone` (aliases `Time Zone`, `TimeZone`) | empty | Startup timezone setting where supported by the server. |
| `Target Session Attributes` (alias `TargetSessionAttributes`) | `Any` | Server role routing: `Any`, `Primary`, `Standby`, `ReadWrite`, `ReadOnly`, `PreferPrimary` or `PreferStandby`. Hyphens and spaces in values are ignored. Strict targets are revalidated before each new command; a post-open mismatch throws `IOException` and retires the session. |

### TLS and certificates

| Keyword | Default | Meaning |
| --- | --- | --- |
| `SSL Mode` (alias `SSLMode`) | `VerifyFull` | `Disable` permits unencrypted transport; `Require` requires encryption without certificate verification; `VerifyFull` requires encryption with a trusted certificate chain and matching hostname. |
| `Root Certificate` (alias `RootCertificate`) | empty | Private CA certificate file used as the trust anchor for `VerifyFull`; PEM bundles and DER certificates are supported. Rejected with any other `SSL Mode`. |
| `Client Certificate` (aliases `ClientCertificate`, `Certificate`, `SSL Certificate`, `SSLCertificate`) | empty | PKCS#12 (`.pfx`/`.p12`) file containing the client certificate and private key, or a PEM certificate/combined PEM file, for mutual TLS. Requires `SSL Mode=Require` or `VerifyFull`. PEM requires a modern (`net8.0`+) asset; Standard assets support PKCS#12 only. |
| `Client Certificate Password` (aliases `ClientCertificatePassword`, `Certificate Password`, `CertificatePassword`, `SSL Password`, `SSL Key Pass`) | empty | Password for the PKCS#12 file or an encrypted PEM private key. Requires `Client Certificate`. Omitted from `ToString()`/`GetRedactedConnectionString()`. |
| `Client Key` (aliases `ClientKey`, `SSL Key`, `SSLKey`) | empty | Optional PEM private-key file paired with a PEM `Client Certificate`; empty expects a combined PEM certificate/key file. Requires `Client Certificate`. |

Root and client certificate files are read when a new physical TLS session is created. Pooled reuse keeps its existing TLS session; clear the pool when new sessions must load a changed file. Missing, malformed or wrong-password files reject before TCP connect. Revocation checking is not supported.

### Pooling, timeouts and preparation

| Keyword | Default | Meaning |
| --- | --- | --- |
| `Pooling` | `true` | Enables provider-managed pooling. `false` creates a dedicated session for each open connection. |
| `Enlist` | `true` | Automatically enlists an opened connection in the ambient `Transaction.Current`. `false` opts out of automatic enlistment while explicit `EnlistTransaction` remains available. |
| `Minimum Pool Size` (aliases `Min Pool Size`, `MinPoolSize`) | `0` | Target number of idle pooled sessions. The pool warms and replenishes to this target within `Maximum Pool Size` capacity. Must not exceed `Maximum Pool Size`. |
| `Maximum Pool Size` (aliases `Max Pool Size`, `MaxPoolSize`) | `100` | Maximum concurrent pooled leases and configured pool capacity; at least `1`. |
| `Timeout` (aliases `Connection Timeout`, `ConnectionTimeout`) | `15` | Open timeout in seconds covering pool wait, initialization and validation. `0` disables the timeout. |
| `Command Timeout` (alias `CommandTimeout`) | `30` | Default command lifetime in seconds, including application pauses while a streaming reader is open. `0` means unlimited; individual commands can override it. |
| `Cleanup Timeout` (alias `CleanupTimeout`) | `5` | Bound in seconds for reader-close draining, rollback cleanup and session-retirement work that must synchronize independently of the command deadline; at least `1`. |
| `Connection Idle Lifetime` (alias `ConnectionIdleLifetime`) | `300` | Seconds an idle pooled session may remain before pruning. `0` disables idle expiry. |
| `Connection Pruning Interval` (alias `ConnectionPruningInterval`) | `10` | Background pool-pruning interval in seconds; at least `1`. |
| `Connection Lifetime` (alias `ConnectionLifetime`) | `0` | Maximum pooled session lifetime in seconds since creation. `0` disables age-based retirement. |
| `Keep Alive` (alias `KeepAlive`) | `0` | Interval in seconds for pool-idle SQL liveness probing. `0` disables heartbeat probes; a leased session is not interrupted. |
| `Tcp Keepalive` (alias `TcpKeepalive`) | `false` | Enables OS-level `SO_KEEPALIVE` on physical sockets using the platform default timeout/probe intervals. Independent of SQL keepalive. |
| `Max Auto Prepare` (alias `MaxAutoPrepare`) | `0` | Maximum automatically prepared statements per physical session, `0`-`64`. `0` disables automatic preparation. |
| `Auto Prepare Min Usages` (alias `AutoPrepareMinUsages`) | `5` | Number of successful executions of the same SQL/type signature before automatic preparation is attempted; at least `1`. |

### Enumerations

| Setting | Values |
| --- | --- |
| `Compatibility Mode` | `Auto`, `PostgreSql`, `Oracle`, `MySql`, `SqlServer` |
| `SSL Mode` | `Disable`, `Require`, `VerifyFull` |
| `Target Session Attributes` | `Any`, `Primary`, `Standby`, `ReadWrite`, `ReadOnly`, `PreferPrimary`, `PreferStandby` |

Enum names are case-insensitive. Values are parsed when assigned and invalid names throw immediately. `Auto` is only a configuration value; it never changes the server mode.

## Password and credential handling

Resolution order is: explicit `Password`, then `PGPASSWORD`, then the `Passfile` entry (or the `PGPASSFILE` file when `Passfile` is empty) matching host, port, database and user. Passfile entries support `*` wildcards, `\:`/`\\` escapes, comments and first-match selection; on Unix-like hosts a file accessible by group or other users is rejected.

`KingbaseDataSourceBuilder.PasswordProvider` supplies credentials instead of those sources and cannot be combined with an explicit `Password` (configuring both throws `ArgumentException` at `Build()`). The provider is invoked for each new physical session, sees the endpoint actually being tried and is not invoked for ordinary idle pool reuse. Returned passwords are kept out of connection strings, pool keys and logs.

`ToString()` and `GetRedactedConnectionString()` omit the explicit password and client-certificate password, but other application values may still be present; use an allowlist if logging configuration. `ConnectionString` itself contains explicitly assigned values when requested.

## Validation rules

The builder or `Validate()` rejects a configuration when:

- a required keyword is missing or blank (`Host`, `Database`, `Username`);
- a keyword is unknown or a value fails its type, range, enum or boolean check;
- a `Host` list entry is empty, or a `Port` list length differs from the host count and is not one shared port value;
- `Port` is outside `1`-`65535`, `Maximum Pool Size` is below `1`, or `Minimum Pool Size` exceeds `Maximum Pool Size`;
- `Root Certificate` is set with an `SSL Mode` other than `VerifyFull`;
- `Client Certificate` is set with `SSL Mode=Disable`, or `Client Certificate Password`/`Client Key` is set without `Client Certificate`;
- `Cleanup Timeout`, `Connection Pruning Interval` or `Auto Prepare Min Usages` is below `1`, or `Max Auto Prepare` is outside `0`-`64`;
- `Timeout`, `Command Timeout`, pool lifetime/size or keepalive values are negative;
- `Client Encoding` is anything other than `UTF8`/`UTF-8`;
- `Password` and `KingbaseDataSourceBuilder.PasswordProvider` are both configured.

Parsing failures throw `ArgumentException`; value failures name the offending setting and secret values are never echoed.

## See also

- [Feature guide](feature-guide.md) for detailed TLS, pooling, reader, transaction, COPY and LOB contracts.
- [Live testing](live-testing.md) for private server profiles and the environment variables the opt-in tests read.
- [Development progress](kbconnector-development-progress.md) for current evidence, delivered features and open limits.
- [Unified driver design](kbconnector-design.md) for architecture, pooling identity and compatibility decisions.
