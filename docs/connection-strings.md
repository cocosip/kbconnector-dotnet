# Connection String Parameters

KingbaseConnector accepts ADO.NET connection strings through `KingbaseConnection`, `KingbaseConnectionStringBuilder` and `KingbaseDataSourceBuilder`. Keys are case-insensitive. Spaces inside a key are optional, so `Maximum Pool Size` and `MaximumPoolSize` select the same setting. Unknown keys and invalid values throw `ArgumentException` during parsing or validation.

All KingbaseES compatibility modes connect over PG-wire. `Compatibility Mode=MySql` selects MySQL SQL semantics; this connector has no `Wire Protocol` setting and does not implement native MySQL protocol.

## All parameters

| Key | Aliases / accepted forms | Type and default | Description |
| --- | --- | --- | --- |
| `Host` | `Server`, `Data Source`, `DataSource` | string, required | Host name or comma-separated host list. Each endpoint must be nonempty. |
| `Port` | — | integer `1..65535`, default `54321` | Port, comma-separated port list matching the host list, or one port shared by every host. |
| `Database` | `Initial Catalog`, `InitialCatalog` | string, required | Database name. |
| `Username` | `User ID`, `UserID`, `User Name`, `User`, `UID` | string, required | Login user. |
| `Password` | `Pwd` | string, default empty | Login password. If empty, the driver can resolve `PGPASSWORD`, a named passfile, or a configured password provider. |
| `Passfile` | — | string, default empty | File used for password lookup when no explicit password is available. `PGPASSFILE` is consulted when this key is empty. No ambient `~/.pgpass` is read. |
| `Tcp Keepalive` | `TcpKeepalive` | boolean, default `false` | Enables OS-level `SO_KEEPALIVE` on physical sockets. Platform default timeout/probe intervals are used. This is independent of SQL keepalive. |
| `Compatibility Mode` | `CompatibilityMode` | enum, default `Auto` | Server SQL semantics: `Auto`, `PostgreSql`, `Oracle`, `MySql` or `SqlServer`. `Auto` requires verified server-mode discovery. |
| `SSL Mode` | `SSLMode` | enum, default `VerifyFull` | `Disable`: unencrypted. `Require`: encrypted transport without certificate verification. `VerifyFull`: encrypted transport with trusted certificate and hostname verification. |
| `Root Certificate` | `RootCertificate` | string, default empty | Private CA certificate file used as the trust anchor for `VerifyFull`. PEM bundles and DER certificates are supported. An explicit root certificate with any other `SSL Mode` is rejected. |
| `Client Certificate` | `ClientCertificate`, `Certificate`, `SSL Certificate`, `SSLCertificate` | string, default empty | PKCS#12 (`.pfx`/`.p12`) file containing the client certificate and its private key, or a PEM certificate/combined PEM file, for mutual TLS. Requires an encrypted `SSL Mode` (`Require` or `VerifyFull`). |
| `Client Certificate Password` | `ClientCertificatePassword`, `Certificate Password`, `SSL Password`, `SSL Key Pass` | string, default empty | Password for the PKCS#12 client certificate file or an encrypted PEM private key. Requires `Client Certificate`. Omitted from `ToString()`/`GetRedactedConnectionString()`. |
| `Client Key` | `ClientKey`, `SSL Key`, `SSLKey` | string, default empty | Optional PEM private-key file paired with a PEM `Client Certificate`; empty expects a combined PEM certificate/key file. Requires `Client Certificate`. PEM client certificates require a modern (`net8.0`+) asset; Standard assets support PKCS#12 only. |
| `Pooling` | — | boolean, default `true` | Enables provider-managed pooling. `false` creates dedicated sessions for each open connection. |
| `Enlist` | — | boolean, default `true` | Automatically enlist an opened connection in the ambient `Transaction.Current`; `false` opts out of automatic enlistment while explicit `EnlistTransaction` remains available. |
| `Minimum Pool Size` | `Min Pool Size`, `MinPoolSize` | integer, default `0` | Desired number of idle pooled sessions. The pool warms and replenishes to this target within available `Maximum Pool Size` capacity. Must not exceed `Maximum Pool Size`. |
| `Maximum Pool Size` | `Max Pool Size`, `MaxPoolSize` | integer `>=1`, default `100` | Maximum concurrent pooled leases and configured pool capacity. |
| `Timeout` | `Connection Timeout`, `ConnectionTimeout` | integer `>=0` seconds, default `15` | Open timeout covering pool wait, initialization and validation. `0` disables the timeout. |
| `Target Session Attributes` | `TargetSessionAttributes` | enum, default `Any` | Server role routing: `Any`, `Primary`, `Standby`, `ReadWrite`, `ReadOnly`, `PreferPrimary` or `PreferStandby`. Hyphens/spaces in string values are ignored. Strict targets are revalidated against the server before each new command; a post-open role mismatch throws `IOException` and retires the session. |
| `Command Timeout` | `CommandTimeout` | integer `>=0` seconds, default `30` | Default command lifetime, including application pauses while a streaming reader is open. `0` means unlimited. Individual commands can override it. |
| `Max Auto Prepare` | `MaxAutoPrepare` | integer `0..64`, default `0` | Maximum number of automatically prepared statements per physical PG-wire session. `0` disables automatic preparation. |
| `Auto Prepare Min Usages` | `AutoPrepareMinUsages` | integer `>=1`, default `5` | Number of successful executions of the same SQL/type signature before automatic preparation is attempted. |
| `Cleanup Timeout` | `CleanupTimeout` | integer `>=1` seconds, default `5` | Bound for reader close draining, rollback cleanup and session retirement work that must synchronize independently of the command deadline. |
| `Connection Idle Lifetime` | `ConnectionIdleLifetime` | integer `>=0` seconds, default `300` | Time an idle pooled session may remain in the pool before pruning. `0` disables idle expiry. |
| `Connection Pruning Interval` | `ConnectionPruningInterval` | integer `>=1` seconds, default `10` | Interval for background pool pruning and related maintenance. |
| `Connection Lifetime` | `ConnectionLifetime` | integer `>=0` seconds, default `0` | Maximum lifetime of a pooled session since creation. `0` disables age-based retirement. |
| `Keep Alive` | `KeepAlive` | integer `>=0` seconds, default `0` | Interval for pool-idle SQL liveness probing. `0` disables heartbeat probes. A leased session is not interrupted. |
| `Application Name` | `ApplicationName` | string, default empty | Optional application identifier. |
| `Search Path` | `SearchPath` | string, default empty | Startup search-path setting where supported by the server. |
| `Client Encoding` | `ClientEncoding` | string, default `UTF8` | Protocol text encoding. Only `UTF8` and `UTF-8` (case-insensitive) are accepted and normalized to `UTF8`. |
| `Timezone` | `Time Zone`, `TimeZone` | string, default empty | Startup timezone setting where supported by the server. |

## Enumerations

| Setting | Values |
| --- | --- |
| `Compatibility Mode` | `Auto`, `PostgreSql`, `Oracle`, `MySql`, `SqlServer` |
| `SSL Mode` | `Disable`, `Require`, `VerifyFull` |
| `Target Session Attributes` | `Any`, `Primary`, `Standby`, `PreferPrimary`, `PreferStandby` |

Enum names are case-insensitive. Values are parsed when assigned and invalid names throw immediately.

## Password and credential handling

Resolution order is: explicit `Password`, then `PGPASSWORD`, then the `Passfile`/`PGPASSFILE` entry matching host, port, database and user. `builder.PasswordProvider` overrides credentials supplied through those sources; the provider is invoked for each new physical session and not for ordinary idle reuse. `ToString()` and `GetRedactedConnectionString()` omit the explicit password and client-certificate password, but other application values may still be present; use an allowlist if logging configuration. Client certificates are loaded from files for each new physical TLS session (pooled reuse keeps its existing TLS session); a missing, malformed or wrong-password file rejects with `AuthenticationException` before TCP connect.

## Examples

PG-wire in one of the four compatibility modes, using a private CA:

```text
Host=localhost;Port=54321;Database=app;Username=user;
SSL Mode=VerifyFull;Root Certificate=/etc/ssl/kingbase-ca.crt;
Compatibility Mode=PostgreSql;Maximum Pool Size=20;Minimum Pool Size=2;
Connection Lifetime=600;Keep Alive=30;Command Timeout=60
```

Unencrypted local development:

```text
Host=localhost;Port=54321;Database=app;Username=user;Password=secret;
SSL Mode=Disable;Pooling=false
```

## Validation notes

- `Host`, `Database` and `Username` must be explicitly specified.
- A comma-separated `Port` list must match the number of hosts, or a single port is applied to every host.
- `Minimum Pool Size` cannot exceed `Maximum Pool Size`.
- `Root Certificate` requires `SSL Mode=VerifyFull`.
- `Client Certificate` requires `SSL Mode=Require` or `VerifyFull`; `Client Certificate Password` requires `Client Certificate`.
- `Cleanup Timeout`, `Connection Pruning Interval` and `Auto Prepare Min Usages` must be at least 1 second/usage.
- `Max Auto Prepare` is restricted to `0..64`.
- `Port` must be in `1..65535`; a port cannot be specified as zero.
