# Changelog

All notable changes to `DuckDB.EFCoreProvider` are documented here. The package follows [semantic versioning](VERSIONING.md); the same notes ship in the NuGet package's release notes.

## Unreleased

- Committing a transaction that DuckDB has aborted now throws a `DuckDBException`. When an application caught an error,
  such as a constraint violation, inside its own transaction and then called `Commit`, DuckDB rolled everything back
  but reported success, so the writes made before the error were lost silently. This applies to native, DuckLake and
  Quack transactions, to `GetDbTransaction()`, and to `UseTransaction` when EF Core commits. The transaction can still
  be rolled back or disposed afterwards. Each commit runs one extra trivial statement, about 0.03 ms locally and one
  more round trip over Quack.

## 1.37.0

These packages still include DuckDB 1.5.6. The release prepares the provider for DuckDB 2.0 from the same source: it
reads the version of the loaded native library once and uses 2.0 features only when that library is DuckDB 2.0 or
later.

### Added

- `StorageCompatibilityVersion("v1.5.0")` sets the storage format of new native and encrypted database files, so that
  files created by an application on DuckDB 2.0 can be opened by DuckDB 1.5. It is validated with the other options. A
  native connection fails if its database instance was already opened with another version. Encrypted databases reject
  versions below v1.5.0, which would downgrade DuckDB's encryption scheme.
- `DuckLakeVersion("1.0")` selects the DuckLake specification of the primary catalog and every writable `AlsoAttach`
  catalog. It requires DuckDB 2.0. On DuckDB 1.5, whose DuckLake extension cannot select a version, it fails when the
  options are validated. Read-only and historical profiles cannot select one. It does not make a local metadata
  file written by DuckDB 2.0 readable in DuckDB 1.5.

### Changed

- Database-first scaffolding now includes `UNIQUE` constraints, as unique indexes with EF's default names, because
  DuckDB does not keep declared constraint names. Scaffolding an existing database again adds them to the model.
- Identifiers that are keywords or function names in DuckDB 2.0 are now quoted: 230 names, in addition to every DuckDB
  1.5 name. Generated SQL can contain more quoted names; results are unchanged.

### On DuckDB 2.0 only

- Migrations add required and defaulted columns and unique constraints in place, even when
  `EnableMigrationTableRebuilds()` is on. A table rebuilt for another constraint change still absorbs the unique
  constraint. `ADD UNIQUE` and required `ADD COLUMN` on a table referenced by another table's foreign key fail when
  the migration is generated, naming the foreign key, instead of with DuckDB's `Dependency Error`.
- Sequences restart with `SELECT setval(..., false)`. DuckDB has no `ALTER SEQUENCE ... RESTART`.
- The migrations generator logs when it emits SQL that needs DuckDB 2.0.
- `VIRTUAL` generated columns are scaffolded as computed columns. DuckDB 1.5 does not report them, so there the
  expression is still scaffolded as a default.
- `BulkInsert` over Quack works inside a transaction. It would fail with `cannot start a transaction within a
  transaction` and end the caller's transaction, because the 2.0 Quack extension opens a remote transaction of its own
  for typed chunks. The rows of such an insert, including every `BulkInsert` with `EnableRetryOnFailure()`, go as
  `INSERT ... VALUES` statements instead. Inserts outside a transaction, and all inserts on DuckDB 1.5, keep the faster
  typed-chunk route.

## 1.36.4

- Fix `BulkInsert` over Quack for a table whose column default reads a sequence, such as a `UseAutoIncrement()` key.
  It failed with `Sequence with name ... does not exist`, because DuckDB bound the default on the client. The provider
  now sends the rows of such a table as `INSERT ... VALUES` statements that the server binds, in one transaction when
  there is more than one statement.
- Fix `BulkInsert` over Quack for a table that changed on the server after the client's connection opened. If the
  table had been recreated with its columns in another order, values were stored in the wrong columns with no error,
  because Quack sends typed chunks by position. A new table, or an added or dropped column, made the insert fail. The
  provider now compares the columns before each insert and uses `INSERT ... VALUES` when they differ. Tables that have
  not changed and have no sequence default keep the faster typed-chunk route.
- Disposing a Quack transaction that the server has already ended no longer throws `cannot rollback - no transaction
  is active` in place of the error that ended it. An explicit `Commit` or `Rollback` still reports it.
- Fix `double` and `float` constants that are `NaN` or infinite. They were written without quotes, which DuckDB reads
  as a column name, so queries with such a constant and `Upsert` over Quack failed.

## 1.36.3

- Fix a `TimeOnly` constant compared with a `TIMETZ` column matching nothing when the DuckDB session `TimeZone` is
  not UTC. The session zone defaults to the machine's, so this affected any machine away from UTC. The constant was
  written as `TIMETZ '23:59:00'`, which DuckDB 1.5 reads at the session's offset, while a `TimeOnly` parameter
  arrives as a `TIME` and is stored at `+00`. `Where(row => row.Opens == new TimeOnly(23, 59))` therefore found no
  rows that `SaveChanges` had written, although the same comparison with a variable did. The constant is now
  written as `TIME '23:59:00'::TIMETZ`, the value a parameter produces. Migration seed data and native column
  defaults were written the same way, so on a machine away from UTC earlier versions stored those values at the
  session's offset, as DuckLake column defaults and `TIMETZ` strings in raw SQL still are. Such a value reads
  back with the right clock time but equals neither a constant nor a parameter; to bring existing rows into
  line, run `UPDATE t SET c = c::TIME::TIMETZ`, which keeps the clock time and resets the offset.
- Fix `TimeOnly` constants on a time column whose type is not spelt as the provider spells it.
  `HasColumnType("time")`, `"timetz"` or `"TIME WITH TIME ZONE"` wrote the constant without quotes, as in
  `= 23:59`, which DuckDB rejects with a parser error. The literal now follows the column's DuckDB type rather
  than the exact text of its name.
- Write every digit of a `TimeOnly` constant on a `TIME_NS` column. A whole-second value was written as
  `'10:05:3000'::TIME_NS`, which DuckDB 1.5 happens to read as `10:05:30` and DuckDB 2.0.1 rejects.
- `ValueTranslationRegressionTests` no longer depends on the machine's time zone, and its `TIMETZ` test runs in a
  session away from UTC so that CI covers the fix above. Its `DateTimeOffset` constructor test asserted on a
  projection, which was never translated: EF evaluates a constructor at the top of a `Select` on the client,
  where .NET gives an unspecified `DateTime` the machine's local offset. `new DateTimeOffset(dateTime)` reads the
  value as UTC where it is translated to SQL, such as in `Where`, `OrderBy` or an aggregate. The test now checks
  those.

## 1.36.2

- Upgrade `Skuirrels.DuckDB.NET.Data.Full` from 1.5.7 to 1.5.8, which reads `DECIMAL` columns of more than 18
  digits, such as `DECIMAL(28,12)`, without `BigInteger`. The old read allocated for every value and had become
  about twice as slow on .NET 11. In the driver's benchmark, reading 2.6 million `DECIMAL(28,12)` values drops from
  259 ms to 34 ms on .NET 10 and from 563 ms to 27 ms on .NET 11, with nothing allocated per value. Such a value
  now keeps the scale of its column, as a `DECIMAL` of 18 digits or fewer already did: `1.5` in a `DECIMAL(28,12)`
  column reads as `1.500000000000`. The values compare equal, but `ToString()` and serialised output now show the
  trailing zeros. This applies when the digits fit the 96 bits of `System.Decimal` and the column's scale is 28 or
  less; larger values are rounded as before.
- Fix split queries whose `Skip`/`Take` page sits in a joined subquery returning empty or incomplete collections,
  with no error. EF Core 10.0.16 and 11.0.1 add the key ordering that makes each split command choose the same rows
  only to the outer query, so a subquery ordered by a non-unique column, such as `OrderBy(p => p.Name).Take(10)`
  followed by a reference navigation, or a lateral `Take` after `SelectMany`, could choose different rows in each
  command (dotnet/efcore#39206). The provider now copies that ordering into the paged subquery, as EF's own fix on
  `release/10.0` does, so the change has no effect once EF ships it. Single queries are unchanged. DuckDB 2.0.1
  exposed the problem, but DuckDB 1.5 gave no ordering guarantee either. Four split-include tests that were
  skipped now run.
- Build against EF Core 10.0.16 and 11.0.1, and require them as the minimum: EF10 packages now depend on
  `[10.0.16, 10.1.0)` and EF11 packages on `[11.0.1, 11.1.0)`. The `dotnet-ef` tool manifests move to the same
  versions.
- Fix concurrent DuckLake contexts in one process on the same local metadata file. Each connection used its own
  DuckDB instance and attached the single-client file independently, so concurrent contexts did not see each
  other's commits and DuckLake could not report their conflicts. Several migrators could all claim the migrations
  lock and apply the same migrations, the lock could be left held, and the metadata could be corrupted. Writable
  contexts for the same file now share one in-memory host instance with a single attachment, released when the last
  of their connections is disposed, and attaching the catalog is serialised, so concurrent contexts can also create
  a new catalog. `Exists()` reports a missing local metadata file without opening a probe instance.
  `ConfigureConnection(...)` now runs on the shared instance for each connection, so it must be idempotent,
  such as `CREATE OR REPLACE SECRET`. Read-only and snapshot contexts, named-secret catalogs and explicit hosts are
  unchanged. This also fixes the intermittent `DuckLakeMigrationsTests` lock timeout in CI.

## 1.36.1

- Documentation only, no code changes: the README now explains running Dapper or ADO.NET on the context's
  connection. Open it with `Database.OpenConnectionAsync()` first, because a connection that Dapper opens itself
  skips extension loading, `ConfigureConnection`, and DuckLake or encrypted catalogue attachment, so its queries
  reach the empty host database. New tests cover Dapper queries, commands and shared transactions on native
  DuckDB and DuckLake.

## 1.36.0

- NativeAOT: applications published with `PublishAot`, using a compiled model and precompiled queries, now run on
  native DuckDB and DuckLake. `dbcontext optimize` rejected models with `DECIMAL` columns, and precompiled queries
  reading `DateTimeOffset`, `TIMETZ`, `BLOB`, `BLOB[]`, MAP or STRUCT key values failed to compile because they
  call provider helpers that were not public. At run time, LIST properties, local-list `Contains`, MAP writes and
  `TimeSpan` and `char` reads failed. LIST mappings in compiled models now receive their converter, comparer and
  JSON reader/writer as factories, so they need no runtime generic instantiation, and the `TimeSpan` and `char`
  mappings keep the provider's converter, which precompiled queries cast to. Without dynamic code, LIST values are
  copied element by element, MAP parameters bind through a non-generic ordered dictionary, and a LIST mapping that
  cannot be instantiated, such as for a `Contains` parameter, falls back to a non-generic mapping. Reading
  value-type LIST and MAP columns still needs a DuckDB.NET change. The README lists this and EF Core's own
  NativeAOT gaps.
- `DuckDBDecimalTypeMapping.Default` is now a static property rather than a field, as compiled models require.
  It is in an internal namespace, but code compiled against the field must be recompiled.

## 1.35.0

- Fix `TotalDays`, `TotalHours` and the other `TimeSpan.Total*` members of a `DateTime` or `DateTimeOffset`
  subtraction, such as `(later - earlier).TotalDays`. They returned the negated value as a whole number of calendar
  boundaries crossed, so 2.23 days came back as -2 and 23:00 to 01:00 the next day as one day. They now return
  elapsed time with its fraction and .NET's sign, computed from `epoch_us`, and also translate when the operands are
  nullable, as in `(a - b).Value.TotalHours`, or when a value converter keeps the `DateTime` or `DateTimeOffset`
  type, such as one that sets `DateTimeKind`.
- `DateTime` and `DateTimeOffset` now translate `AddHours`, `AddMinutes`, `AddSeconds`, `AddMilliseconds`,
  `AddMicroseconds` and `AddTicks`. Fractional amounts are rounded to whole microseconds, the precision of DuckDB
  timestamps, and `AddTicks` truncates the tick count towards zero to whole microseconds.
- `DateTime.DayOfWeek` and `DateTimeOffset.DayOfWeek` now translate to `dayofweek`, which compares directly with
  `DayOfWeek` values. A `DateTimeOffset` weekday is read in UTC, matching the +00:00 offset that `TIMESTAMPTZ`
  values materialise with, so it does not depend on the machine's time zone.
- Fix `DateTimeOffset.AddDays` landing an hour out when the result crossed a daylight-saving change in the
  session's `TimeZone`. It now adds 24 hours per day, as .NET does.
- `DateTimeOffset.Year`, `Month`, `Day`, `Hour`, `Minute` and `Second` are now read in UTC, and `AddMonths` and
  `AddYears` follow the UTC calendar. They previously used the session's `TimeZone`, which DuckDB takes from the
  machine, so results changed with the server's time zone and could disagree with the loaded value, which
  materialises at +00:00. On a machine whose time zone is not UTC, queries that filter or group on these members
  can return different rows from before.
- Add `UseCaseInsensitiveStringComparisons()`, which makes string `==`, `!=`, `IN` lists and list `Contains`
  case-insensitive for the context, including joins between unrelated string columns, by adding `COLLATE nocase` to
  the comparison in the query. It changes no DuckDB setting, so other connections and contexts on the same database
  are unaffected, and needs no migration. Operands that already have a collation, from `UseCollation(...)` or
  `EF.Functions.Collate(...)`, keep it, and foreign keys compared with their principal keys, as in navigations and
  `Include`, stay case-sensitive, as do group element lookups. DuckDB evaluates these comparisons over each row with `lower(...)`, so they do not use an index.
  `UseCaseInsensitiveStringSearches()` still covers only `StartsWith`, `Contains` and `EndsWith`.
## 1.34.0

- EF Core migrations now work on the DuckLake profile: `Database.Migrate()`, `dotnet ef database update` and
  `dotnet ef migrations script` no longer throw `NotSupportedException`. The history table is created without a
  physical key, and the migrations lock claims one seeded `__EFMigrationsLock` row with a conditional `UPDATE`, so
  DuckLake's commit conflicts serialise concurrent migrators. Clear a stale DuckLake lock with
  `UPDATE "__EFMigrationsLock" SET "Holder" = NULL, "Timestamp" = NULL WHERE "Id" = 1`. The Quack profile still
  rejects migrations.
- On DuckLake, migrations apply renames, added and dropped columns, widening type changes and literal defaults in
  place, and reject narrowing or cross-type changes, required columns added to existing tables, columns made
  required and `ALTER TABLE ... SET SCHEMA` while the script is generated. With `EnableMigrationTableRebuilds()`,
  type conversions, required columns and columns made required are applied by rebuilding the table, together with the
  migration's other column changes to that table. The copy fills added and newly required columns from the
  migration's `defaultValue`. A rebuild gives the table a new DuckLake identity, so time travel on it cannot reach back
  past the rebuild.
- On DuckLake, a column added by a migration gets its default as an untyped literal, such as `DEFAULT 'false'`,
  because `ADD COLUMN` rejects typed literals such as `DEFAULT false`.
- Fix `EnableBulkUpdateBatching()` and `EnableBulkDeleteBatching()` silently skipping a row that another context
  had already deleted. Each merged update or delete run is now preceded by a count of its keys that match exactly
  one row, so a missing row raises `DbUpdateConcurrencyException` before the run changes anything, as the
  unbatched path does. The exception's `Entries` name only the entities whose row is missing or duplicated. The
  count costs one extra query per run: in a local 20,000-row measurement, batched updates took about 35% longer
  and batched deletes about 55% longer, and both remain about four times faster than unbatched.
- A merged update or delete run now always runs in a transaction. With `AutoTransactionBehavior.Never`, the batch
  opens and commits its own transaction so a concurrent change cannot slip between the row count and the write.
- A database error raised by a merged update or delete, such as a write-write conflict, now surfaces while EF reads
  the batch's results rather than when the command starts. `SaveChanges` still throws the same `DbUpdateException`,
  and `EnableRetryOnFailure()` still retries conflicts, but `DbCommandInterceptor.CommandFailed` is not raised for
  it, which matches EF's behaviour for later statements in a batch.
- `EnableBulkInsertBatching()`, `EnableBulkUpdateBatching()` and `EnableBulkDeleteBatching()` now work on the
  DuckLake profile instead of throwing `NotSupportedException`. Because DuckLake does not enforce keys, a key shared
  by several rows also fails the run, and updates and deletes that cannot be merged, such as those with a
  concurrency token, are preceded by a count of the rows their conditions match.
- On the Quack profile, which runs one statement per command, `SaveChanges` updates and deletes keep the per-row
  path; insert batching is unchanged. A custom engine capability set without `RETURNING` and without multiple
  statements per command now rejects `SaveChanges` batching with `NotSupportedException`.

## 1.33.0

- MAP parameters now bind as native DuckDB MAP values instead of DuckDB's quoted MAP text, so the provider no longer
  formats or escapes map entries itself.
- `BulkInsert` and `Upsert` now write `Dictionary<K,V>`, `IDictionary<K,V>` and `IReadOnlyDictionary<K,V>` MAP
  properties through the appender instead of rejecting them. Keys and values with value converters, such as enums,
  are converted first.
- Upgrade `Skuirrels.DuckDB.NET.Data.Full` from 1.5.6 to 1.5.7, which adds MAP parameter binding and appender writes,
  rejects out-of-range and lossy numeric appender writes instead of corrupting the column, and discards incomplete
  appender rows instead of flushing them.

## 1.32.0

- With `EnableRetryOnFailure()`, `BulkInsert`, `BulkInsertAsync`, `Upsert` and `UpsertAsync` called outside a
  transaction are now retried after a write-write conflict. Each attempt runs in a provider-owned transaction, so
  the whole call, including every `Upsert` batch, commits or rolls back as one unit. Inputs that can only be
  enumerated once are buffered so a replay sees the same entities. Inside a caller's transaction the calls run once,
  as before, and without a retrying strategy they do not start a transaction.
- New `exception.IsWriteConflict()` extension method reports whether an exception, or any exception it wraps, is a
  DuckDB or DuckLake write-write conflict: the same classification the retrying strategy uses.
- New `UseHiLo()` on `ModelBuilder` and on key properties generates integer keys on the client from blocks
  reserved in a one-row counter table (`__EFHiLo` by default), so DuckLake, which has no sequences, can generate
  keys for `SaveChanges` and `BulkInsert`. The counter is created on first use above the largest existing key, and
  blocks are committed outside the caller's transaction. It also works on native DuckDB; the Quack profile rejects
  it because its sequences already generate keys.
- `BulkInsert` on the Quack profile now reserves generated keys from the remote column default, as native DuckDB
  does, and writes them back to the entities.
- Dictionaries now map to native `MAP(K, V)` columns. `Dictionary<K,V>`, `IDictionary<K,V>` and
  `IReadOnlyDictionary<K,V>` properties with scalar keys and values round-trip through `SaveChanges`, create
  `MAP` columns in migrations, and are change-tracked by entry. Queries translate the indexer, `ContainsKey` and
  `Count`. `BulkInsert` and `Upsert` reject MAP properties, because the DuckDB.NET appender cannot write them.
- Nested lists now map to native nested `LIST` columns: `int[][]` becomes `INTEGER[][]` and
  `List<List<string>>` becomes `VARCHAR[][]`. Queries can index into an inner list and use `Contains` on it.
- `GetDuckDBStoreTypeMapping` and scaffolding now report supported `MAP(K, V)` store types as dictionary
  properties, and nested `T[][]` store types as nested lists.
- Fixed a store-type-only lookup of a list type such as `INTEGER[]` returning the element's scalar mapping.
- Fixed compiled models for list properties whose mapping needs a value converter, such as `int[]` and
  `List<Guid>`: the generated model failed to compile. List and MAP mappings are now rebuilt from their
  element mappings in the compiled model.
- `QUALIFY`: `QualifyRowNumber`, `QualifyRank` and `QualifyDenseRank` filter an ordered query by
  `row_number()`, `rank()` or `dense_rank()` over a partition, for example the latest order per customer. The
  query's ordering becomes the window ordering; `new { }` ranks all rows as one partition. Paging or `DISTINCT`
  before the operator is applied first, and later operators compose over the filtered rows.
- `ASOF` joins: `AsOfJoin` and `LeftAsOfJoin` match each outer row with the nearest inner row, translating to
  `ASOF JOIN` and `ASOF LEFT JOIN`. The condition combines up to six equalities with exactly one inequality, and
  the inner side can be a filtered or paged query.
- Both operators validate their arguments when called and run on native DuckDB and DuckLake.

## 1.31.0

- `DuckDB.EFCoreProvider.EF11` and `DuckDB.EFCoreProvider.EF11.NTS` are now stable releases. They build
  against stable EF Core 11.0.0, share the EF10 version number, and validate their API against the last EF11
  packages published as previews (`1.30.0-preview.1` and `1.1.0-preview.2`).
- Fixed byte-array constants rendering as `X'...'` literals, which DuckDB 1.5.6 reads as `VARCHAR`, so equality
  against a `BLOB` column failed. Constants now render as `'\x..'::BLOB`.
- `List<byte[]>` (`BLOB[]`) columns can now be read. DuckDB.NET cannot materialize `BLOB` list elements as
  `byte[]`, so the provider reads them as streams and copies them.
- New translations: numeric `Parse(string)` methods become a `CAST` (`decimal.Parse` uses the default
  `DECIMAL(18,3)`, like `Convert.ToDecimal`); `byteArray.Any()` on a `BLOB` becomes `octet_length(...) > 0`;
  `DateTimeOffset.UtcDateTime` and `LocalDateTime`; and `new DateTimeOffset(dateTime)` and
  `new DateTimeOffset(dateTime, offset)` with a constant offset. The one-argument constructor reads the value
  as UTC, as other EF Core providers do, rather than applying the machine's local offset. `LocalDateTime` uses
  the DuckDB session `TimeZone`. `DateTimeOffset.DateTime`, `Offset` and `ToOffset` stay untranslated, because
  `TIMESTAMPTZ` does not store the original offset.
- Compiled models (NativeAOT): the numeric, Boolean, character, GUID, `DateOnly`, timestamp and time type
  mappings now expose a `Default` instance for generated code, and design-time-only column and foreign key
  annotations are no longer emitted into runtime code. Models with `TIMESTAMP_NS`, `TIMESTAMP_MS`,
  `TIMESTAMP_S`, `TIMESTAMPTZ`, `TIME`, `TIMETZ` and `TimeSpan` columns can now be compiled, and keep their
  literal formats. `TIMESTAMPTZ` uses a new `DuckDBTimestampTzTypeMapping` subclass. STRUCT and complex JSON
  columns are covered by compiled-model tests.
- Fixed `TimeOnly` properties mapped to `TIMETZ` failing to read with an `InvalidCastException`. The value
  keeps its clock time and drops the offset.
- EF11: `EF.Functions.JsonPathExists` translates to `json_type(json, path) IS NOT NULL` for string columns and
  complex or owned JSON properties. A JSON `null` at the path counts as present; a `NULL` column gives `false`.
- EF11: the specification tests added in EF Core 11.0.0 now pass or are skipped with a recorded reason. The
  EF10 package line gets the same fixes.

## 1.30.0 / EF11 1.30.0-preview.1

- `EnableRetryOnFailure()` opts in to `DuckDBRetryingExecutionStrategy`, which replays a whole unit of work when
  DuckDB or a DuckLake catalog rejects it with a write-write conflict. Constraint violations, aborted
  transactions, and other errors are not retried. Overloads set the maximum retry count and delay. Explicit
  transactions must run inside the execution strategy, and `BulkInsert` and `Upsert` are not retried
  automatically.
- Fixed silent lost updates when two transactions update the same row through `SaveChanges`. DuckDB 1.5.6 does
  not report a write-write conflict for `UPDATE ... RETURNING` on a table with a primary key: both transactions
  committed and one write was lost, and a concurrency token could not catch it. Tracked updates on native DuckDB
  and Quack are now plain `UPDATE` statements, which fail with a retryable conflict: a `DbUpdateException`
  wrapping DuckDB's `Conflict on update` error, not a `DbUpdateConcurrencyException`. Rows affected come from the
  statement, and store-generated values are read back with a separate query in the same transaction.
- The alternate-target `UpsertAsync` overloads now read store-generated values back into the supplied entities.
  Generated columns left out of staging, such as a sequence-backed surrogate key, are read from the stored rows
  after each batch by matching on the conflict target, so inserted rows receive their new values and updated
  rows their existing ones. Entities whose conflict target contains `NULL` keep their supplied values. The
  primary-key `Upsert` overloads are unchanged. Applies to native DuckDB and Quack; DuckLake has no
  store-generated values.
- `DuckDB.EFCoreProvider.NTS` 1.1.0 and `DuckDB.EFCoreProvider.EF11.NTS` 1.1.0-preview.2 are unchanged.

## 1.29.0 / EF11 1.29.0-preview.1

- `BulkInsert` and `BulkInsertAsync` now fill database-generated keys on native DuckDB. A generated primary key,
  or any `UseAutoIncrement()` property, that still holds its default value is reserved from the column default
  (its sequence, or an expression such as `uuid()`) in chunks of 8,192 rows and written back to the entity
  before the row is appended, so dimension keys can feed the fact load that follows. Keys you set yourself are
  kept, and keys without a column default are written as supplied. DuckLake and Quack keep the previous
  behaviour of writing every key as supplied.
- The NuGet package descriptions now name each package line's EF Core and .NET targets and point to the
  other line. `DuckDB.EFCoreProvider.NTS` 1.1.0 and `DuckDB.EFCoreProvider.EF11.NTS` 1.1.0-preview.2 are
  unchanged.

## 1.28.0 / EF11 1.28.0-preview.1

- Add LINQ translation for `GROUP BY ROLLUP`, `CUBE` and `GROUPING SETS` through the `GroupByRollup`,
  `GroupByCube` and `GroupByGroupingSets` queryable operators, plus `EF.Functions.Grouping(...)` for DuckDB's
  `GROUPING`. Rolled-up value-type key members must be nullable, key members must be scalar, and querying a
  group's elements is rejected at query compilation rather than returning incomplete subtotal groups. Works on
  native DuckDB and DuckLake.
- Build the EF11 package family against stable EF Core 11.0.0 (`net11.0`) and allow 11.0.x servicing
  updates. CI and publishing use the .NET 11 SDK, and the EF11 tests use xUnit v3 4.0.3. The EF11 packages
  still ship as previews.
- Keep EF Core's key discovery for foreign-key property and skip-navigation changes, so many-to-many join
  entities configured with `UsingEntity` get their composite key from the join foreign keys on both EF lines.
- Fix `ExecuteUpdate` when the filter joins two or more tables through required navigations. Later inner
  joins are now rendered as cross joins with their predicates in `WHERE`, because DuckDB could not bind a
  `JOIN ... ON` that referenced the update target. Affects both EF lines.
- Infer relationship requiredness from foreign key nullability. A relationship whose foreign key is a
  non-nullable property, discovered by convention or set with `HasForeignKey`, is now required, so its
  navigations query through `INNER JOIN` instead of `LEFT JOIN`. Delete behaviour is unchanged and existing
  migration snapshots produce no new operations. Call `.IsRequired(false)` to keep a relationship optional.
  Affects both EF lines.
- `DuckDB.EFCoreProvider.EF11.NTS` 1.1.0-preview.2 rebuilds against EF Core 11.0.0, because 1.1.0-preview.1
  pinned EF Core 11.0.0-preview.7. `DuckDB.EFCoreProvider.NTS` 1.1.0 is unchanged.

## 1.27.0 / EF11 1.27.0-preview.1

- Upgrade `Skuirrels.DuckDB.NET.Data.Full` from 1.5.5.4 to 1.5.6, resolving the matching
  `Skuirrels.DuckDB.NET.Bindings.Full` 1.5.6 package and moving the bundled native DuckDB runtime from 1.5.5
  to 1.5.6. Provider APIs are unchanged.
- Replace the withdrawn official MinIO container images with pinned `pgsty/minio` and `pgsty/mc` community-fork
  images in the DuckLake and tiered-storage integration environments and the TieredStorage sample.
- `DuckDB.EFCoreProvider.NTS` 1.1.0 and `DuckDB.EFCoreProvider.EF11.NTS` 1.1.0-preview.1 are unchanged.

## 1.26.0 / EF11 1.26.0-preview.1

- Fix precompiled `FromSqlRaw` and interpolated `FromSql` queries by resolving argument arrays at runtime;
  ordinary queries retain SQL pregeneration. Repeated calls correctly bind changed values and SQL NULL.
- Build core, NTS, samples and functional tests from shared source for EF Core 10.0.10 (`net10.0`) and
  EF Core 11.0.0-preview.7.26381.103 (`net11.0`). EF11 support remains preview support.
- Adapt EF11 JSON mapping, table-valued expression, complex model-validation and index metadata contracts
  while retaining the EF10 implementation and public entry points.
- Preserve native array defaults and collection materialization under EF11, including read-only collections;
  provide binary JSON serialization, retain numeric casts for floating-point averages, and translate
  numeric character conversions using character values rather than parsing text digits.
- Load inline owned values while respecting explicit auto-include configuration. Reject unsupported partial owned-JSON
  writes before execution, preventing a scalar or SQL NULL from replacing the complete document.
- Preserve numeric character value-converter casts and avoid automatic owned-reference joins between separately mapped views.
- Publish separate package families from shared source: core/NTS `1.26.0` / `1.1.0` retain EF10;
  `DuckDB.EFCoreProvider.EF11` and `.EF11.NTS` use `1.26.0-preview.1` / `1.1.0-preview.1`.
  .NET 11 applications can keep EF10 without losing new provider functionality. Version 2 remains reserved for DuckDB 2.
- Run both targets in CI and use matching EF tools for migrations and compiled-model workflows.
  See [shared EF10/EF11 development](docs/EF10-EF11-SUPPORT.md) for commands and package selection details.

## 1.25.0

- Support registered ADO.NET provider factories for ordinary DuckDB connections and database-first scaffolding while
  preserving every existing public constructor. Factory-created connections are exercised end to end through EF
  queries, `SaveChanges`, `EnsureCreated`, and scaffolding.
- Create parameters through their owning commands. Native `DuckDBParameter` names retain DuckDB's `$` normalization,
  while substituted parameters preserve their own names and types; both paths retain provider type-mapping metadata.
  Temporal materialization now uses the provider-neutral `DbDataReader` contract.
- Keep DuckLake, encrypted databases, Quack hosting, Appender operations, and tiered-storage archive operations
  explicitly native. Unsupported substituted connections and native-only initializers fail before opening or partial
  configuration, and remote profiles reject unsupported deletion before attempting a connection.
- Release `DuckDB.EFCoreProvider.NTS` 1.0.8 with the same provider-neutral parameter configuration for geometry values.

## 1.24.0

- Support optional `STRUCT`-mapped complex roots and nullable nested complex properties. Queries and writes now
  preserve the distinction between a SQL `NULL` struct and a present struct whose members are all `NULL`, including
  inserts, partial updates, and bulk updates.
- Materialize whole `STRUCT` complex properties from the complete DuckDB value, including sparse Parquet schemas,
  mixed leaf types, and configured value converters. Scalar member projections continue to select only the requested
  field, while whole-complex projections avoid binder failures when a sparse source omits declared members.
- Translate whole-complex null comparisons to struct-level `IS NULL` and `IS NOT NULL` checks, preserve unchanged
  siblings during partial updates, and support whole-`STRUCT` materialization in single and split queries.

## 1.23.0

- Inline supported EF Core `ValueConverter` expressions into the shared compiled Appender writer used by
  `BulkInsert` and staged `Upsert`, eliminating per-row boxing allocations while retaining the safe fallback for
  field-only and unsupported provider shapes. Compiled reads honor EF's configured property-access member, including
  mapped backing fields.
- Add an explicit `DuckDBUpsertInputMode.DistinctConflictTargets` contract. Callers that guarantee conflict-target
  uniqueness across the complete input can bypass the staging window; deterministic last-input-wins behavior remains
  the default. The option-first overloads preserve source compatibility with existing batch-size calls.
- Replace the correlated logical-key cardinality check with an atomic set-based semi-join guard inside the same
  `MERGE`, retaining fail-before-mutation behavior for DuckLake and native logical-key merges.
- Avoid defensive array-parameter copies for DuckDB.NET-proven `T[]`, `List<T>`, `ReadOnlyCollection<T>`, and
  `ImmutableArray<T>` values. Other enumerable and custom `IReadOnlyList<T>` implementations retain the safe
  `List<T>` conversion.

Before and after were measured on the same Apple Silicon machine and process environment with BenchmarkDotNet
0.15.8, .NET 10.0.11, and native DuckDB. Lower is better; the distinct-input rows measure the final conflict
statement, and the logical-key rows use 10,000 incoming keys.

| Workload | Before | After | Winner |
|---|---:|---:|---|
| Three value-type converters | 144 B/row allocated | 0 B/row allocated | After; allocation eliminated |
| Distinct Upsert, 10,000 staged rows | Window: 3.160 ms; 880 B | Direct source: 2.266 ms; 1,552 B | After; 28.3% lower latency |
| Distinct Upsert, 50,000 staged rows | Window: 9.811 ms; 4,528 B | Direct source: 6.859 ms; 4,528 B | After; 30.1% lower latency |
| Logical-key guard, 100,000-row target | Correlated: 6.897 ms | Atomic semi-join: 4.027 ms | After; 41.6% lower latency |
| Logical-key guard, 500,000-row target | Correlated: 20.247 ms | Atomic semi-join: 3.302 ms | After; 83.7% lower latency |
| 500-element read-only-list parameter | Copy: 431.8 us; 42.54 KB | Direct: 402.9 us; 40.54 KB | After; 2.00 KB less allocation; latency unproven |

## 1.22.0

- Add `UseEncryptedDuckDB(path, keyProvider)` and `UseDuckDB(o => o.UseEncryptedDatabase(path, keyProvider))`:
  store a context's data in a DuckDB file encrypted with AES-256-GCM. DuckDB accepts an encryption key only as an
  `ATTACH` parameter, so the provider hosts the encrypted file on a shared in-memory database, attaches it with the
  application-supplied key, and selects it as the default catalog; entities, migrations, and the migrations history
  and lock tables are created inside the encrypted file. The key provider is invoked once per attachment, and the
  `ATTACH` statement runs outside EF Core's command pipeline, so keys reach neither the options nor EF logs,
  diagnostics, or interceptors. `EnsureCreated`, `EnsureDeleted` (which detaches before deleting the file and any
  leftover WAL), and existence checks are catalog-aware. Configuration covers the catalog alias, a read-only
  attachment, and DuckDB's `temp_file_encryption`, which the provider enables by default because a spilling query
  over an encrypted database otherwise writes row data to the temporary directory in the clear. See
  [docs/ENCRYPTION.md](docs/ENCRYPTION.md).
  Attachment is idempotent, so contexts that open concurrently share one attachment rather than racing, and the
  provider confirms the attached database is the configured file — resolving symbolic links in every path
  segment, including a symlinked database file — and that a joining context's key matches the attaching key
  (verified against an in-memory SHA-256 fingerprint, so a wrong or rotated-away key cannot inherit another
  context's access). `EnsureDeleted` detaches through the provider connection so a context holding an open
  connection re-attaches on the next use instead of silently writing to the in-memory host, and tiered-storage
  operations attach the encrypted catalog even when the application opened the raw connection itself. A
  connection string applied after `UseEncryptedDatabase` must keep the shared in-memory host; a plain
  `:memory:` source is rejected because it would give each connection its own instance and an independent
  writable attachment of the same file. `CreateReadOnlyConnection()` is refused for an
  encrypted database because its access mode belongs to the attachment that every context on the host instance
  shares; configure a read-only context with `ReadOnly()` instead.
- Add `DuckDBEventId.EncryptedDatabaseAttachmentStarting`, `…Completed`, and `…Failed` for attachment diagnostics.
- Scope the migrations-history existence probe to the current catalog. `duckdb_tables()` spans every attached
  database, so a host instance holding another context's history table under the same name could otherwise be
  mistaken for this context's own.
- Resolve symbolic links when comparing an attached database's path with the configured one, so a catalog reached
  through a linked directory (macOS temporary directories under `/var`) is recognized as already attached instead
  of reported as a different database.

## 1.21.0

- Add an opt-in `DuckDBUpsertMatchMode.LogicalKeyMerge` for the conflict-target `UpsertAsync` overload. It merges
  on the selected properties as a logical key through a set-based `MERGE INTO` without requiring — or maintaining —
  a physical unique constraint, avoiding the ART-index write cost and memory footprint that grow with target table
  size under sustained ingest. A staged batch fails before mutation when one staged key matches multiple existing
  rows; targets backed by a physical unique constraint skip that per-batch validation. The pre-mutation cardinality
  error message is now engine-neutral because it applies beyond DuckLake.
- Add `UseDuckDB(o => o.CheckpointThreshold("1GB"))`: configures DuckDB's `checkpoint_threshold` when a connection
  opens. DuckDB's default 16 MB WAL threshold makes automatic checkpoints — which re-serialize in-memory ART
  indexes — dominate sustained indexed ingest; raising it and issuing explicit `CHECKPOINT` statements at ingest
  boundaries removes that growth term. In a controlled 3M-row random-GUID reproduction, per-batch growth fell from
  +178% to +32% with a raised threshold, and an index-free `LogicalKeyMerge` lane measured ~5x faster still.

## 1.20.1

- Resolve duplicate conflict-target values within one `Upsert` input to the last occurrence in input order. The
  v1.19.1 width-aware chunks silently applied the first staged duplicate, whereas v1.19.0's 500-row chunks applied
  the last occurrence whenever duplicates crossed a chunk boundary. Staged chunks now deduplicate per conflict key
  before the conflict statement runs, so the outcome is deterministic for any duplicate spacing and matches what
  sequential per-row upserts would produce. Key-only `DO NOTHING` shapes still keep the first inserted row per key.
- The staged deduplication window adds no measurable latency: the deterministic one-million-row mixed
  update/insert benchmark measured 600.5 ± 13.8 ms and 565.08 KB allocated versus 627.7 ± 10.1 ms and 503.08 KB
  for v1.20.0 on the same machine — overlapping confidence intervals, with ~62 KB more allocation per
  one-million-row operation from the larger per-batch SQL text.

## 1.20.0

- Add the explicitly opt-in experimental `UseQuack(...)` profile. It supports remote LINQ, tracked `SaveChanges`,
  generated values, explicit transactions, command-plan replay, typed `BulkInsert`, server-side `Upsert`, and
  provider-managed server lifecycle and diagnostics without changing native DuckDB or DuckLake contexts.
- Support remote schema provisioning through `EnsureCreated`; database deletion and EF migrations remain
  server-owned. Physical foreign-key catalog import requires duckdb-quack PR #248 (`f5c04bb`) or a later build until
  that upstream fix is released.
- Preserve v1.19.1's width-aware Upsert batching and reusable DuckDB.NET Appender row while separating immutable
  metadata planning from capability-aware SQL rendering for native DuckDB, DuckLake, and Quack.
- Reject a DuckLake upsert batch before mutation when one staged conflict key matches multiple existing rows,
  preserving the cardinality error inside explicit transactions.

## 1.19.1

- Improve alternate-key Upsert throughput with width-aware batches bounded by the existing 100,000-cell staging
  limit, while preserving explicit smaller batch sizes and generated-key behavior. In the deterministic one-million-row
  mixed update/insert benchmark, v1.19.1 completed in 636.266 ms versus 11.221 s for v1.19.0: 17.64x faster with
  94.33% lower latency.
- Reuse DuckDB.NET's managed Appender row during staging. The same benchmark allocated 463.83 KB versus 65.87 MB
  for v1.19.0, a 99.31% reduction, with no observed Gen0 collections.

## 1.19.0

- Add an `UpsertAsync` overload with a typed primary-key, alternate-key, or unique-index conflict selector. For
  alternate targets, sequence/default-backed `ValueGenerated.OnAdd` columns are omitted so DuckDB generates
  inserted values while conflict updates preserve existing primary keys.

## 1.18.0

- Add `HasStructForeignKey` relationship mapping so scalar leaves inside STRUCT-mapped complex properties can
  drive navigation joins without a duplicate scalar foreign-key column. This covers typed and untyped collection
  relationships, one-to-one relationships, required and optional navigations, nullable leaves, and Parquet-backed
  joins, with early validation for unsupported relationship shapes.
- Reduce `SaveChanges` planning allocations by reusing immutable insert shapes and dual-role update plans, avoiding
  scalar-path candidate arrays and detached per-cell snapshots, and bounding wide batches with a 10,000-cell guard.
  The benchmark measured insert allocation at 7,771.36 KB versus the 12,040.59 KB baseline and update
  allocation at 4,976.05 KB versus 7,390.00 KB.
- Reuse one temporary staging table per Upsert operation, share a compiled typed Appender writer with BulkInsert,
  increase the default batch size from 100 to 500, and cap staged work at 100,000 cells. The default Upsert benchmark
  measured 9.461 ms / 134.73 KB versus the 23.037 ms / 312.79 KB baseline.
- Coalesce configured connection settings and spatial extension setup into one command per initialization path.
- Replace the tiered-view crash/late-row guard's second Parquet scan with a persisted active-generation root-key
  index. The scoped tier benchmark opened 2 files versus 194 at baseline.
- Add focused diagnostics, width-aware, staging-cleanup, connection, and exact Parquet-scan regression coverage. No
  existing public API is removed or changed.

## 1.17.3

- Add context-wide opt-in case-insensitive translation for string and character `StartsWith`, `Contains`, and
  `EndsWith` searches. Existing case-sensitive behavior and exact equality remain unchanged by default.
- Translate opted-in searches through null-safe `ilike_escape` expressions with explicit `VARCHAR` mappings and
  literal escaping for `$`, `%`, and `_`, including native DuckDB and DuckLake execution coverage.

## 1.17.2

- Fix tracked updates for dual-role rows whose stable key is referenced by dependants and which also carry an
  outbound foreign key. Unchanged outbound-FK writes are classified using provider values and omitted when another
  write remains, avoiding DuckDB's referenced-row constraint without hiding genuine physical changes.
- Preserve disconnected sole-FK updates with an atomic `IS DISTINCT FROM` update and keyed concurrency probe.
  Genuine outbound-FK reassignments succeed when no inbound dependant exists and otherwise produce an actionable
  `DbUpdateException`; DuckLake retains its logical-relationship behavior because it does not create physical FKs.

## 1.17.1

- Upgrade `Skuirrels.DuckDB.NET.Data.Full` from 1.5.5.3 to 1.5.5.4,
  resolving the matching `Skuirrels.DuckDB.NET.Bindings.Full` 1.5.5.4
  package. Controlled same-machine A/B runs of all 49 provider benchmark
  cases, plus higher-confidence and counterbalanced reruns, found no
  reproducible performance or material allocation regressions. Provider APIs
  and the bundled native DuckDB 1.5.5 runtime are unchanged.
- Skuirrels 1.5.5.4 adds cached index-based writers for compatible `IList<T>`
  and `IReadOnlyList<T>` values written to DuckDB collection columns. In the
  upstream `ReadOnlyCollection<T>`-to-`LIST` benchmark, this improved throughput
  by approximately 4.1%, reduced managed allocation from 31,343.4 KB to 91.8 KB
  (approximately 99.7%), and eliminated the observed Gen0 collections. Existing
  optimized array and exact `List<T>` paths were preserved; their control
  benchmarks found no meaningful winner.

## 1.17.0

- Extend non-executing command extraction to terminal `LongCount`, `Min`, `Max`, `Sum`, and `Average` operations.
  Numeric aggregates accept projected `int`, `long`, `float`, `double`, `decimal`, and nullable equivalents; invalid
  projections fail before EF query compilation. Replayed plans intentionally expose database values without EF's
  client-side empty-sequence result shaping.

## 1.16.0

- Add non-executing command extraction for single-command LINQ queries and terminal `Count`/`Any` operations,
  including provider parameter metadata and values. Split queries fail explicitly instead of returning a partial
  command contract.
- Add named dynamic-command execution that preserves SQL text exactly and copies caller-owned ADO.NET parameters,
  plus replay of extracted command plans through the dynamic-result API.
- Add structured store-type mapping inspection for scalar, `STRUCT` complex-property, raw-reader-only, and
  unsupported contracts.
- Correct canonical integer store-type and alias mappings, including signed `INT8`/`INT64`/`LONG`, unsigned
  integer aliases, and faceted store-type lookup such as `DECIMAL(12,2)`.
- Keep exact type-mapping capture scoped to command-plan extraction. Controlled before/after benchmarks show
  normal parameter creation and `SaveChanges` retain baseline allocations, while static identifier metadata
  removes the previous first-use scratch database query.

## 1.15.2

- Upgrade `Skuirrels.DuckDB.NET.Data.Full` from 1.5.5.2 to 1.5.5.3,
  resolving the matching `Skuirrels.DuckDB.NET.Bindings.Full` 1.5.5.3
  package. Controlled before-and-after runs of all 33 provider benchmark cases
  found no material performance or allocation regressions.
- Improve collection read performance through Skuirrels 1.5.5.3's cached typed
  `List<T>` materializers. Additional element types and nested/fixed-array
  shapes avoid the previous per-element boxing path. The provider's scalar and
  BLOB read benchmarks remained stable in a higher-confidence follow-up run.
  Provider APIs are unchanged.

## 1.15.1

- Fix `SaveChanges` updates to a table referenced by a foreign key. DuckDB
  1.5.5 rejects `UPDATE ... RETURNING` for such tables while dependent rows
  exist, even when the update does not modify the referenced key. The provider
  now executes the update without `RETURNING`, validates the affected-row count,
  and reads store-generated values back by key in the same transaction.
  Eligible opt-in multi-row updates remain on the existing
  `UPDATE ... FROM (VALUES ...)` fast path, which does not use `RETURNING`.

## 1.15.0

- Add opt-in mapping of EF Core complex properties to native DuckDB `STRUCT`
  columns through `[UseStructMapping]`, `UseStructMapping()`,
  `HasStructField(...)`, and `HasStructFieldName(...)`.
- Support `STRUCT` schema creation, migrations, `SaveChanges` inserts and
  partial updates, and LINQ projection, filtering, ordering, joins, and
  subqueries, including nested structures and explicit physical field names.
- Add design-time migration and compiled-model support, plus native DuckDB,
  DuckLake, Parquet, raw SQL, and model-validation coverage.
- Reject unsupported `STRUCT` operations explicitly: appender-backed bulk
  insert/upsert, tiered-storage archiving, mapped database views, and Parquet
  partitioning by a `STRUCT`-mapped complex property.

## 1.14.2

- Update `Skuirrels.DuckDB.NET.Data.Full` from 1.5.5 to 1.5.5.2, moving the
  bundled native DuckDB runtime from 1.5.4 to 1.5.5. Provider APIs are
  unchanged.
- Preserve the 1.14.1 benchmark results below as historical measurements of
  Skuirrels 1.5.5 with native DuckDB 1.5.4; they do not characterize the
  updated 1.5.5.2 package.

## 1.14.1

- Replace the official DuckDB.NET 1.5.3 runtime dependency with the stable
  `Skuirrels.DuckDB.NET.Data.Full` 1.5.5 performance fork. The fork retains the DuckDB.NET assemblies and
  namespaces and must not be installed alongside the official packages.
- Compile each bulk-insert entity/table mapping into one cached row callback
  and use Skuirrels' allocation-free reusable appender path. The warmed
  provider and direct reusable appender now benchmark in the same performance
  range with no measured per-row managed allocation.
- Add the reproducible cross-driver benchmark suite, including the new
  one-million-row `ListAppenderBenchmark`.

### Cross-driver benchmark

Apple M4 Pro, one verified DuckDB thread, identical three-`BIGINT` workloads,
five 500 ms warmups and ten 500 ms measurements. Lower is better; values show
the mean and 99.9% confidence-interval half-width.

| Scenario | Java JDBC 1.5.4 | Go 1.5.4 | Optimized provider / Skuirrels 1.5.5 | Stock DuckDB.NET 1.5.3 | Winner |
|---|---:|---:|---:|---:|---|
| Prepared command execution | 13.658 ± 0.156 µs | 17.815 ± 0.288 µs | **9.261 ± 0.136 µs*** | 45.388 ± 1.349 µs | **Skuirrels 1.5.5** |
| Prepared bulk insert, per row | 26.981 ± 0.142 µs | 29.238 ± 0.218 µs | **19.374 ± 0.144 µs*** | 53.776 ± 0.492 µs | **Skuirrels 1.5.5** |
| Public `BulkInsert` / idiomatic appender, per row | 171.99 ± 6.49 ns | 177.90 ± 2.56 ns | **79.14 ± 1.10 ns** | 247.80 ± 2.90 ns | **Optimized EFCoreProvider** |

`*` Prepared-command rows exercise the provider's Skuirrels 1.5.5 dependency
directly. The public bulk row exercises `DbContext.BulkInsert`.

![DuckDB 1.14.1 cross-driver benchmark](docs/images/duckdb-cross-driver-benchmark-chart.svg)

Full methodology and all nine scenarios:
[`docs/DUCKDB-CROSS-DRIVER-BENCHMARK.md`](docs/DUCKDB-CROSS-DRIVER-BENCHMARK.md).

## 1.14.0

- Add `Threads(...)` for configuring DuckDB's global parallel-query thread count when connections open, with the
  same provider-owned connection propagation as other DuckDB settings.
- Add `AlsoAttachNamedSecret(...)` for additional DuckLake catalogs whose metadata and storage configuration remain
  in caller-created `TYPE ducklake` secrets.
- Add transaction-scoped DuckLake snapshot metadata through `SetCommitMessageAsync(...)`, requiring an explicit
  writable transaction and caller-supplied author, message, and optional extra information.
- Improve packaged README and IntelliSense guidance for DuckLake read scaling and named-secret construction, and
  direct known DML that requires an affected-row count to `ExecuteSqlRawAsync` while DuckDB.NET readers report `-1`.
- Release `DuckDB.EFCoreProvider.NTS` 1.0.7 with refreshed NuGet discovery tags; it has no runtime or public API
  changes and tracks the core 1.14.0 package.

## 1.13.0

- Add `SqlQueryDynamicRawAsync(...)` and `SqlQueryDynamicAsync(...)` for streaming SQL whose result shape is
  unknown until execution. Results expose runtime DuckDB/CLR column metadata, preserve nested values, normalize
  database nulls, and clone reader-backed streams so every yielded row remains stable after the reader advances.
- Add typed DuckLake snapshot, expiry, cleanup, orphan-file deletion, inline-data flush, adjacent-file merge, and
  deleted-row rewrite operations. Destructive lifecycle functions default to DuckLake dry-run mode.
- Add table-scoped and catalog-wide historical LINQ through snapshot identifiers and timestamps. Catalog-wide
  profiles are read-only and keep multi-table queries on one coherent historical attachment.
- Add verified local DuckLake attachments through `AlsoAttach(...)`. Existing aliases are reused only when their
  metadata source and access mode match the configured profile.
- Add local-metadata DuckLake database-first scaffolding with exact catalog filtering, schema/table filters, and
  keyless entity generation. Remote and named-secret metadata remain on caller-initialized connections so
  credentials do not enter command-line arguments.
- Document the separate EF entity-property and raw DuckDB.NET reader type-mapping contracts.

- Add stable `DuckDBEventId` lifecycle events and structured `DuckDBOperationEventData` payloads through EF Core's
  existing `ILogger`, `LogTo`, and `DiagnosticSource` pipeline. Raw bulk insert, upsert, Parquet export, tiered
  maintenance, extension loading, and DuckLake attachment now expose bounded start/completion/failure diagnostics
  without introducing a provider-specific consumer logger interface or per-command overhead.
- Preserve decimal result typing for division, including correlated `CASE` projections, so DuckDB results retain
  their CLR decimal materialization shape without prematurely rounding narrow decimal operands.
- Translate fractional `DateTime` and `DateTimeOffset` day additions with interval multiplication, and keep
  `DateOnly` additions typed as `DATE`, avoiding calls to DuckDB's integer-only `to_days` function with `DOUBLE`
  values.

## 1.12.0

- Fail cleanup planning closed whenever archive generations exist without authoritative active-generation control
  evidence; catalogued generations are now `Unknown` rather than implicitly non-active after control-row loss.
- Add exportable recovery checkpoints plus read-only plan and atomic apply APIs. Recovery re-derives Provider paths,
  validates binding, contract, watermark, row counts, and exact file evidence, then rebuilds the selected active
  control/catalogue/view state without changing remote objects or requiring application path interpretation.

## 1.11.1

- Persist a provider-owned marker before copying a remote replacement generation. Generation inventory can now
  recover failed retention, reconciliation, compaction, restoration, and contract-rewrite candidates after restart
  without callers reproducing the provider's revision layout. A compatible marker plus intact provider control
  evidence is classified as an unpublished candidate; missing or incompatible evidence is conservatively `Unknown`
  and cannot enter a cleanup plan.
- Fingerprint the provider-enumerated exact Parquet catalogue in cleanup plans and add explicit revalidation so a
  reviewed plan fails if its active generation, binding, classification, path, or file catalogue changes. Cleanup
  remains read-only and never deletes remote objects automatically.
- Complete the disposable MinIO retention matrix across candidate registration, copy, verification, exact-catalogue
  validation, publication, cancellation, restart, exact retry, and deliberate abandonment. Expand the neutral scale
  fixture across configurable graph depth, file fan-out, retained technical scopes, and a shared-descendant preset.
- Add a bounded read-only detached-descendant diagnostic. It identifies a hot descendant whose configured parent
  chain exists only in the active cold generation and whose stable key is not already cold; it does not quarantine,
  reconcile, approve, or assign business meaning to the row.

## 1.11.0

- Add provider-neutral immutable cold-tier retention. `PlanArchiveRetentionAsync<TRoot>` fingerprints the active
  generation, exact provider/physical file catalogue, aggregate and partition contracts, aligned lifecycle boundary,
  exact retained partition scopes, and per-node counts. `PublishArchiveRetentionAsync<TRoot>` copies and verifies the
  retained root/descendant graph, then atomically publishes a new generation while leaving the input generation
  available for rollback and separately authorised cleanup. Publication is stale-plan safe, caller-transaction
  rejecting, deterministic on retry, and covered before/after copy, verify, publication, and restart.
- Add bounded first publication with `BootstrapArchiveTierAsync<TRoot>(fromInclusive, cutoffExclusive)`. The lower
  bound must align with the configured month/day granularity and is accepted only for the first archive or its exact
  idempotent retry; older rows remain in the hot table and therefore remain visible.
- Add local, shared-descendant, day/month, complete/no-op/partial-scope, failure-injection, exact-catalogue, and MinIO
  acceptance coverage. The catalogue-scale BenchmarkDotNet fixture supports local and remote S3-compatible archives;
  its disposable MinIO lane records generated exact-catalogue SQL, query/restart measurements, memory, and concrete
  LIST/HEAD/GET request counts. The provider assigns no meaning to retention boundaries or exact partition values and
  never automatically deletes an obsolete remote generation.

## 1.10.2

- Replace application-specific tiered-storage entities, identifiers, lifecycle fields, release evidence, and the
  partition diagram with provider-neutral record examples across the README, guide, sample, validation text, and
  tests. No public API changes.

## 1.10.1

- Fix tiered partition pruning for ordered and limited queries. The pruning visitor now collects provider-derived
  predicates while traversing a stable select shape and applies them once through an immutable select update, so
  `ApplyPredicate(...)` can no longer mutate the table collection being enumerated. Owner/lifecycle pruning,
  `OrderBy`/`ThenBy`, `Skip`/`Take`, keyset continuation, parameterisation, and root/descendant binding resolution
  remain server-side and compose without duplicate predicates.
- Add `TieredViewQueryCompositionTests`, a generic data-driven conformance suite shared by separate-context
  `ToTieredView(...)` and backward-compatible `WithReadModel<TReadModel>()` readers. It covers ordered paging,
  equal-timestamp keysets, projections, terminal operators, grouping, subqueries, explicit scalar joins, root and
  nested/shared descendants, month/day and nullable `DateOnly` partitions, hot/cold/no-match ranges, cancellation,
  multiple contexts/model-cache keys, lifecycle transitions, generated SQL, and DuckDB `EXPLAIN` file counts.
- Add an always-on local tiered query/lifecycle CI gate and opt-in disposable-prefix failure/retry/schema-evolution
  matrices for real GCS and Azure Blob alongside real AWS. MinIO continues to exercise S3 and GCS-scheme
  interoperability without credentials. Add a concise
  [tiered-storage compatibility and release-acceptance report](docs/TIERED-STORAGE-COMPATIBILITY.md).
- Prevent the raw full-project test run from failing nondeterministically after more than twenty internal EF service
  providers by ignoring that infrastructure warning only in focused test contexts which deliberately build many
  provider/model variants. Production warning behaviour and shared externally supplied test providers are unchanged.
- The `1.10.1-rc.1` package passed the complete tiered-storage compatibility matrix with no additional provider
  defects. This stable release contains the accepted provider changes.

## 1.10.0

- Add `.WithTieredView()` to tiered roots and descendants. It requests the same provider-managed hot/Parquet union
  view as `.WithReadModel<T>()` without registering another CLR type in the owner EF model. The default physical
  name remains `{table}_tiered`; an unqualified custom name may be supplied. Shared descendants retain one combined
  entity-wide view across all root bindings, and existing read-model registrations remain compatible.
- Cover hot-only creation, local and object-store archive publication, nested and shared descendants, stable-key
  reconciliation, compaction, restoration, contract rewrite, purge refresh, full source-column projection, and a
  separate keyless context that maps the application's existing CLR types to the generated views.
- Add `ToTieredView(...)` for that separate read-only context. It records the owner's physical partition plan and
  feeds the existing query postprocessor so provider-derived Hive-bucket predicates and Parquet pruning are
  equivalent in both contexts. Generated root views carry a provider-owned partition-contract marker; read-only
  pruning references the expected marker so independently deployed contexts fail explicitly on column, ordering,
  transform, alias, or store-type drift instead of silently filtering valid history. Local and MinIO acceptance
  coverage exercises the separate context and local `EXPLAIN ANALYZE` proves equivalent file pruning.

## 1.9.0

- Add explicit Hive partition names to tiered-storage partition declarations. Exact-value shorthand supports
  `.PartitionBy(root => root.GroupId, "root_group_id")`, while the ordered builder accepts a name on `By`,
  `ByYear`, `ByMonth`, and `ByDay`. Aliases flow through archive/reconciliation SQL, inherited child layouts,
  persisted contracts, model collision validation, typed views, and metadata-driven query pruning.

## 1.8.0

- Support one physical child entity/table beneath multiple independently archived roots through deterministic
  root-scoped bindings and one combined hot+cold child view. Archive and maintenance operations remain scoped to
  the selected root; ambiguous rows reachable through more than one root fail before external writes or hot
  deletion, with bounded binding evidence.

## 1.7.0

- Add technically bounded reconciliation by configured root match keys or declared partition values, together with
  caller-supplied root/child tombstones. The provider validates the supplied identities and never infers deletion
  from an absent collection.
- Add idempotent cold-to-hot restoration of selected roots and declared children, bounded/streaming conflict-key
  diagnostics, and immutable full-generation Parquet compaction.
- Add archive-contract inspection, fingerprinted rewrite planning, explicit column source/constant mappings, and
  verified immutable contract migration without opening incompatible files silently.
- Support composite child foreign keys plus `DateOnly` and nullable `DateOnly` lifecycle selectors.
- Add strongly typed Parquet writer controls, bounded manifest evidence, persisted generation/node/file catalogues,
  read-only generation inventory and cleanup planning, catalogue-backed remote file discovery, and non-secret
  storage capability preflight.
- Add explicit extension provisioning modes: install-and-load, load-only/preinstalled, and caller-managed.

## 1.6.0

- Support nullable tier lifecycle properties, including lifecycle partition transforms. `NULL` roots and their
  aggregate children remain hot and visible until the lifecycle value is populated and reaches an archive window.
- Add configurable stable hot/cold match keys with `MatchBy(...)` on roots and included children, including
  composite keys and explicit externally-enforced uniqueness. The persisted archive contract prevents a key or
  partition-layout change from being mixed with existing Parquet.
- Detect changed stable keys and reopened archived roots before normal archival. Approved late rows and corrections
  can be published with `ReconcileArchiveTierAsync`, which builds and verifies a new immutable Parquet generation,
  atomically switches the active views, and performs crash-safe hot cleanup.
- Return detailed `TierArchiveResult` evidence for archives and reconciliations, including per-table
  selected/copied/deleted counts, window and watermark transitions, revision, archive paths/files, no-op state,
  and safe partial failure results.
- Add injected failure/retry coverage plus a reusable MinIO and disposable real-AWS S3 matrix for archive,
  restart/read, publication failure, partial child cleanup, reconciliation, and additive schema evolution.

## 1.5.0

- Add a first-class DuckLake backend profile in the main package. `UseDuckLake(...)` configures a local metadata
  catalog or named DuckDB secret, loads the extension, runs connection/secret initialization before a safely
  quoted `ATTACH`, and selects the catalog before EF uses provider-owned or caller-owned connections, including
  already-open connections. Read-only attachment, controlled
  catalog creation, automatic metadata migration, data-path override, and custom catalog names are supported.
- Support DuckLake LINQ queries, transactions, initial `EnsureCreated`, tracked insert/update/delete, appender
  `BulkInsert`, and `MERGE INTO`-based `Upsert`. Because DuckLake rejects `RETURNING`, tracked writes execute one
  non-returning command at a time and retain optimistic concurrency checks through DuckDB.NET affected-row counts.
- Enforce the DuckLake capability boundary at startup and schema generation: client-assigned or client-generated
  keys are required;
  sequences, generated columns, SQL default expressions, tiered storage, and SaveChanges batching fail clearly;
  unsupported physical PK/FK/unique/check/index definitions are omitted from initial DDL while remaining logical
  EF metadata. EF migrations and `EnsureDeleted` are explicitly disabled rather than using unsafe native-DuckDB
  assumptions. Add real DuckLake functional coverage, including an official pre-1.0 catalog migration fixture and
  an isolated PostgreSQL/MinIO named-secret integration lane exercised on Linux CI, plus a production guide and a
  runnable sample.

## 1.4.0

- Add application-defined, root-owned partition plans to tiered Parquet archives. The ordered builder supports
  exact values plus year/month/day date transforms, for example
  `.PartitionBy(p => p.By(root => root.GroupId).ByMonth(root => root.EffectiveAt))`; every aggregate child
  inherits the root values and exact directory order. The exact-value shorthand remains available and appends an
  implicit lifecycle bucket for safe incremental writes. Query translation derives hidden bucket predicates from
  model metadata so normal property filters drive Hive pruning. Model validation enforces root ownership, mapped
  scalar/date types, collision-free physical names, and a safe lifecycle bucket. A versioned signature persists
  the complete ordered transform/name/type layout before copying, preventing incompatible or orphaned layouts
  from being mixed silently.
- Add a runnable Google Cloud Storage tiered-storage mode using DuckDB's `TYPE gcs` secret and `gcs://` paths.
  The Docker sample provisions a separate MinIO interoperability bucket, integration coverage verifies archive
  writes, reads, and idempotent re-runs, and production guidance documents GCS HMAC credentials and lifecycle
  retention. No public API changes.

## 1.3.0

- Fix nullable values in `ExecuteSqlInterpolated` by applying DuckDB parameter-name normalization centrally to untyped raw-SQL nulls.
- Emit and enforce foreign keys declared during table creation, normalize DuckDB-unsupported cascade actions to `NO ACTION` with a migration warning, and fail clearly for unsupported in-place constraint changes. Add opt-in migration table rebuilds for primary, foreign-key, unique, and check-constraint changes.
- Document and classify DuckDB's native restriction on updating or deleting referenced rows, including non-key updates, so the enforced-FK behavior is explicit in production guidance and test coverage.
- Make tiered aggregate cleanup compatible with enforced foreign keys by deleting leaf-to-root in crash-safe autocommit statements; multi-table archives now reject an existing caller transaction before copying.
- Add typed `ExportToParquet` / `ExportToParquetAsync` APIs for translated, parameterized `IQueryable<T>` queries, including typed partition columns, overwrite policy, compression, and cancellation.
- Add provider-owned extension loading and connection initialization for `httpfs`, Azure, and secret setup.
- Translate `SplitPart`, sample standard deviation, `ArgMax`, and `ArgMin` through `EF.Functions`.

## 1.2.4

- **Blob reads allocate roughly half as much.** Materializing a `byte[]` column no longer double-buffers the driver's stream through a growing `MemoryStream` plus `ToArray()`; DuckDB.NET's blob stream is seekable with a known length, so the provider reads once into an exact-size array. On 2,000 rows × 4 KB blobs, allocations fell from 16.49 MB to 8.51 MB (~2.1× payload → ~1.1×) and Gen0 collections halved. Also adds test coverage for eager-loading (`Include`) across two parquet-backed sets. No public API changes.

## 1.2.3

- **Further allocation cleanup in provider hot paths.** SaveChanges batching no longer allocates throwaway LINQ iterators when deciding whether consecutive insert/update/delete commands can merge into one statement; on a 4,000-row batched insert this cut allocations by ~12% (19.74 MB → 17.42 MB). Query SQL generation drops a small per-table allocation in the file-source lookup, and remote-archive path detection now uses a source-generated regex. No public API changes.

## 1.2.2

- **Performance and allocation cleanup.** Provider-owned write hot paths allocate less during batched writes. `BulkInsert` now uses typed appender delegates for common CLR property types, SaveChanges batching reuses column-modification views more aggressively, and `Upsert` now stages each batch through DuckDB's appender into a temporary table before a set-based `INSERT ... ON CONFLICT` merge. In the local 1,000-row allocation benchmark, `UpsertBatch` improved from 45.706 ms / 2203.38 KB to 24.455 ms / 1046.66 KB. No public API changes.

## 1.2.1

- **Tiered storage hardening.** Cold views now require both an archive watermark and at least one archive file, so missing or empty archives no longer hide hot rows. Archive cleanup is key-aware and only deletes hot rows when the same primary key is present in cold storage, preserving late/backdated rows inserted before an existing watermark. Generated tiered SQL now consistently honours schema-qualified hot tables for views, archive copy/delete, and child joins. Local purge now skips malformed partition directories instead of failing the purge. No public API changes.

## 1.2.0

- **Tiered storage — cold archive on object storage.** Point `archivePath` at an `s3://` URL (also `gcs://`/`gs://`, `r2://`, `azure://`) and DuckDB reads and writes the cold Parquet there directly via its `httpfs` extension, while hot data stays in the local `.duckdb` file and the union views span both. Load `httpfs` and configure credentials with an EF Core `DbConnectionInterceptor`; the provider now opens its own connections through EF Core, so that interceptor runs for the archive operations too. Partitioned writes, incremental month-by-month appends, idempotent re-runs after a crash, and the no-dup/no-gap invariant all behave identically on object storage (verified against MinIO), and range-scoped reads still prune partitions and row-groups so only the needed byte ranges are fetched. Retention on object storage is delegated to the bucket: `PurgeArchiveOlderThan` throws `NotSupportedException` for a remote archive (object stores can't delete files through DuckDB) — enforce it with a lifecycle rule on the hive-partitioned prefix instead. No public API changes. See [docs/TIERED-STORAGE.md](docs/TIERED-STORAGE.md#6-cold-storage-on-s3-and-other-object-stores).

## 1.1.0

- Add **tiered storage**: keep recent ("hot") rows in the writable DuckDB file and offload older ("cold") rows to hive-partitioned Parquet, then report across the whole history with LINQ. Tiering works over a **relational aggregate** — a root and its declared children move together, governed by the root's date. The **hot side stays ordinary EF Core** (regular entities, relationships, `SaveChanges`, `Include`); the **cold/reporting side** uses a keyless read-model type per table mapped to a generated union view. Configure with `modelBuilder.ToTieredStore<TRoot>(r => r.Date, archivePath, granularity).WithReadModel<TRootReport>().Including<TChild>(r => r.Children, c => c.WithReadModel<TChildReport>())`. Create the control table and views with `EnsureCreated()` (automatic) or `context.Database.EnsureTieredStoresCreated()` (migrations). Offload with `context.Database.ArchiveTierAsync<TRoot>(cutoff)` (also synchronous `ArchiveTier<TRoot>`) and enforce retention with `PurgeArchiveOlderThan<TRoot>(olderThan)`. The offload is idempotent and crash-safe: each table's `COPY` overwrites only the partitions it writes; the views filter the hot side to `>= watermark` (roots) or "root is hot" (children), so reads never double-count or drop a row even before the leaf→root delete runs; a re-run self-heals leftover hot rows. The union views tolerate schema evolution (a column added after archiving reads back as `NULL`); the child hot/cold guard can be relaxed for deep aggregates with `.WithoutHotChildFilter()`. Reserved partition column names (`year`/`month`/`day`), a child without a single-column foreign key to its declared parent, a read-model column missing on its source, and overlapping aggregate archive paths are all rejected at model validation. See [docs/TIERED-STORAGE.md](docs/TIERED-STORAGE.md) and the runnable [`samples/TieredStorage`](samples/TieredStorage). No changes to existing APIs.

## 1.0.22

- Build & packaging: ship [SourceLink](https://github.com/dotnet/sourcelink) metadata, deterministic CI builds, and a `.snupkg` symbol package so consumers get source-mapped stack traces and step-into debugging; the publish workflow now pushes the symbol package alongside the main package. Enable NuGet package validation against the previous release to guard the public API. Documentation: correct the spatial docs and shipped IntelliSense — geometry is stored in DuckDB's native `GEOMETRY` column type (WKT is only the driver wire format), not WKT-in-`VARCHAR`. No code or public API changes. (`DuckDB.EFCoreProvider.NTS` updated to 1.0.6.)

## DuckDB.EFCoreProvider.NTS 1.0.6

- Build & packaging: ship SourceLink metadata, deterministic CI builds, and a `.snupkg` symbol package; enable NuGet package validation against the previous release. Documentation: correct the geometry storage description in the shipped IntelliSense — geometry is stored in DuckDB's native `GEOMETRY` column type (WKT is only the driver wire format), not WKT-in-`VARCHAR`. No behavioural or public API changes. Tracks core `DuckDB.EFCoreProvider` 1.0.22.

## DuckDB.EFCoreProvider.NTS 1.0.5

- Fill in the shipped IntelliSense XML docs: add summary/param/returns tags to the public entry points (`UseNetTopologySuite`, `AddEntityFrameworkDuckDBNetTopologySuite`) and the standard internal-API disclaimer to internal translator/plugin classes, matching the core package's earlier documentation pass. No behavioural or public API changes. `DuckDB.EFCoreProvider` core package is unchanged at 1.0.21.

## 1.0.21

- Update Entity Framework Core dependencies from 10.0.8 to 10.0.9 (and `DuckDB.EFCoreProvider.NTS` to 1.0.4). No code or public API changes.

## 1.0.20

- Rename the package, assembly, and root namespace from `DuckDB.EFCoreDriver` to `DuckDB.EFCoreProvider` (and `DuckDB.EFCoreDriver.NTS` to `DuckDB.EFCoreProvider.NTS`, version 1.0.3). This is a drop-in rename: update your package references and replace `using DuckDB.EFCoreDriver...` with `using DuckDB.EFCoreProvider...`. No behavioural or public API changes beyond the names.

## 1.0.19

- Documentation: remove decorative emoji from the README. No code or public API changes.

## 1.0.18

- The migrations lock now waits a bounded time (default 5 minutes, configurable with `UseDuckDB(o => o.MigrationLockTimeout(...))`, `Timeout.InfiniteTimeSpan` to wait forever) instead of retrying indefinitely. A lock row left behind by a crashed migrator previously hung `database update` / `Migrate()` forever; it now fails with a `TimeoutException` reporting how long the lock has been held and how to clear it (`DELETE FROM "__EFMigrationsLock"`).
- Fix a latent crash in migration-lock contention: when another migrator actually held the lock, the acquisition loop threw a `NullReferenceException` instead of waiting.

## 1.0.17

- Polish the shipped IntelliSense documentation: fill previously empty param/returns/exception tags on the public entry points (`UseDuckDB`, `AddDuckDB`, `EF.Functions` row-value comparisons, SQL expression constructors) and fix typos in doc comments and exception messages. No behavioural changes.

## 1.0.16

- Ship the IntelliSense XML documentation file in the package, so the public API docs appear in consumers' IDEs (also in `DuckDB.EFCoreProvider.NTS` 1.0.2).
- Add explanatory messages to previously message-less exceptions, most notably the `NotSupportedException` thrown when generating idempotent migration scripts (a DuckDB engine limitation, as with SQLite).
- Remove three empty placeholder classes (`DuckDBTableExtensions`, `DuckDBTableBuilderExtensions`, `DuckDBEntityTypeMappingFragmentExtensions`) that had no members and no function.
- Documentation: correct the [migrations guide](docs/MIGRATIONS.md), which wrongly recommended `dotnet ef migrations script --idempotent`; idempotent scripts are not supported. No behavioural changes.

## 1.0.15

- Documentation: standardise prose on British English spelling. No code or public API changes.

## 1.0.14

- Documentation: add a runnable [Quickstart sample](samples/Quickstart) (`dotnet run --project samples/Quickstart`), a Troubleshooting/FAQ section and a configuration & connection-string reference in the README, a [migrations guide](docs/MIGRATIONS.md), and this root changelog. No code or public API changes.

## 1.0.13

- Add `UseDuckDB(o => o.FileSearchPath("/data"))`: configures DuckDB's `file_search_path` (one or more comma-separated directories that relative file paths — e.g. in `[FromParquet]` — are resolved against) when a connection opens. Documentation refresh.

## 1.0.12

- Version bump; no functional changes since 1.0.11.

## 1.0.11

- Internal: load the SQL-generation reserved-word set lazily and resiliently instead of in a static constructor that opens a connection (deferred I/O; graceful degradation instead of a `TypeInitializationException`). Reduce repeated XML-doc boilerplate and split the query translating visitor and query SQL generator JSON handling into partial classes. No public API or behaviour changes.

## 1.0.10

- Build hygiene: enforce code style (`EnforceCodeStyleInBuild`) and treat warnings as errors across the repository. No public API or behaviour changes.
- Internal: name the batch script-size estimation constants, note `SharedTypeExtensions` provenance, and DRY the functional-test fixtures onto a shared base.

## 1.0.9

- Robustness: `Exists()` now determines a file database's existence from the file's presence, so a database whose file exists but is held open by another writer process is no longer misreported as non-existent.
- Scaffolding: emit a warning when a primary/foreign-key column reported as nullable by DuckDB is scaffolded as non-nullable.
- Internal cleanup and additional test coverage (database existence, decimal precision/scale, array round-trips); no public API changes.

## 1.0.8

- Add `UseDuckDB(o => o.MemoryLimit("4GB"))`: configures DuckDB's `memory_limit` (the buffer-manager cap) when a connection opens. When not set, DuckDB's default of 80% of physical RAM is left unchanged. Accepts DuckDB size syntax (e.g. `"4GB"`, `"512MB"`, `"75%"`).

## 1.0.7

- Add `context.Upsert(...)` / `UpsertAsync(...)`: high-throughput insert-or-update backed by batched DuckDB `INSERT ... ON CONFLICT (key) DO UPDATE`. Inserts new rows and updates existing ones by primary key in one round-trip per batch (~8× faster than read-then-insert-or-update). Raw fast path (no change tracking / store-generated keys / shadow or computed columns); all mapped non-key columns are overwritten, key-only entities use `ON CONFLICT DO NOTHING`.

## 1.0.6

- Fix `DateTime.Date` translation to return a `DateTime` (midnight) instead of a `DateOnly`, so projecting or grouping by `.Date` (e.g. chart/panel aggregation) no longer fails with "No coercion operator is defined between types 'System.DateOnly' and 'System.DateTime'".

## 1.0.5

- Add opt-in `SaveChanges` insert batching (`EnableBulkInsertBatching`): merges consecutive inserts into a single multi-row `INSERT ... VALUES (..),(..)` statement (~10× faster) while keeping change tracking and store-generated keys.
- Add opt-in `SaveChanges` update batching (`EnableBulkUpdateBatching`): merges eligible (primary-key, no computed columns) updates into a single `UPDATE ... FROM (VALUES ..)` statement (~8× faster); updates with concurrency tokens or computed columns fall back to the per-row path.
- Add opt-in `SaveChanges` delete batching (`EnableBulkDeleteBatching`): merges eligible (primary-key) deletes into a single `DELETE ... WHERE key IN (..)` / `DELETE ... USING (VALUES ..)` statement (~14× faster), especially effective for orphan cleanup and child-collection replacement; deletes with concurrency tokens fall back to the per-row path.
- All three are disabled by default and independent; each merged run is atomic. Tune merge size with `MaxBatchSize`.

## 1.0.3 and earlier

- Initial public versions: EF Core 10 provider integration, LINQ query translation, migrations, JSON/array/decimal/temporal type mapping, file-source querying (`read_parquet`/`read_csv`/`read_json`), auto-increment keys, spatial support, and the EF Core relational conformance test coverage. See the package release notes for the per-issue list.
