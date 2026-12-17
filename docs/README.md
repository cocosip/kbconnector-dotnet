# KingbaseConnector Documentation

Baseline date: 2026-11-23. Last updated: 2026-12-17.

The repository implements a bounded four-mode public PG-wire driver (execution, preparation, batches, routines/output parameters/refcursors, typed text and binary COPY, LOBs, notifications, TransactionScope enlistment and built-in pooling) plus an explicit native MySQL wire backend. The native MySQL backend is verified with loopback peers only: there is no real MySQL server endpoint in this environment. Native MySQL currently covers protocol handshake/auth/TLS, text execution and results, Text SchemaOnly metadata through prepared statements, binary COM_STMT_EXECUTE execution, field-level SequentialAccess Text readers (incremental BLOB/string/JSON fields plus prepared binary rows), streaming stored procedures with InputOutput/Output mapping, on-demand streaming batches with per-command statuses, parameter substitution, local transactions and TransactionScope, bounded pooling with idle/lifetime expiry, background pruning, Minimum Pool Size warmup and continuous replenishment, pool-idle Keep Alive heartbeats and rent-time COM_RESET_CONNECTION, ChangeDatabase, stored procedures with input/output user variables, COM_STMT_PREPARE/CLOSE lifecycle, and sequential batches. Batch procedure output parameters, batch SchemaOnly combinations, real native MySQL LIVE and full type/routine parity remain open.

| Document | Purpose |
| --- | --- |
| [Connection string parameters](connection-strings.md) | Canonical keys, aliases, defaults, enums, validation and examples. |
| [Detailed feature guide](feature-guide.md) | COPY, LOBs, notifications, type bindings, readers, batches, routines, transactions and pooling contracts. |
| [Unified driver design](kbconnector-design.md) | Scope, architecture, server identification, compatibility, types, built-in pooling, the normal PG path and exceptional explicit MySQL endpoint, metadata, and V9-to-V8 delivery gates. |
| [Feature and version matrix](kbconnector-feature-matrix.md) | Stable feature IDs, official evidence, candidate server profiles, proposed contracts, and acceptance requirements. |
| [Development guide](kbconnector-development.md) | Repository setup, implementation order, dependencies, validation workflow, and the definition of a completed feature. |
| [Development progress](kbconnector-development-progress.md) | The single current status record for milestones, work packages, all matrix features, blockers, and completion evidence. |
| [CI/CD and releases](ci-cd.md) | Windows/Linux offline gates, exact-package consumption, version tags, release notes and NuGet trusted publishing setup. |
| [Official driver inventory](reference/official-driver-inventory.json) | Paths and complete SHA-256 identities for 25 Kdbndp.dll files representing 10 unique binaries, with framework metadata and selected static evidence. |

Use the design to understand intended behavior, the matrix to identify a feature's requirements, and the tracker for current status and evidence. Update the tracker with each completed functional unit; do not maintain another editable completion list in the design or matrix.

PG remains the default wire protocol in every compatibility mode. CompatibilityMode selects server SQL semantics; WireProtocol selects the connection backend; neither option translates arbitrary user SQL between dialects. The explicit MySQL backend and its protocol-isolated pool are implemented subsets verified against loopback peers (see the tracker for exact coverage and limits). Complete V9 acceptance remains in progress for many PG-wire and native MySQL features; read the tracker's functional table and closure inventory for the distinction between verified behavior and full acceptance.

All maintained project documentation is written in English. Keep temporary walkthroughs, review reports, and decompiled source outside the repository. Retain durable technical facts and source references in the design, matrix, or inventory where they belong. Official binary inventory evidence does not participate in runtime version detection or establish working server compatibility; keep static evidence, implementation progress, simulated validation and live server acceptance separate.
