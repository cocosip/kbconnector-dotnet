# KingbaseConnector Development Progress

Last updated: 2026-12-17.

This is the current implementation and acceptance tracker. Requirements are defined in the [feature matrix](kbconnector-feature-matrix.md); implementation rules are in the [development guide](kbconnector-development.md) and public contracts in the [feature guide](feature-guide.md).

## 1. Current status

**V9 is not complete and no whole-product acceptance is claimed.** This is a per-feature, per-slice record: an implemented subset with offline or loopback evidence is not a closed feature ID.

Verified baseline after E224 (PEM client certificates; docs reconciled in the following commit):

- ProtocolTests: **2,994 passed** on each of `net8.0`, `net9.0`, `net10.0`.
- Full `net10.0` offline solution: ProtocolTests **2,994 passed**, UnitTests **558 passed**, IntegrationTests **277 skipped by design**; exit code 0.
- All five core/DI target frameworks build in Release with **0 warnings and 0 errors**.
- The latest full real-server LIVE run is the historical pre-E184 E183 record (four PG-wire modes, net10.0, write/TLS opt-ins, 764 passed/0 failed/0 skipped). **No LIVE run has been performed for E184–E224.** The final code therefore has no current real-server acceptance evidence.
- The netstandard span/metrics and Unix-domain runtime probes, and the package/nuspec inspection, are earlier evidence and were not rerun for E224. PEM client-certificate behavior is loopback-verified only on this Windows `net10.0` host.

Commands used for this baseline:

```text
dotnet test KingbaseConnector.slnx -c Release -f net10.0 --no-restore --logger "console;verbosity=minimal"
dotnet test tests/KingbaseConnector.ProtocolTests/KingbaseConnector.ProtocolTests.csproj -c Release -f net8.0 --no-restore --logger "console;verbosity=minimal"
dotnet test tests/KingbaseConnector.ProtocolTests/KingbaseConnector.ProtocolTests.csproj -c Release -f net9.0 --no-restore --logger "console;verbosity=minimal"
dotnet build KingbaseConnector.slnx -c Release --no-restore --verbosity minimal
```

The connector is PG-wire only. Native MySQL protocol support, the `Wire Protocol` setting and its tests/docs were intentionally removed; the MySQL compatibility mode still uses PG-wire.

## 2. Implemented scope (summary)

| Area | Working subset | Main limitation |
| --- | --- | --- |
| Connection, TLS, auth | PG-wire Open/pooling in four modes, password/MD5/SCRAM-SHA-256, standalone SM3, CA trust/VerifyFull, PKCS#12/PEM client certificates, credentials from environment/passfile/provider | Full profile/platform/LIVE acceptance; C10/C11/C12/C13 gaps listed below |
| Commands, parameters, readers | Sync/async scalar/nonquery/buffered/streaming Reader, typed parameters, preparation, cancellation/drain, sequential and streaming batches, routine output mapping, `DeriveParameters` with positional/named overloads and trailing default omission | Mode/profile gaps; Q11/Q12/Q13/Q14 limitations below |
| Transactions/pooling | Local Begin/Commit/Rollback, savepoints, isolation/read-only modes, single-resource `TransactionScope`, pools/reset/pruning/keepalive, host fallback, target-role selection/revalidation | X04 stress/races, X05 2PC, full pool/HA stress/LIVE |
| Types | Catalog-bound scalar/temporal/XML/money/network/enum/SET/range/composite/array text codecs, provider network/money/composite values, selected binary COPY encodings | T22/T24/T29/T31/T32 gaps and broad mode/profile acceptance |
| COPY/LOB/notifications | Text/raw/typed binary COPY, OID large-object manager/streams, ordinary LOB/stream input/output, LISTEN/NOTIFY and Wait | B02 complex/domain codecs/field streaming; B05 bounds; platform/LIVE |
| Metadata/disconnected | Standard/object/relational/index/generation/routine/UDT schema collections, SchemaOnly/KeyInfo, DataAdapter/CommandBuilder/batching | M01–M10 broader mode/platform acceptance; EF providers/value converters remain open |
| Engineering/diagnostics | Five-TFM core+DI builds, local package/provenance checks, event source/Activity/Meter | Hosted/Linux/ARM64/Framework acceptance, release gates, trimming/AOT |

Used-by/current public behavior is documented in the [feature guide](feature-guide.md). Details for each feature ID remain in the [feature matrix](kbconnector-feature-matrix.md).

## 3. Missing functionality (explicit)

The following are still missing or incomplete; the IDs are the feature-matrix rows that remain open.

### 3.1 Connection, authentication, transport

- **C08/C10/C11**: full login/authentication acceptance; real-server SM3 interoperability independently of SCRAM-SHA-256; SM4/channel-binding and additional SCRAM-SM3 coverage.
- **C12**: Chinese cryptographic-standard TLS is not implemented/established.
- **C13**: GSS/SSPI authentication is not started. PKCS#12 and PEM client certificates (including optional `Client Key` and encrypted-key loading) have offline/loopback implementation only; real-server mutual TLS, encrypted/combined PEM tests and non-Windows/Standard runtime behavior remain open.
- **C14/C15/C17/C18/C19**: real-server Unix listener/permission/path coverage and non-Windows socket behavior; platform keepalive tuning/failover liveness; passfile rotation LIVE; remaining setting/profile contracts; other compatibility-mode acceptance.
- **C03–C06**: complete product/build/deployment discovery, all mode/profile catalog/type/routine/package metadata and encoding/format facts.

### 3.2 Commands, routines, cursors

- **Q01–Q09**: complete mode-specific execution/parameters/preparation/batches/Reader behavior and mode/profile acceptance remain open (including multi-statement command blocks, output coercion, reader ownership/timeouts/stress).
- **Q11**: routine outputs still buffer the whole result for output mapping rather than capturing only the first row; streaming-hybrid batches containing output routines fall back to buffered batches; SQL Server mode returns no INOUT row for `CALL`; MySQL-mode function definitions are rejected by the server.
- **Q12**: Oracle package routines with OUT/INOUT arguments through extended CALL remain blocked by observed server errors; composite outputs, exact-package acceptance and real-server package-default derivation remain open.
- **Q13**: cursor lifetime without an explicit transaction, concurrent cursor fetch while another reader is active, and MySQL/SQL Server LIVE cursor coverage remain open. Additions for backward/absolute/first/last/holdable positioning are currently loopback-only.
- **Q14**: SQL Server OUTPUT/INOUT parameter values and procedure return codes are not present in this server's CALL wire response; no supported alternative path is implemented.
- **Q16–Q18**: complete Reader metadata contracts, SQL Server Error/CommandComplete/Ready synchronization, full fault/load/diagnostics behavior, and cancellation/close paths that intentionally keep retirement.
- **Q19**: package default metadata and automatic trailing default omission are offline/loopback only; real-server package/default verification and remaining SQL Server `TypeAttributes` gating stay open.
- **X05**: distributed/two-phase transactions are not started.
- **X01–X04**: broader isolation/savepoint/routine-effect acceptance and TransactionScope concurrent-open promotion, completion-race, timeout/stress and multi-connection-string coverage remain open.

### 3.3 Types and codecs

- **T22**: multirange is unavailable in the supplied profile (server reports `42704`); range binary/COPY format and dedicated DbType/inference are open; the E216 `sys_range` subtype query and typed bounds are loopback-only until verified on a real server.
- **T24**: named declared-composite provider values and metadata-backed composite arrays are offline-only; real-server metadata/provider/array acceptance and per-member schema/typed-binding contracts remain open.
- **T26**: geometry, full-text search, hstore and other extension types are not implemented.
- **T29**: non-C locale money parsing is literal/offline-only; real-server `lc_monetary` output, money-domain LIVE and `sys.smallmoney` (absent on the supplied profile) remain open; letter-code locales (for example `kr`) are not parsed.
- **T31**: SQL Server `DATETIMEOFFSET` is absent from the supplied profile; implementation/applicability and binary/COPY/profile acceptance remain open.
- **T32**: custom mappings and name translation are not started.
- **T01–T20/T23/T28/T30**: full type-catalog/reload, ordinary binary parameters/results/outputs, remaining native aliases/temporal/money/LOB/complex families, vector/identifier families and full mode/profile acceptance remain open.
- **B02**: 57 binary COPY selectors are mapped (30 `pg_catalog` incl. optional `int16`, 24 `sys`/native, three LOB selectors), but domain/complex codecs, zero MySQL dates, field streaming and full profile/platform acceptance remain open; several recent selector additions are offline-only.
- **B05/B07/B08/G10/P07/E01–E03/V01–V04**: LOB bound/platform acceptance; logical replication/CDC, DataTable COPY convenience, query multiplexing, trimming/AOT and EF providers/converters are deferred or not started.

### 3.4 Schema, EF, pooling/HA, engineering

- **M01–M10**: every collection/path has offline coverage, but broader mode/profile/platform acceptance remains open; the EF provider package, value converters, migrations and key/identity conventions are not implemented.
- **P01–P03/P06**: full profile/load/stress testing, high-availability lifecycle, concurrent cursor/transaction stress and all-platform failure coverage remain open.
- **P05**: strict targets now re-probe per new command and retire the session on mismatch (offline), but no real promoted/demoted server was tested; role-probe permission/invalid-result errors still lack distinct classification. Every strict-target command adds one role-probe round trip.
- **G04/G05/G07/G09/G11**: hosted Windows/Linux CI, ARM64/.NET Framework hosts, full security/failure/resource stress, publication/licensing/compatibility acceptance and complete effective-configuration acceptance remain open.
- **V8 (V01–V04)**: deferred until the V9 gate; no V8 implementation/adaptation is claimed.

## 4. Missing tests and verification gaps (explicit)

### 4.1 Real-server LIVE not rerun

No real Kingbase server was contacted for E184–E224. Existing four-mode LIVE records before E183/E184 are historical and do not establish current code behavior. Missing LIVE coverage includes:

- E184 SM3/package derivation/defaulted arguments, named arguments and package-default overloads;
- E186-style routine defaults and E220 automatic trailing default omission on a real server;
- E191/E207/E218/E223 refcursor streaming, backward, absolute/first/last and holdable cursor flows (including commit/rollback, non-holdable rejection and negative positions);
- E194–E213 network provider values, MAC grammar, domain-provider resolution, network binary COPY and network provider arrays;
- E198/E203 structured exception/notice fields and E202 bounded Span/Memory large-object I/O (runtime probes were not repeated for E224);
- E204/E214/E215/E216/E217/E221 composite/range/money metadata or values on a real server, including `pg_attribute`/`sys_range` query compatibility and permissions;
- E219/E224 real-server mutual TLS with PKCS#12 and PEM certificates (including encrypted/combined PEM and platform differences);
- E222 strict target role switch against a real promoted/demoted server;
- existing four-mode profile coverage on final code after all changes.

### 4.2 Offline/loopback tests still missing

- Client certificates: encrypted PEM key path, combined certificate/key file, wrong-password/wrong-key error paths on non-Windows and Standard runtime probes.
- Localized money: real German/French/British locale output, letter currency codes, money-domain and `sys.smallmoney` cases.
- Composite/range provider: real catalog metadata shapes beyond the 15/16-column fixtures, nested composite arrays with NULL elements, `sys_range` six-row profile query.
- Role enforcement: permission denied/malformed role probe classification and pooled-session retirement after a post-open mismatch.
- Holdable cursor: real non-holdable server error after commit, backward holdable positioning, rollback path and cursor lifetime without an explicit transaction.
- Type/COPY/profile: remaining native aliases/domains, complex/range/array binary COPY, zero MySQL dates, field streaming, broad fault/timeouts and stress tests.
- Platform/packaging: Linux, macOS, ARM64, .NET Framework/Standard hosts, hosted CI, fresh exact-package consumers for the final assets and no-regression checks of the packed nuspec.
- Distribution: no LIVE verification for C12 Chinese TLS, C13 GSS/SSPI or V8; those are unstarted/deferred, not test gaps alone.

## 5. Recent verified increments (E214–E224)

| Slice | Implementation | Offline evidence | Not established / missing |
| --- | --- | --- | --- |
| E214 | Declared composite `pg_attribute` member names/type OIDs, `KingbaseComposite`/field provider values, nested decode, encode/bind | 15-column catalog loopback test | Real-server metadata/permissions; composite arrays tested separately |
| E215 | Provider `KingbaseComposite[]` with NULL preservation, array encode/bind | Loopback composite-array cases | Real-server composite-array acceptance |
| E216 | Optional 16th `sys_range.rngsubtype` column; `KingbaseRange.LowerValue/UpperValue` typed bounds | 16-column range loopback test | Real-server `sys_range` query; multirange; range binary/COPY |
| E217 | Provider `decimal?[]` nullable money arrays (money/sqlserver_money), encoding/binding | Loopback money-array cases | Real `money[]`/money-domain LIVE; non-C locale LIVE |
| E218 | Cursor `FetchAbsolute*`, `FetchFirst*`, `FetchLast*` positioning methods | Loopback SQL/row cases | Real scrollable cursor LIVE |
| E219 | PKCS#12 client certificates, password redaction, transport ownership | Loopback mutual TLS + builder tests | Real-server/other platform LIVE |
| E220 | `KingbaseParameter.UseDefault` + automatic trailing derived default omission | Derived SQL + loopback Parse-frame test | Real-server derived routine/package LIVE |
| E221 | Currency-symbol-marked non-C money text parsing | 9 localized literal cases | Real non-C `lc_monetary` output; letter currency codes |
| E222 | Strict target role revalidation before buffered/batch/streaming commands; session retirement on mismatch | Two loopback role tests | Real role-switch LIVE; distinct role-probe error classification |
| E223 | Holdable cursor `IsHoldableValid`, holdable buffered/streaming/backward fetch and close after commit | Loopback transaction/holdable test | Real `WITH HOLD` LIVE; non-holdable server error coverage |
| E224 | Modern-target PEM client certificate, optional `Client Key`, encrypted PEM via `CreateFromEncryptedPem`, platform reimport | Loopback PEM mutual TLS + builder test | Encrypted/combined PEM test, real mutual TLS, non-Windows/Standard behavior |

E224 verification commands/results are recorded in section 1; focused `ClientCertificateTests` reports 3 passed on `net10.0`. Earlier increment rows are retained here as a concise changelog only; detailed historical slice logs are intentionally not kept in this tracker.

## 6. Historical profiles and unresolved dependencies

The supplied development environment had four private V9 profiles (PostgreSQL, Oracle, MySQL and SQL Server PG-wire modes). Exact endpoints, identities and credentials remain external and were never committed. The E29/E133/E183 LIVE records are historical; they do not replace a final-code LIVE run.

Unresolved dependency groups remain: full product/build/deployment identity (U01/U02), routine output/return-code format limits (U03), V8 existence/targets (U04), conditional cryptography/GSS/transaction environments (U05), and public package/license/publication decisions (U06). See the [feature matrix](kbconnector-feature-matrix.md) for the requirement ledger.
