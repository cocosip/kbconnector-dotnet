# KingbaseConnector Documentation

[README](../README.md) contains the package versions, usage examples and build commands. This index links the maintained documents; the [development progress tracker](kbconnector-development-progress.md) is the single current record of status, evidence, gaps and completion criteria.

KingbaseConnector is a bounded four-mode public PG-wire driver (execution, preparation, batches, routines/output parameters/refcursors, typed text and binary COPY, LOBs, notifications, TransactionScope enlistment and built-in pooling). Oracle, MySQL, PostgreSQL and SQL Server mode instances of KingbaseES all use PG-wire; `Compatibility Mode` selects server SQL semantics. The connector does not implement the native MySQL client protocol and has no `Wire Protocol` setting.

Official Kingbase JDBC (`kingbase8`/PostgreSQL JDBC) and ADO.NET (`Kdbndp`) drivers also connect over PG-wire. Some newer KingbaseES MySQL-compatible versions document an optional server-side `kdb_mysql_protocol` plugin on a separate `extension_protocol_port` for standard MySQL native clients; that extension is separate from this connector. See [MySQL协议兼容迁移最佳实践](https://docs.kingbase.com.cn/cn/KES-V9R3C18/migration/best_practice/mysql_protocol_practice/).

## Current status at a glance

- **Core ADO.NET surface implemented**: connections (sync/async), commands, parameters, readers, typed results, local transactions, savepoints, DataAdapters, CommandBuilder (generated CRUD in all four compatibility modes) and `GetSchema` over PG-wire in the four compatibility modes.
- **Opt-in extensions implemented**: built-in pooling, automatic preparation and binary results, batches, text/typed/raw binary COPY, LOBs, LISTEN/NOTIFY, refcursors, output parameters, `TransactionScope` enlistment, `KingbaseDataSource` and dependency injection integration, diagnostics (`EventListener`/Activity/Meter), and an isolated official-driver differential probe.
- **Live evidence is narrow**: four compatibility modes on one private V9 deployment, Windows x64, `net8.0`/`net9.0`/`net10.0`, including an opt-in synthetic differential baseline against the official driver. Earlier/other server builds, non-Windows runtimes, high availability, stress and full release-gate acceptance remain open.
- **Recorded limits**: `ReturnValue` is unsupported; SQL Server `CALL` has no INOUT row or return code; GSS/SSPI, SM4 and two-phase/distributed transactions are not implemented; some typed binary layouts and extension families remain on the text path. Details and evidence live in the tracker and feature guide.

## Documents

| Document | Purpose |
| --- | --- |
| [Connection strings](connection-strings.md) | Every supported keyword, alias, default, enumeration value, validation rule, credential path and usage example. |
| [Detailed feature guide](feature-guide.md) | Behaviour contracts for COPY, LOBs, notifications, type bindings, readers, batches, routines, transactions, pooling and diagnostics. |
| [Development progress](kbconnector-development-progress.md) | The single current status record for milestones, work packages, feature acceptance, blockers and completion evidence. |
| [Unified driver design](kbconnector-design.md) | Scope, architecture, server identification, compatibility, types, built-in pooling, the PG path, metadata, and V9-to-V8 delivery gates. |
| [Feature and version matrix](kbconnector-feature-matrix.md) | Stable feature IDs, official evidence, candidate server profiles, proposed contracts and acceptance requirements. |
| [Development guide](kbconnector-development.md) | Repository setup, implementation order, dependencies, validation workflow and the definition of a completed feature. |
| [Live testing](live-testing.md) | Private opt-in server profiles, environment variables and security/acceptance test configuration. |
| [CI/CD and releases](ci-cd.md) | Windows/Linux offline gates, exact-package consumption, version tags, release notes and NuGet trusted publishing setup. |
| [Official driver inventory](reference/official-driver-inventory.json) | Paths and complete SHA-256 identities for the reference Kdbndp binaries, with framework metadata and selected static evidence. |

Use the design to understand intended behavior, the connection string reference to configure the driver, the matrix to identify a feature's requirements, and the tracker for current status and evidence. Update the tracker with each completed functional unit; do not maintain another editable completion list in the design or matrix.

All four compatibility modes use PG-wire. `Compatibility Mode` selects server SQL semantics; it does not translate arbitrary user SQL between dialects. Complete V9 acceptance remains in progress; read the tracker's functional table and closure inventory for the distinction between verified behavior and full acceptance.

All maintained project documentation is written in English. Keep temporary walkthroughs, review reports and decompiled source outside the repository. Retain durable technical facts and source references in the design, matrix or inventory where they belong. Official binary inventory evidence does not participate in runtime version detection or establish working server compatibility; keep static evidence, implementation progress, simulated validation and live server acceptance separate.
