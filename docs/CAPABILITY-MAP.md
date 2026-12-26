# DuckDB.EFCoreProvider — Capability Map & Limitations

This document is the published capability matrix for the provider. It serves two purposes:

1. **Limitations matrix** — what is supported, and what is not, for adoption decisions.
2. **Skip triage** — the EF Core relational specification suite contributes thousands of inherited tests;
   many are skipped. This map sorts the *reasons* into two buckets so the skip list is a capability map
   rather than an opaque "TBD".

**Targets:** EF Core 10.0.x and 11.0.x · .NET 10 and .NET 11 · DuckDB.NET 1.5.x · DuckLake 1.0. Last reviewed: 2026-11-15.

---

## Legend

- ✅ **Supported** — implemented and covered by tests.
- ⛔ **DuckDB limitation** — cannot be supported because of the DuckDB engine. Some are flagged by DuckDB
  itself as "not yet supported" and *may* lift as DuckDB evolves; they are still outside this provider's
  control.
- 🛠️ **Roadmap** — could be supported by the provider but is not implemented yet (the bulk of the `"TBD"`
  skips). Not a confirmed limitation.

---

## 1. Native DuckDB support ✅

| Area | Notes |
|---|---|
| CRUD via `SaveChanges` | insert / update / delete. A row may have a stable key, be referenced by dependants, and also carry its own outbound foreign key: scalar updates are supported, and explicitly modified outbound FK writes whose original and current provider values are equal are omitted when another write remains. A sole outbound-FK write is guarded by `IS DISTINCT FROM` plus a keyed concurrency probe so disconnected updates are preserved. |
| Generated keys & store-generated values | DuckDB `RETURNING`; referenced-table updates use a transactional `UPDATE` plus keyed `SELECT` because DuckDB 1.5.5 rejects `UPDATE ... RETURNING` while dependent rows exist; `UseAutoIncrement()` is backed by sequences |
| Optimistic concurrency | concurrency tokens |
| Transactions | commit / rollback |
| Migrations — create | tables, columns, indexes, sequences, comments, history table |
| LINQ query translation | joins (including `ASOF` joins), grouping (including `ROLLUP` / `CUBE` / `GROUPING SETS`), `QUALIFY` ranking filters, ordering, paging, aggregates, string/math/temporal, opt-in case-insensitive string comparisons and searches, row values, arrays, JSON traversal, set operations |
| JSON | `string`, `JsonDocument`, `JsonElement`, owned JSON via `ToJson()` |
| Arrays / `List<T>` | CLR arrays and lists, typed `INTEGER[]`-style store types |
| Type-mapping contract | EF model mappings and raw DuckDB.NET reader mappings are documented separately in [TYPE-MAPPINGS.md](TYPE-MAPPINGS.md) |
| NativeAOT | Compiled models and precompiled queries on native DuckDB and DuckLake, covered by a published NativeAOT consumer per profile. Value-type LIST and MAP columns can be written but not read, because DuckDB.NET instantiates their collections at run time; see the README's [NativeAOT section](../README.md#nativeaot) |
| Command extraction | Single-command `IQueryable<T>` and terminal `Count`, `LongCount`, `Any`, `Min`, `Max`, `Sum`, and `Average` commands can be captured without opening the context connection; snapshots contain exact SQL and provider parameter metadata/values. See [QUERY-COMMAND-PLANS.md](QUERY-COMMAND-PLANS.md) |
| File sources | `[FromParquet]`/`[FromCsv]`/`[FromJsonFile]` (and fluent `FromParquet`/`FromCsv`/`FromJsonFile`) → `read_parquet`/`read_csv`/`read_json` |
| Tiered storage (hot + cold) | `ToTieredStore(...)` + root-only ordered `.PartitionBy(p => p.By(..., "alias").ByMonth(..., "alias"))` + `.WithTieredView()` or `.WithReadModel<T>()` + `ArchiveTierAsync(...)`: provider-managed union views with optional EF projection types, `ToTieredView(...)` mapping with equivalent read-only-context pruning, bounded first publication via `BootstrapArchiveTierAsync(...)`, immutable active-cold trimming via `PlanArchiveRetentionAsync(...)` / `PublishArchiveRetentionAsync(...)`, fail-closed generation cleanup planning, and external-checkpoint recovery via `CaptureArchiveRecoveryCheckpointAsync(...)` / `PlanArchiveRecoveryAsync(...)` / `ApplyArchiveRecoveryAsync(...)`. Supports application-defined Hive names/order/transforms, inherited child layout, and root-scoped bindings when one child table participates in multiple independent archives. See [docs/TIERED-STORAGE.md](TIERED-STORAGE.md) and the [tiered compatibility matrix](TIERED-STORAGE-COMPATIBILITY.md) |
| Bulk insert | `DbContext.BulkInsert(...)` / `BulkInsertAsync(...)` via the DuckDB `Appender` (raw fast path — see §4) |
| Spatial (NetTopologySuite) | `UseNetTopologySuite()`; native DuckDB `GEOMETRY` columns (WKT is only the driver wire format) |
| Raw SQL | EF Core relational raw-SQL APIs |
| Resource settings | `MemoryLimit(...)` and `Threads(...)` apply DuckDB's global instance settings when a connection opens |
| Encryption at rest | `UseEncryptedDuckDB(path, keyProvider)` / `UseEncryptedDatabase(...)`: AES-256-GCM database and WAL encryption with keys resolved per attachment, plus DuckDB's `temp_file_encryption` for spilled query files. Not combinable with DuckLake or Quack, whose storage is encrypted by its own backend. See [ENCRYPTION.md](ENCRYPTION.md) |
| Database-first scaffolding | `dotnet ef dbcontext scaffold` (tables, columns, keys, unique constraints, indexes, sequences, FKs; `VIRTUAL` computed columns on DuckDB 2.0) |
| Storage format pinning | `StorageCompatibilityVersion("v1.5.0")` writes new native database files in an older storage format, so DuckDB 2.0 can create files that DuckDB 1.5 still opens. It also applies to encrypted files, which reject versions below v1.5.0 because those would weaken the encryption scheme. On DuckDB 2.0, `DuckLakeVersion("1.0")` selects the DuckLake specification, but DuckDB 1.5 still cannot open a local metadata file that DuckDB 2.0 wrote |

### DuckLake backend profile

`UseDuckLake(...)` is included in the main package and configures DuckLake as an attached backend catalog.
The profile is covered by real-extension functional tests, not inferred from native DuckDB behaviour.

| Area | DuckLake profile |
|---|---|
| Connection lifecycle | ✅ extension load, secret callback, safe `ATTACH`, and `USE` before EF uses provider-owned or caller-owned connections, including already-open connections |
| Queries / raw SQL | ✅ normal EF LINQ and relational raw SQL against the selected catalog |
| Tracked writes | ✅ insert/update/delete without `RETURNING`; affected-row optimistic-concurrency checks. DuckLake does not create physical foreign keys, so native DuckDB's dual-role FK-update limitation is not applied merely because the EF model contains the same logical inbound and outbound relationships. |
| Transactions | ✅ commit/rollback through DuckDB/DuckLake; explicit transactions can set snapshot author/message/extra information through `SetCommitMessageAsync(...)` |
| Initial schema | ✅ `EnsureCreated`; unsupported physical constraints and indexes are omitted |
| Bulk insert | ✅ DuckDB appender after provider-controlled connection initialization |
| Upsert | ✅ staged appender batch plus `MERGE INTO` |
| Read-only / named secret | ✅ dedicated profile options; credentials remain in the connection initializer |
| Dynamic unknown-shape SQL | ✅ `SqlQueryDynamicRawAsync` / `SqlQueryDynamicAsync` stream raw DuckDB.NET values with runtime column metadata; `SqlQueryDynamicCommandAsync` accepts unchanged named-parameter SQL or a captured provider command plan; known DML that needs an affected-row count uses `ExecuteSqlRawAsync` because DuckDB.NET readers currently report `RecordsAffected == -1` |
| Maintenance | ✅ typed snapshot, expiry, cleanup, orphan deletion, flush, merge, and rewrite operations; destructive lifecycle calls default to dry-run where DuckLake supports it |
| Historical LINQ | ✅ `DbSet.AsOfSnapshot(long)` / `DbSet.AsOfTimestamp(DateTimeOffset)` for an explicit table root, plus catalog-wide read-only context profiles for coherent joins |
| Additional catalogs | ✅ local catalogs through `AlsoAttach(...)` and secret-backed catalogs through `AlsoAttachNamedSecret(...)`; catalog-qualified dynamic/raw SQL is supported, while non-primary EF entity mapping remains roadmap |
| Physical PK/FK/unique/check/index | ⛔ not supported by DuckLake; EF metadata remains logical only |
| Sequences/store-generated values/SQL defaults | ⛔ store generation rejected; client-assigned or client-generated values required (literal defaults may exist in DDL but cannot be read back). `UseHiLo()` generates integer keys on the client from a counter table, for `SaveChanges` and `BulkInsert` |
| EF migrations | ✅ `Migrate()`, `database update` and plain scripts. Keyless history table; the lock claims one seeded row with a conditional `UPDATE` and relies on DuckLake commit conflicts. Widening type changes, renames, add/drop column and literal defaults apply in place; type conversions and required columns need `EnableMigrationTableRebuilds()`, which gives the table a new DuckLake identity for time travel; `SET SCHEMA` is rejected. See [DUCKLAKE.md](DUCKLAKE.md#ef-core-migrations) |
| `EnsureDeleted` | ⛔ explicitly rejected to avoid deleting shared/remote backing stores implicitly |
| Database-first scaffolding | ✅ local metadata through the `ducklake:/path/metadata.ducklake` design-time source; catalog-scoped, read-only, and keyless-first |
| SaveChanges batching | ✅ opt-in insert, update and delete batching; merged updates and deletes are preceded by a per-key row check, and unmerged updates and deletes by a condition row count, so missing rows, stale concurrency tokens and duplicated logical keys raise `DbUpdateConcurrencyException` before mutation |
| Provider tiered storage | ⛔ incompatible; DuckLake owns Parquet layout and file lifecycle |

See [DUCKLAKE.md](DUCKLAKE.md) for configuration, security, model rules, and operational guidance.

---

## 2. DuckDB limitations ⛔ (engine — not planned here)

### Concurrency & transactions
| Limitation | Evidence |
|---|---|
| Native DuckDB file is single-writer and embedded | One process can combine concurrent reader contexts with a writer; see the [native concurrency guide](NATIVE-DUCKDB-CONCURRENCY.md). `access_mode=READ_ONLY` permits multiple native-file readers when no process is writing. DuckLake concurrency instead depends on its metadata catalog, as documented in [DUCKLAKE.md](DUCKLAKE.md#concurrency-and-read-scaling) |
| No savepoints (no nested-transaction partial rollback) | `DuckDBRelationalTransaction.SupportsSavepoints => false` |
| Write-write conflicts fail the transaction instead of waiting | Opt in to `EnableRetryOnFailure()` to replay `SaveChanges`, `ExecuteUpdate`/`ExecuteDelete`, strategy-wrapped transactions, and `BulkInsert`/`Upsert` called outside a transaction. Classify a conflict yourself with `exception.IsWriteConflict()`. See the [native concurrency guide](NATIVE-DUCKDB-CONCURRENCY.md#readwrite-visibility-and-conflicts) |

### Migrations (`ALTER TABLE` surface)
DuckDB rejects most in-place constraint changes. The provider fails clearly by default; applications can opt
into a target-model table rebuild with `EnableMigrationTableRebuilds()`.
| Operation | Provider behaviour |
|---|---|
| Foreign key in `CREATE TABLE` | ✅ emitted and enforced; unsupported cascade actions become `NO ACTION` with a migration warning |
| Add / drop foreign key | clear `NotSupportedException`; ✅ opt-in table rebuild |
| Update / delete a referenced row | Keep the roles distinct: the row's primary/alternate-key identity can remain stable while an inbound child FK references it and the row also has an outbound FK. Scalar updates succeed through an affected-row-checked `UPDATE` without `RETURNING`, followed by a transactional keyed read-back when store-generated values are required. If EF explicitly marks the outbound FK modified but its original and current provider values are equal, the provider omits that column when another write remains; a sole FK write uses `IS DISTINCT FROM` and a keyed concurrency probe, preserving disconnected updates without issuing an unchanged physical write. Eligible multi-row updates can still use `UPDATE ... FROM (VALUES ...)`. A genuine outbound-FK change is never omitted: native DuckDB rejects it while an actual inbound dependant exists, and the provider reports the table and outbound column in an atomic `DbUpdateException`. The same reassignment succeeds when no inbound row exists. Bulk batching does not change or work around these semantics. Deleting a referenced row remains subject to the foreign-key constraint. |
| Add / drop primary, unique, or check constraint | clear engine error by default; ✅ opt-in table rebuild. DuckDB 2.0 adds a unique constraint in place, even when rebuilds are enabled |
| Add column with constraint / default / required | DuckDB 1.5: `Adding columns with constraints not yet supported`. ✅ DuckDB 2.0 (`NOT NULL`, `DEFAULT`, `UNIQUE`) |
| Add / alter computed (generated) column | `Adding generated columns after table creation is not supported yet`; DuckDB 2.0 rejects `STORED` first with `Can not create a STORED generated column!` |
| Add / drop / alter check constraint | DuckDB 1.5: `No support for that ALTER TABLE option yet!`; DuckDB 2.0: `No support for adding CHECK constraints with ALTER TABLE` |
| Add unique constraint | DuckDB 1.5: `No support for that ALTER TABLE option yet!`. ✅ DuckDB 2.0, except on a table referenced by another table's foreign key, which the provider rejects when generating the migration. DuckDB does not keep the declared constraint name |
| Drop unique constraint | `No support for that ALTER TABLE option yet!` |
| Drop primary key / drop PK column | `No support for that ALTER TABLE option yet!` |
| Rename table (incl. with PK / JSON column) | `No support for that ALTER TABLE option yet!` |
| Move table / sequence to another schema | DuckDB 1.5: `Not implemented Error: T_AlterObjectSchemaStmt`; DuckDB 2.0: parser error at `SCHEMA` / `SET` |
| Rename sequence | DuckDB 1.5: `Schema element not supported yet!`; DuckDB 2.0: `Renaming sequences is not yet supported` |
| Restart sequence (`StartsAt` change) | DuckDB 1.5: `ALTER SEQUENCE option not supported yet!`. ✅ DuckDB 2.0 through `setval(..., false)` |

These rows are selected by `IDuckDBEngineCapabilities`, which the provider resolves from the loaded native library at
the composition boundary: DuckDB 2.0 enables `SupportsAddColumnConstraints`, `SupportsAddUniqueConstraint` and
`SupportsSequenceSetValue` for native profiles only. For the Quack profile, DuckDB 2.0 turns off
`SupportsRemoteBulkInsertInTransaction`, so a `BulkInsert` inside a transaction is sent as SQL (see
[QUACK.md](QUACK.md#bulk-insert-and-upsert)). For the DuckLake profile, DuckDB 2.0 enables
`SupportsDuckLakeVersionSelection`; without it, `DuckLakeVersion(...)` fails when the options are validated.

### Indexes
Basic indexes work (single/composite column, unique, expression). The following are DuckDB engine limitations:
| Operation | DuckDB behaviour (probed) |
|---|---|
| Descending index / per-column sort direction | `CREATE INDEX ... (col DESC)` is accepted but the direction is discarded — a persisted index reads back as `CREATE INDEX ... (col)`, so direction cannot be round-tripped |
| Partial / filtered index (`WHERE`) | `Not implemented Error: Creating partial indexes is not supported currently` |
| Rename index | `Not implemented Error: Schema element not supported yet!` |

### Types & schema
| Limitation | Evidence |
|---|---|
| `STORED` generated columns (only `VIRTUAL` exist) | DuckDB: `Can not create a STORED generated column!` (probed) |
| Computed columns are reverse-engineered only on DuckDB 2.0 | DuckDB 2.0 populates `information_schema.columns.is_generated` / `generation_expression`, so generated columns scaffold as `VIRTUAL` computed columns. DuckDB 1.5 leaves them `NULL`; the expression stays in `column_default` with no distinguishing flag and scaffolds as a default (probed) |
| Multidimensional arrays | `NotSupportedException("Multidimensional arrays are not supported")` |

### Query translation
| Limitation | Evidence |
|---|---|
| Correlated columns in `LIMIT` / `OFFSET` | `DuckDBQuerySqlGenerator` |
| `WITH ORDINALITY` | worked around via `generate_subscripts` |
| `array_contains` searching for `NULL` elements | `DuckDBQueryableMethodTranslatingExpressionVisitor` |
| `DateTimeOffset` with non-zero offset | skipped spec tests ("DateTimeOffset with non-zero offset") |
| `DateTimeOffset.DateTime`, `Offset` and `ToOffset` | `TIMESTAMPTZ` stores the instant, not the original offset (`DuckDBSkipReasons.OffsetNotStored`); `UtcDateTime`, `LocalDateTime` and constant-offset constructors translate. `new DateTimeOffset(dateTime)` reads the value as UTC in SQL, but EF evaluates a constructor at the top of a `Select` on the client, where .NET applies the machine's local offset |
| `DateTimeOffset` calendar members (`Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `DayOfWeek`) and `AddMonths` / `AddYears` | read in UTC, not the value's original offset, because `TIMESTAMPTZ` does not store it; this matches the +00:00 offset values materialise with and does not depend on the session's `TimeZone` |
| Sub-microsecond `DateTime` / `DateTimeOffset` ticks | timestamps store whole microseconds; `AddTicks` and fractional `Add*` amounts resolve to microseconds, and spec tests whose fixture seeds sub-microsecond ticks are skipped with `DuckDBSkipReasons.SubMicrosecondTicksNotStored` |

---

## 3. Roadmap 🛠️ (not yet implemented — the "TBD" backlog)

The large majority of skipped spec tests carry the generic `DuckDBSkipReasons.Tbd` ("TBD") reason. These
are **not** confirmed engine limitations — they are areas that have not yet been implemented or
investigated. Known clusters:

- **Migrations:** JSON-column migrations and owned↔JSON conversions, complex-type-to-JSON mapping,
  sequence `RESTART`/`INCREMENT BY` alters, multiline comments, multi-op table rename, raw `SqlOperation`.
  (Descending / filtered / rename indexes are confirmed engine limitations — see §2 Indexes.)
- **Query/spec backlog:** assorted ad-hoc query scenarios, some grouping / set-operation edge cases,
  precompiled-query pregeneration, and other inherited relational-spec coverage.
- **Next-major API ergonomics:** move `UseAutoIncrement()` into the conventional
  `Microsoft.EntityFrameworkCore` namespace. It remains in `DuckDB.EFCoreProvider.Extensions` for the current
  major to avoid creating ambiguous extension resolution or a misleading binary-compatibility shim in a minor
  release.

> **Triage status.** The "can't" bucket above (§2) is evidence-backed and stable. Reclassifying every
> individual `"TBD"` skip into roadmap-vs-limitation is an ongoing effort; until a skip is moved to a
> specific reason it should be read as **roadmap/uninvestigated**, not as a confirmed limitation.

### Skip-reason taxonomy

New skips should use a specific reason from `DuckDBSkipReasons` so this map stays accurate:

| Constant | Meaning |
|---|---|
| `NotSupportedByDuckDB` | confirmed DuckDB engine limitation (§2) |
| `NotYetImplemented` | provider roadmap (§3) |
| `Investigating` | failure under investigation; not yet classified |
| `Tbd` | legacy/generic backlog marker — prefer one of the above for new skips |

---

## 4. Provider vs. DuckDB feature gaps 🔌

These are things **DuckDB can do but the provider does not expose through the EF Core model / LINQ layer**.
They are distinct from §2 (which is what DuckDB itself cannot do). Most remain usable via **raw SQL**
(`FromSql`, `SqlQuery`, `ExecuteSql`) — you lose LINQ composition and type safety, not the capability.

### Data ingestion / external sources
| DuckDB feature | Provider | Notes |
|---|---|---|
| `read_parquet` | ✅ exposed | `[FromParquet]` / `FromParquet(...)` |
| `read_csv` / `read_json` | ✅ exposed | `[FromCsv]` / `[FromJsonFile]` and fluent equivalents |
| `COPY` export to Parquet | ✅ exposed | `ExportToParquet` / `ExportToParquetAsync` over translated queries |
| Other `COPY` import/export formats | ❌ not exposed | raw SQL only |
| `httpfs` / S3 / GCS / remote URLs | ✅ configurable | `LoadExtension("httpfs")` plus `ConfigureConnection(...)` for secrets |
| DuckLake `ATTACH` (additional catalogs) | ✅ partially exposed | `AlsoAttach(...)` adds local catalogs and `AlsoAttachNamedSecret(...)` adds catalogs configured by caller-created `TYPE ducklake` secrets; catalog-qualified dynamic/raw SQL works, non-primary EF entity mapping is roadmap |
| Other DuckDB `ATTACH` targets | ❌ not exposed | raw SQL only |

### Analytical SQL constructs
| DuckDB feature | Provider |
|---|---|
| `PIVOT` / `UNPIVOT` | ❌ raw SQL only |
| `QUALIFY` | ✅ `QualifyRowNumber(...)`, `QualifyRank(...)` and `QualifyDenseRank(...)` on an ordered query; the ordering becomes the window ordering, and partition and ordering keys must be scalar values |
| `ASOF` joins | ✅ `AsOfJoin(...)` and `LeftAsOfJoin(...)`; the condition combines up to six equalities with exactly one inequality, each comparing scalar outer and inner values |
| `SAMPLE` | ❌ raw SQL only |
| `GROUPING SETS` / `ROLLUP` / `CUBE` | ✅ `GroupByRollup(...)`, `GroupByCube(...)` and `GroupByGroupingSets(...)` with `EF.Functions.Grouping(...)`; scalar key members only, aggregate projections only (group elements cannot be queried) |
| `SUMMARIZE` | ❌ raw SQL only |
| Window functions | ➖ only EF Core's generic support, plus the ranking functions used by the `QUALIFY` operators |

### Types
| DuckDB type | Provider |
|---|---|
| `STRUCT` | ✅ opt-in EF complex-property mapping through `UseStructMapping()`; scalar `Dictionary<string, object>` properties remain unsupported |
| `MAP` | ✅ `Dictionary<K,V>`, `IDictionary<K,V>` and `IReadOnlyDictionary<K,V>` with scalar keys and values; indexer, `ContainsKey` and `Count` translate; written by `SaveChanges`, `BulkInsert` and `Upsert` |
| `UNION` | ❌ no mapping |
| `LIST` / `ARRAY` | ✅ arrays / `List<T>`, and nested `T[][]` / `List<List<T>>` |
| Multidimensional arrays | ⛔ unsupported (`NotSupportedException`) — see §2 |
| `HUGEINT` / Int128 | ❌ no mapping |
| native `ENUM` | ❌ CLR enums map to the underlying numeric/string, not a DuckDB `ENUM` |
| `BIT` | ❌ no mapping |
| `INTERVAL` | ➖ partial (via `TimeSpan` converters), no dedicated mapping |

Raw ADO.NET and dynamic-result reads use DuckDB.NET's broader value surface, including `BigInteger` for
`HUGEINT` and recursively nested lists/dictionaries for supported composite types. That raw-reader support does
not make those types persistable EF entity properties. See [TYPE-MAPPINGS.md](TYPE-MAPPINGS.md).

### Extensions
| Extension | Provider |
|---|---|
| `spatial` | ✅ auto-loaded (NetTopologySuite); native `GEOMETRY` storage — WKT is only the DuckDB.NET wire format (reads via `ST_AsWKT`, writes via `ST_GeomFromText`) |
| `json` | ✅ built-in |
| full-text search (`fts`) | ❌ not exposed |
| database scanners (Postgres / MySQL / SQLite `ATTACH`) | ❌ not exposed |
| `httpfs`, `azure`, `excel`, others | ✅ generic loading via `LoadExtension(...)`; feature-specific LINQ APIs vary |

### Write performance
| DuckDB capability | Provider |
|---|---|
| `Appender` (high-throughput bulk load) | ✅ exposed via `DbContext.BulkInsert(...)` (raw fast path; bypasses change tracking; on native DuckDB and Quack, generated keys are reserved from their column default and written back; on DuckLake, `UseHiLo()` keys are assigned). Native DuckDB `SaveChanges` uses `RETURNING`; DuckLake uses non-returning commands plus affected-row checks. |

### Functions
Only a subset of DuckDB's large function library is LINQ-translatable. In addition to common string / math /
date / regex operations, the provider exposes `SplitPart`, `StandardDeviationSample`, `ArgMax`, `ArgMin`, and `Grouping`
through `EF.Functions`. Other DuckDB-specific functions (`list_*`, `map_*`, many helpers) require raw SQL.

---

## 5. Adoption summary

| Workload | Fit |
|---|---|
| Analytical / reporting / dashboards (read-heavy) | ✅ Good fit |
| Embedded / edge / desktop local store | ✅ Good fit |
| ETL / Parquet querying | ✅ Strong fit |
| Shared lakehouse catalog / object-storage analytics through DuckLake | ✅ Good fit when the application owns logical uniqueness and schema deployment |
| Using DuckDB as a full analytical engine (PIVOT/SUMMARIZE, CSV/JSON/remote ingestion, native nested types, bulk-load) | ➖ Largely via raw SQL only — see §4 |
| Multi-instance / high-concurrency OLTP system-of-record | ⛔ Not suitable (engine) |
