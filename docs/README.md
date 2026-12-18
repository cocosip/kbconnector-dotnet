# KingbaseConnector Documentation

Baseline date: 2026-11-23. Last updated: 2026-12-18.

The repository implements a bounded four-mode public PG-wire driver (execution, preparation, batches, routines/output parameters/refcursors, typed text and binary COPY, LOBs, notifications, TransactionScope enlistment and built-in pooling). Oracle, MySQL, PostgreSQL and SQL Server mode instances of KingbaseES all use PG-wire; `CompatibilityMode` selects server SQL semantics. This connector does not implement the native MySQL client protocol and has no `Wire Protocol` setting.

Official Kingbase JDBC (`kingbase8`/PostgreSQL JDBC) and ADO.NET (`Kdbndp`) drivers also connect over PG-wire. Some newer KingbaseES MySQL-compatible versions document an optional server-side `kdb_mysql_protocol` plugin on a separate `extension_protocol_port` for standard MySQL native clients; that extension is separate from this connector. See [MySQL协议兼容迁移最佳实践](https://docs.kingbase.com.cn/cn/KES-V9R3C18/migration/best_practice/mysql_protocol_practice/).

| Document | Purpose |
| --- | --- |
| [Connection string parameters](connection-strings.md) | Canonical keys, aliases, defaults, enums, validation and examples. |
| [Detailed feature guide](feature-guide.md) | COPY, LOBs, notifications, type bindings, readers, batches, routines, transactions and pooling contracts. |
| [Unified driver design](kbconnector-design.md) | Scope, architecture, server identification, compatibility, types, built-in pooling, the PG path, metadata, and V9-to-V8 delivery gates. |
| [Feature and version matrix](kbconnector-feature-matrix.md) | Stable feature IDs, official evidence, candidate server profiles, proposed contracts, and acceptance requirements. |
| [Development guide](kbconnector-development.md) | Repository setup, implementation order, dependencies, validation workflow, and the definition of a completed feature. |
| [Development progress](kbconnector-development-progress.md) | The single current status record for milestones, work packages, all matrix features, blockers, and completion evidence. |
| [CI/CD and releases](ci-cd.md) | Windows/Linux offline gates, exact-package consumption, version tags, release notes and NuGet trusted publishing setup. |
| [Official driver inventory](reference/official-driver-inventory.json) | Paths and complete SHA-256 identities for 25 Kdbndp.dll files representing 10 unique binaries, with framework metadata and selected static evidence. |

Use the design to understand intended behavior, the matrix to identify a feature's requirements, and the tracker for current status and evidence. Update the tracker with each completed functional unit; do not maintain another editable completion list in the design or matrix.

All four compatibility modes use PG-wire. CompatibilityMode selects server SQL semantics; it does not translate arbitrary user SQL between dialects. Complete V9 acceptance remains in progress; read the tracker's functional table and closure inventory for the distinction between verified behavior and full acceptance.

All maintained project documentation is written in English. Keep temporary walkthroughs, review reports, and decompiled source outside the repository. Retain durable technical facts and source references in the design, matrix, or inventory where they belong. Official binary inventory evidence does not participate in runtime version detection or establish working server compatibility; keep static evidence, implementation progress, simulated validation and live server acceptance separate.
