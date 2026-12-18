# KingbaseConnector Development Progress

Last updated: 2026-12-18.

This is the current implementation and acceptance tracker. Requirements are defined in the [feature matrix](kbconnector-feature-matrix.md); implementation rules are in the [development guide](kbconnector-development.md) and public contracts in the [feature guide](feature-guide.md).

## 1. Current status

**V9 is not complete and no whole-product acceptance is claimed.** This is a per-feature, per-slice record: an implemented subset with offline or loopback evidence is not a closed feature ID.

Verified baseline after E238 (complex and streaming binary results/COPY, complete multi-statement Prepared/SchemaOnly/KeyInfo/streaming paths and four-mode LIVE acceptance):

- ProtocolTests: **3,041 passed** on each of `net8.0`, `net9.0`, `net10.0` (E234 added 2 loopback cases; E235 updated multi-statement preparation/streaming coverage and added SchemaOnly coverage; E236 added 2 binary array codec cases; E237 added LIVE streaming/anonymous-record coverage; E238 added 6 complex binary COPY codec tests and 2 streaming binary result loopback/fault tests).
- Full `net10.0` offline solution: ProtocolTests **3,041 passed**, UnitTests **558 passed**, IntegrationTests **303 skipped by design**; exit code 0.
- All five core/DI target frameworks build in Release with **0 warnings and 0 errors**.
- Full real-server LIVE run on 2026-12-18 against four private **V009R001C010** instances (PostgreSQL, Oracle, MySQL and SQL Server PG-wire modes), `net10.0`, writes enabled, TLS enabled with the server CA in a temporary file, using a DBA-capable account for `SET LOCAL ROLE pg_monitor` cases: **857 passed, 0 failed, 0 skipped**; exit code 0. This replaces all earlier historical LIVE records for the current code.
- Remaining LIVE gaps: real mutual client-certificate TLS (no `clientcert` HBA rule/trusted client certificate); E226 letter-code money locale LIVE unavailable because the server accepts only symbol-locale settings; promoted/demoted strict-target role switching unavailable on standalone instances; X05 2PC blocked by `max_prepared_transactions=0`; GSS/SSPI and SM4 TLS not configured on the server; field-level COPY streaming and multi-dimensional binary arrays remain open; non-Windows/Standard runtime probes remain unverified.
- The netstandard span/metrics and Unix-domain runtime probes, and the package/nuspec inspection, are earlier evidence and were not rerun for E233. PEM client-certificate behavior is loopback-verified on this Windows `net10.0` host; server-auth TLS is LIVE-verified in all four modes, but real mutual client-certificate TLS is not configured.

Commands used for this baseline:

```text
dotnet test KingbaseConnector.slnx -c Release -f net10.0 --no-restore --logger "console;verbosity=minimal"
dotnet test tests/KingbaseConnector.ProtocolTests/KingbaseConnector.ProtocolTests.csproj -c Release -f net8.0 --no-restore --logger "console;verbosity=minimal"
dotnet test tests/KingbaseConnector.ProtocolTests/KingbaseConnector.ProtocolTests.csproj -c Release -f net9.0 --no-restore --logger "console;verbosity=minimal"
dotnet build KingbaseConnector.slnx -c Release --no-restore --verbosity minimal
# LIVE (private environment variables, writes enabled):
dotnet test tests/KingbaseConnector.IntegrationTests/KingbaseConnector.IntegrationTests.csproj -c Release -f net10.0 --no-restore --logger "console;verbosity=minimal"
```

The connector is PG-wire only. Native MySQL protocol support, the `Wire Protocol` setting and its tests/docs were intentionally removed; the MySQL compatibility mode still uses PG-wire.

## 2. Implemented scope (summary)

| Area | Working subset | Main limitation |
| --- | --- | --- |
| Connection, TLS, auth | PG-wire Open/pooling in four modes, password/MD5/SCRAM-SHA-256, standalone SM3, CA trust/VerifyFull, PKCS#12/PEM client certificates, credentials from environment/passfile/provider | Full profile/platform/LIVE acceptance; C10/C11/C12/C13 gaps listed below |
| Commands, parameters, readers | Sync/async scalar/nonquery/buffered/streaming Reader, typed parameters, preparation, cancellation/drain, sequential and streaming batches, routine output mapping including streaming first-row capture, parameterized multi-statement blocks with Prepared/SchemaOnly/KeyInfo/streaming paths, `DeriveParameters` with positional/named overloads and trailing default omission | Mode/profile gaps; Q11/Q12/Q13/Q14 limitations below |
| Transactions/pooling | Local Begin/Commit/Rollback, savepoints, isolation/read-only modes, single-resource `TransactionScope`, pools/reset/pruning/keepalive, host fallback, target-role selection/revalidation | X04 stress/races, X05 2PC, full pool/HA stress/LIVE |
| Types | Catalog-bound scalar/temporal/XML/money/network/enum/SET/range/composite/array text codecs, provider network/money/composite values, selected binary COPY encodings plus catalog-named binary COPY for arrays/composites/ranges/enums/domains, binary parameter format for `bytea`/`sys.binary`/`sys.varbinary`, opt-in binary results for supported scalar/array/composite/range/enum/interval/anonymous-record columns (buffered and streaming commands/batch items) | T22/T24/T29/T31/T32 gaps, multi-dimensional binary arrays, field-level COPY streaming and broad mode/profile acceptance |
| COPY/LOB/notifications | Text/raw/typed binary COPY, OID large-object manager/streams, ordinary LOB/stream input/output, LISTEN/NOTIFY and Wait | B02 complex/domain codecs/field streaming; B05 bounds; platform/LIVE |
| Metadata/disconnected | Standard/object/relational/index/generation/routine/UDT schema collections, SchemaOnly/KeyInfo, DataAdapter/CommandBuilder/batching | M01–M10 broader mode/platform acceptance; EF providers/value converters remain open |
| Engineering/diagnostics | Five-TFM core+DI builds, local package/provenance checks, event source/Activity/Meter | Hosted/Linux/ARM64/Framework acceptance, release gates, trimming/AOT |

Used-by/current public behavior is documented in the [feature guide](feature-guide.md). Details for each feature ID remain in the [feature matrix](kbconnector-feature-matrix.md).

## 3. Missing functionality (explicit)

The following are still missing or incomplete; the IDs are the feature-matrix rows that remain open.

### 3.1 Connection, authentication, transport

- **C08/C10/C11**: full login/authentication acceptance; real-server SM3 interoperability independently of SCRAM-SHA-256; SM4/channel-binding and additional SCRAM-SM3 coverage.
- **C12**: Chinese cryptographic-standard TLS is not implemented/established; the supplied servers use default OpenSSL ciphers/certificates without SM4.
- **C13**: GSS/SSPI authentication is not started; the supplied servers expose only `scram-sha-256` HBA rules and an empty Kerberos keyfile path. PKCS#12 and PEM client certificates (including optional `Client Key`, encrypted keys and combined certificate/key files) have offline/loopback implementation only; server-auth TLS is now LIVE-verified, while real mutual client-certificate TLS (server clientcert configuration) and non-Windows/Standard runtime behavior remain open.
- **C14/C15/C17/C18/C19**: real-server Unix listener/permission/path coverage and non-Windows socket behavior; platform keepalive tuning/failover liveness; passfile rotation LIVE; remaining setting/profile contracts; other compatibility-mode acceptance.
- **C03–C06**: complete product/build/deployment discovery, all mode/profile catalog/type/routine/package metadata and encoding/format facts.

### 3.2 Commands, routines, cursors

- **Q01–Q09**: complete mode-specific execution/parameters/preparation/batches/Reader behavior and mode/profile acceptance remain open (output coercion, reader ownership/timeouts/stress). Parameterless multi-statement blocks execute through the simple query protocol when buffered; parameterized blocks split at top-level semicolons and execute each statement through the extended protocol with per-statement named binding, exposing buffered multiple results and summed affected-row counts. `Prepare` prepares each statement sequentially and `Unprepare` closes each handle; `SchemaOnly` describes each statement; `KeyInfo` enriches each statement; `SequentialAccess` multi-statement blocks stream each statement sequentially through extended execution (buffered parameterless simple-query semantics differ from sequential extended autocommit semantics). A mid-block error may leave earlier statements committed unless an explicit transaction is used.
- **Q11**: routine outputs now capture only the first result row on streaming paths (single commands and streaming batches), map outputs before publishing the reader, and stream subsequent rows. SQL Server mode returns no INOUT row for `CALL` (server wire response); MySQL-mode function definitions are rejected by the server; a routine with output parameters returning no row still fails mapping.
- **Q12**: Oracle package routines with OUT/INOUT arguments through extended CALL remain blocked by observed server errors; composite outputs and exact-package acceptance remain open. Package overload derivation and declaration defaults are LIVE-verified on V009R001C010, including inside an explicit transaction after the non-failing catalog capability probe.
- **Q13**: cursor lifetime without an explicit transaction, concurrent cursor fetch while another reader is active, and MySQL/SQL Server LIVE cursor coverage remain open. Additions for backward/absolute/first/last/holdable positioning are currently loopback-only.
- **Q14**: SQL Server OUTPUT/INOUT parameter values and procedure return codes are not present in this server's CALL wire response; no supported alternative path is implemented.
- **Q16–Q18**: complete Reader metadata contracts, SQL Server Error/CommandComplete/Ready synchronization, full fault/load/diagnostics behavior, and cancellation/close paths that intentionally keep retirement.
- **Q19**: package default derivation/execution is LIVE-verified on V009R001C010; remaining SQL Server `TypeAttributes` gating and broader package/profile coverage stay open.
- **X05**: distributed/two-phase transactions are not started; the supplied servers report `max_prepared_transactions=0`, so 2PC cannot be exercised until the server is reconfigured and restarted.
- **X01–X04**: broader isolation/savepoint/routine-effect acceptance and TransactionScope concurrent-open promotion, completion-race, timeout/stress and multi-connection-string coverage remain open.

### 3.3 Types and codecs

- **T22**: multirange is unavailable in the supplied profile (server reports `42704`); range binary/COPY format and dedicated DbType/inference are open; the E216 `sys_range` subtype query and typed bounds are loopback-only until verified on a real server.
- **T24**: named declared-composite provider values and metadata-backed composite arrays are offline-only; real-server metadata/provider/array acceptance and per-member schema/typed-binding contracts remain open.
- **T26**: geometry, full-text search, hstore and other extension types are not implemented.
- **T29**: non-C locale money parsing is literal/offline-only; symbol-marked and bounded edge letter-code forms (for example `kr`, up to 8 letters) are parsed offline. The supplied four instances default to `lc_monetary=C` and accept only `C`/`POSIX`/`C.UTF-8`/`en_US`/`en_GB`/`zh_CN` locales; manual LIVE probes verified `en_GB.UTF-8` (`£`) and `zh_CN.UTF-8` (`￥`) symbol decoding, but a letter-code locale (for example `kr`) is unavailable. Money-domain LIVE and `sys.smallmoney` (absent on the supplied profile) remain open; multi-word, embedded or oversized letter markers reject.
- **T31**: SQL Server `DATETIMEOFFSET` is absent from the supplied profile; implementation/applicability and binary/COPY/profile acceptance remain open.
- **T32**: custom mappings and name translation are not started.
- **T01–T20/T23/T28/T30**: full type-catalog/reload, remaining native aliases/temporal/money/LOB/complex families, vector/identifier families and full mode/profile acceptance remain open. Ordinary binary scalar parameters for `bytea`/`sys.binary`/`sys.varbinary` are implemented for non-streaming inputs; Oracle/MySQL `blob` domains keep the text/staged path. `KingbaseCommand.BinaryResults` opts into binary result fields: a Describe preflight selects binary format per supported scalar, array, declared-composite, anonymous-record, range, enum/set or interval column, unsupported columns stay text, and binary fields are converted through the existing catalog codecs before Reader decoding. Arrays, declared composites, anonymous records, ranges, enum/set labels and intervals are decoded recursively; binary date/timestamp/timestamptz results require confirmed ISO DateStyle, and binary interval results require postgres/kingbase/iso_8601 IntervalStyle (other styles stay text). Buffered and `SequentialAccess` command/batch readers support binary fields; streaming binary fields are materialized per field before text-backed reader delivery. Catalog-named binary COPY (`BeginBinaryImportByTypeName*`/`BeginBinaryExportByTypeName*`) supports arrays, declared composites, ranges, enums/SETs, domains and scalar types recursively; multi-dimensional arrays and field-level COPY streaming remain open.
- **B02**: 57 binary COPY selectors are mapped (30 `pg_catalog` incl. optional `int16`, 24 `sys`/native, three LOB selectors); a PG probe confirmed a user-defined domain column works with the base-type selector, while complex binary COPY codecs, zero MySQL dates (the server rejects them with SQLSTATE 22008), field streaming and full profile/platform acceptance remain open; several recent selector additions are offline-only.
- **B05/B07/B08/G10/P07/E01–E03/V01–V04**: LOB bound/platform acceptance; logical replication/CDC, DataTable COPY convenience, query multiplexing, trimming/AOT and EF providers/converters are deferred or not started.

### 3.4 Schema, EF, pooling/HA, engineering

- **M01–M10**: every collection/path has offline coverage, but broader mode/profile/platform acceptance remains open; the EF provider package, value converters, migrations and key/identity conventions are not implemented (the EF providers are a separate downstream project, not part of this ADO.NET slice). E01–E03 remain deferred.
- **P01–P03/P06**: full profile/load/stress testing, high-availability lifecycle, concurrent cursor/transaction stress and all-platform failure coverage remain open.
- **P05**: strict targets re-probe per new command and retire the session on mismatch; a real server session switched to read-only was LIVE-verified to reject `ReadWrite` across all four modes. No real promoted/demoted standby was available (`pg_is_in_recovery()` is false on all four supplied instances), and role-probe permission/invalid-result errors still lack distinct classification. Every strict-target command adds one role-probe round trip.
- **G04/G05/G07/G09/G11**: hosted Windows/Linux CI, ARM64/.NET Framework hosts, full security/failure/resource stress, publication/licensing/compatibility acceptance and complete effective-configuration acceptance remain open.
- **V8 (V01–V04)**: deferred until the V9 gate; no V8 implementation/adaptation is claimed.

## 4. Missing tests and verification gaps (explicit)

### 4.1 Real-server LIVE coverage and remaining gaps

A full LIVE run on 2026-12-18 passed **857 tests with 0 failures and 0 skips** on four V009R001C010 instances (all four PG-wire modes, `net10.0`, writes enabled, TLS enabled with the server CA in a temporary file). This covers E184–E238's current LIVE suites, including parameterized multi-statement (including Prepared/SchemaOnly/KeyInfo/SequentialAccess), package derivation/defaults, TLS Require/VerifyFull and untrusted-root rejection, binary scalar parameters, opt-in binary scalar/complex/anonymous-record/streaming results (including batch items), complex binary COPY for arrays/composites/ranges/enums/domains, streaming routine first-row mapping, read-only target revalidation, network/range/composite/money values, cursor flows, pooling and metadata. Role-visibility cases that execute `SET LOCAL ROLE pg_monitor` require a DBA-capable test account; the business-owner account alone lacks that role-switch privilege.

Server capability assessment (V009R001C010, all four instances):

- SSL is on and the CA certificate is available to the superuser through `pg_read_file`; server-auth TLS (`Require`, `VerifyFull`) and untrusted-root rejection passed in all four modes. Real mutual client-certificate TLS was not verified: the HBA rules expose only `scram-sha-256` and no `clientcert` rule, and no client certificate trusted by the server was configured.
- `max_prepared_transactions=0`: two-phase transaction SQL cannot be exercised; X05 remains blocked by server configuration unless the DBA enables prepared transactions and restarts.
- `pg_is_in_recovery()` is false on all four instances (standalone topology): a real promoted/demoted primary-standby switch cannot be tested. A server session switched to read-only through `default_transaction_read_only=on` was LIVE-verified to reject a strict `ReadWrite` target in all four modes.
- HBA authentication methods are only `scram-sha-256` and `krb_server_keyfile` is empty; GSS/SSPI authentication is unavailable in the current environment.
- `ssl_ciphers=HIGH:MEDIUM:+3DES:!aNULL` with an RSA server certificate; no SM4/Chinese-cryptographic TLS configuration is present.
- Raw protocol probes show the server accepts PG binary parameter and result formats for int4, int8, bool, text, bytea and `sys.binary` across the four modes. The driver uses binary parameters for `bytea`/`sys.binary`/`sys.varbinary`, opt-in binary results for supported scalar, array, declared-composite, anonymous-record, range, enum/set and interval columns in buffered and streaming commands/batches, and catalog-named binary COPY for arrays, composites, ranges, enums/SETs and domains. Multi-dimensional arrays and field-level COPY streaming remain driver gaps, not demonstrated server limitations.
- `lc_monetary=C` by default; the server accepts `C`/`POSIX`/`C.UTF-8`/`en_US`/`en_GB`/`zh_CN` (UTF-8 variants) and rejects letter-code locales such as `da_DK`, `nb_NO`, `sv_SE`, `de_DE`, `fr_FR` with SQLSTATE 22023. Manual LIVE probes decoded `en_GB.UTF-8` (`£`) and `zh_CN.UTF-8` (`￥`) symbol money through `GetDecimal`; a letter-code locale is unavailable.
- SQL Server mode returns no INOUT result row for `CALL`; MySQL mode refuses PG-style function definitions with `42P13`. Oracle/MySQL `blob` domains keep the text/staged LOB path because binary parameters changed Oracle empty-BLOB semantics on this server.

Remaining LIVE gaps:

- Real mutual client-certificate TLS (server `clientcert` HBA rule and trusted client certificate) and server client-cert/key configuration for PKCS#12/PEM/encrypted/combined files.
- E226 letter-code localized money text (locale unavailable on the supplied instances).
- E222 real promoted/demoted primary-standby switch (standalone topology); read-only revalidation is covered.
- X05 2PC (`max_prepared_transactions=0`), C12 SM4 TLS (no server cipher configuration), C13 GSS/SSPI (no keytab/HBA configuration), V8 (no V8 server).
- Non-Windows/Standard runtime probes and platform behavior; multi-dimensional binary arrays and field-level COPY streaming.
- SQL Server OUTPUT/return codes and MySQL PG-style function definitions remain blocked by server wire/DDL behavior.

### 4.2 Offline/loopback tests still missing

- Client certificates: wrong-password/wrong-key error paths and combined/encrypted PEM behavior on non-Windows and Standard runtime probes; Windows `net10.0` loopback covers encrypted and combined PEM files, and live server-auth TLS now passes, but real mutual client-certificate TLS still lacks server `clientcert` configuration.
- Localized money: manual LIVE probes cover `en_GB.UTF-8` and `zh_CN.UTF-8` symbol output; letter-code locales are unavailable on the supplied servers, and money-domain/`sys.smallmoney` cases remain open. Letter-code edge forms are covered offline.
- Binary results/COPY: loopback and four-mode LIVE cover opt-in buffered and `SequentialAccess` binary results for int4/bytea/text, native MySQL/SQLServer `sys.binary`/`sys.varbinary`, scalar types through int4/int8/bool/text/bytea/uuid/numeric/temporal/network/bit/money/json/XML, arrays, declared composites, anonymous records, ranges, enum/set labels and interval (when IntervalStyle is postgres/kingbase/iso_8601), including `KingbaseBatchCommand.BinaryResults` buffered and streaming batch items. Catalog-named binary COPY round-trips arrays (PG/Oracle/MySQL), ranges (all four modes), composites (all four modes), enum and domain (PG) live; offline codec tests cover array layouts, nulls, budgets and malformed bytes, and loopback tests cover 128-row streaming binary results and malformed-field retirement. Multi-dimensional arrays and field-level COPY streaming remain open.
- Composite/range provider: real catalog metadata shapes beyond the 15/16-column fixtures, nested composite arrays with NULL elements, `sys_range` six-row profile query.
- Role enforcement: permission denied/malformed role probe classification and pooled-session retirement after a post-open mismatch; read-only revalidation is now LIVE-covered.
- Holdable cursor: real non-holdable server error after commit, backward holdable positioning, rollback path and cursor lifetime without an explicit transaction.
- Type/COPY/profile: remaining native aliases/domains, complex/range/array binary COPY, zero MySQL dates, field streaming, broad fault/timeouts and stress tests.
- Platform/packaging: Linux, macOS, ARM64, .NET Framework/Standard hosts, hosted CI, fresh exact-package consumers for the final assets and no-regression checks of the packed nuspec.
- Distribution: no LIVE verification for C12 Chinese TLS, C13 GSS/SSPI or V8; those are unstarted/deferred, not test gaps alone.

## 5. Recent verified increments (E214–E238)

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
| E225 | Parameterless multi-statement SQL blocks via simple query; planner aggregates transaction/large-object control flags across statements | 11 planner cases + 6 loopback execution cases | Parameterized/Prepared/SchemaOnly/KeyInfo/streaming multi-statement; LIVE four-mode E225 |
| E226 | Bounded edge letter-code currency markers in localized PG money text (for example `kr`, `zł`) | 8 positive + 4 malformed localized money cases | Real-server `lc_monetary` output for letter-code locales; LIVE E226 |
| E227 | Combined PEM certificate/key loading via `CreateFromPemFile`/`CreateFromEncryptedPemFile`; encrypted and combined PEM mutual-TLS loopback tests | 2 loopback mutual-TLS cases (combined unencrypted/encrypted and wrong-password rejection) | Non-Windows/Standard runtime probes; real-server mutual TLS LIVE |
| E228 | V009R001C010 package `DeriveParameters` compatibility: legacy `sys_catalog` query retained, `42883` falls back to `pg_catalog.sys_get_package_function_detail` with expanded argument arrays and declaration-default parsing from `prosrc`; network LIVE tests updated for provider-specific types and reader scoping | 1 loopback fallback/default test; package LIVE 6 passed | Legacy-first fallback was superseded by E229's capability probe; real mutual TLS and letter-code locale LIVE remain open |
| E229 | Non-failing package catalog capability probe before selecting legacy/new package lookup; explicit-transaction package derive/execute LIVE test | 5 package derive loopback tests; package LIVE 6 passed (including inside a transaction) | Other Oracle package OUT/INOUT/CALL server limits remain |
| E230 | Parameterized multi-statement blocks: split top-level statements, per-statement extended execution, named-placeholder filtering and native-position support, aggregated results/affected counts | Planner + loopback execution tests; 4-mode parameterized multi-statement LIVE passed | Mid-block parameterized error may commit earlier statements without an explicit transaction; Prepared/SchemaOnly/KeyInfo/streaming multi-statement were added in E235 |
| E231 | Streaming routine output mapping: capture only the first result row for output parameters on single and batch streaming paths; serve the captured row and stream later rows | 7 routine output loopback tests, including proof that the second row is not awaited before the first row is readable | SQL Server CALL has no INOUT row (server); MySQL function definitions reject (server); no-row output mapping still fails |
| E232 | Binary scalar parameter format for non-streaming `bytea`/`sys.binary`/`sys.varbinary`: per-parameter Bind format code 1 with raw bytes and binary NULL lengths; streaming inputs stay text/staged; Oracle/MySQL `blob` domains keep the text/staged path after empty-BLOB LIVE behavior was observed | Updated binary Bind loopback assertions and asset probes; 12 binary type LIVE cases (including four-mode bytea and native sys binary) passed | Ordinary binary result decoding was added in E234; binary COPY/array/complex formats remain separate |
| E233 | Real-server acceptance: TLS CA Require/VerifyFull and untrusted-root rejection (8 TLS LIVE cases), en_GB/zh_CN symbol locale probes, read-only target revalidation in all modes, and server capability assessment | Full four-mode LIVE with TLS enabled and writes: 786 passed, 0 failed, 0 skipped; see section 1/4.1 | Real mutual client certificates require server clientcert config; letter-code locale unavailable; primary/standby switch unavailable (standalone); 2PC via `max_prepared_transactions=0`; GSS/SSPI and SM4 TLS not configured |
| E234 | Opt-in buffered binary result decoding via `KingbaseCommand.BinaryResults`: Describe preflight selects per-column Bind result format codes; supported scalar fields are converted through catalog-bound binary COPY decoders and existing text codecs; unsupported columns stay text; malformed binary fields fail the session; streaming falls back to buffered | 2 binary result loopback tests; 10 LIVE cases across four modes (int4/bytea/text, native sys binary in MySQL/SQLServer, KeyInfo) plus PG scalar probe | Arrays/composite/range/enum binary layouts, interval (text fallback for IntervalStyle), streaming binary results, and batch-level opt-in remain open |
| E235 | Multi-statement Prepared/SchemaOnly/KeyInfo/streaming paths: per-statement prepared statement cache and Unprepare, per-statement Describe and KeyInfo enrichment, streaming multi-statement through sequential extended batch items with unused-parameter filtering | MultiStatement loopback suite (including SchemaOnly); 16 four-mode LIVE cases for SchemaOnly/KeyInfo/SequentialAccess/Prepare | Parameterless buffered blocks retain simple-query semantics while streaming uses sequential extended autocommit; mid-block errors still follow per-statement execution rules; EF providers/converters/migrations remain separate |
| E236 | Binary result decoding for arrays, declared composites, ranges, enum/set labels and intervals: recursive binary-to-text conversion, style-aware interval formatting, ISO DateStyle gating for date/timestamp, array element decode receiving date/interval styles, and `KingbaseBatchCommand.BinaryResults` buffered batch items | 2 binary array codec loopback cases; 20 four-mode LIVE cases (arrays in PG/Oracle/MySQL, composites/ranges/intervals/batch in all four modes, MySQL enum); full LIVE 832 passed | Anonymous record/streaming binary results were added in E237; complex binary COPY codecs and non-ISO DateStyle/unsupported IntervalStyle binary fallbacks remain open |
| E237 | Streaming binary results for commands and sequential batches: Describe preflight per item, Bind result formats, binary fields materialized to text in `RowExchange` while rows stream, and anonymous-record binary decoding with unknown-field text support | 12 additional four-mode LIVE cases (anonymous record, command streaming, batch streaming); full LIVE 844 passed; ProtocolTests 3033 and offline suite pass | Complex binary COPY codecs, field-level wire streaming of binary fields (currently materialized per field), and platform/HA acceptance remain open |
| E238 | Catalog-named complex binary COPY: `BeginBinaryImportByTypeName*`/`BeginBinaryExportByTypeName*`, recursive array/composite/range/enum/domain codecs, array-syntax name resolution, integer_datetimes gating; broader offline/loopback coverage | 6 offline complex COPY codec tests; 2 loopback streaming/fault tests; 13 four-mode LIVE cases (arrays PG/Oracle/MySQL, ranges/composites all four, enum/domain PG); ProtocolTests 3041; offline Integration 303 skipped; full LIVE 857 passed | Multi-dimensional binary arrays, field-level COPY streaming, unsupported scalar families and platform/HA acceptance remain open |

E238 verification commands/results are recorded in section 1; focused `BinaryResultExecutionTests`, `PgBinaryResultCodecTests`, `PgBinaryCopyTypeCodecTests`, `ComplexBinaryResultLiveTests`, `ComplexBinaryCopyLiveTests`, `MultiStatementExecutionTests`, `MultiStatementLiveTests`, `BinaryTypeLiveTests`, `PackageDeriveParametersTests`, `PackageRoutineLiveTests`, `RoutineOutputExecutionTests`, `TargetSessionAttributesLiveTests`, `TlsLiveTests`, `RangeNetworkLiveTests` and `NetworkValueLiveTests` pass. Earlier increment rows are retained here as a concise changelog only; detailed historical slice logs are intentionally not kept in this tracker.

## 6. Historical profiles and unresolved dependencies

The supplied development environment had four private V9 profiles (PostgreSQL, Oracle, MySQL and SQL Server PG-wire modes). Exact endpoints, identities and credentials remain external and were never committed. The 2026-12-18 V009R001C010 LIVE run recorded in section 1 is the current-code acceptance record; earlier E29/E133/E183 records are historical.

Unresolved dependency groups remain: full product/build/deployment identity (U01/U02), routine output/return-code format limits (U03), V8 existence/targets (U04), conditional cryptography/GSS/transaction environments (U05), and public package/license/publication decisions (U06). See the [feature matrix](kbconnector-feature-matrix.md) for the requirement ledger.
