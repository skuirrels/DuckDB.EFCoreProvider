# DuckDB.EFCoreProvider

**An Entity Framework Core provider for EF10 and EF11 with first-class support for [DuckDB](https://duckdb.org) and [DuckLake](https://ducklake.select), designed for analytical .NET workloads.**

[![NuGet](https://img.shields.io/nuget/v/DuckDB.EFCoreProvider.svg)](https://www.nuget.org/packages/DuckDB.EFCoreProvider)
[![NuGet (NTS)](https://img.shields.io/nuget/v/DuckDB.EFCoreProvider.NTS.svg?label=NuGet%20%28NTS%29)](https://www.nuget.org/packages/DuckDB.EFCoreProvider.NTS)
[![NuGet (EF11)](https://img.shields.io/nuget/v/DuckDB.EFCoreProvider.EF11.svg?label=NuGet%20%28EF11%29)](https://www.nuget.org/packages/DuckDB.EFCoreProvider.EF11)
[![NuGet (EF11 NTS)](https://img.shields.io/nuget/v/DuckDB.EFCoreProvider.EF11.NTS.svg?label=NuGet%20%28EF11%20NTS%29)](https://www.nuget.org/packages/DuckDB.EFCoreProvider.EF11.NTS)
[![EF Core 10 and 11](https://img.shields.io/badge/EF%20Core-10%20%7C%2011-512BD4)](https://learn.microsoft.com/ef/core/)
[![.NET 10 and 11](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[DuckDB.EFCoreProvider](https://www.nuget.org/packages/DuckDB.EFCoreProvider) provides LINQ queries, `SaveChanges`, native-DuckDB migrations, high-throughput ingestion, DuckLake catalogs, and Parquet-backed data lifecycle management through EF Core.

## Core capabilities

| Capability | Support |
|---|---|
| Application persistence | LINQ, `SaveChanges`, transactions, migrations, scaffolding, and optimistic concurrency |
| High-throughput ingestion | Write batching, appender-backed `BulkInsert`, and selectable-key `Upsert` |
| Open-format analytics | Direct Parquet, CSV, and JSON queries, plus typed Parquet export |
| Lakehouse persistence | First-class DuckLake profile with tracked writes, transactions, appender ingestion, and `MERGE` upsert |
| Data lifecycle | Hot DuckDB tables with relational aggregates archived to partitioned Parquet |
| Encryption at rest | AES-256-GCM database, WAL, and spilled-temporary-file encryption with application-supplied keys |
| Operational controls | Memory limits, file search paths, extension loading, migration locking, and batch sizing |
| Data types | Decimal, temporal, JSON, arrays, lists, STRUCT, GUID, binary, row-value, and optional spatial mappings |
| Query tooling | Non-executing command plans, exact named-parameter replay, and structured store-type inspection |
| Experimental remote access | Opt-in Quack LINQ, writes, generated values, transactions, bulk insert/upsert, server lifecycle, and diagnostics |

> **Workload scope:** DuckDB is a single-writer, embedded analytical engine. This provider is intended for analytics, reporting, embedded or edge stores, and Parquet-backed querying. It is not a replacement for a high-concurrency OLTP server database. See [Compatibility](#compatibility) and the [native DuckDB concurrency guide](docs/NATIVE-DUCKDB-CONCURRENCY.md).

> **Why is there no 2.x release yet?** DuckDB 2.0.0 and 2.0.1 have a [bug that can silently lose a committed update](https://github.com/duckdb/duckdb/issues/30811) when a process ends without closing its database. Provider 2.x will bundle DuckDB 2.0, so it is on hold until a DuckDB release fixes this. Provider 1.x bundles DuckDB 1.5.6, which is not affected, and is still maintained. See [2.x release status](https://github.com/skuirrels/DuckDB.EFCoreProvider/blob/main/VERSIONING.md#2x-release-status).

## Getting started

EF11 support is available through the `DuckDB.EFCoreProvider.EF11` package family.
The existing `DuckDB.EFCoreProvider` package retains EF10, including when used from .NET 11. See the
[shared EF10/EF11 guide](docs/EF10-EF11-SUPPORT.md) for build instructions and known EF11 limitations.

```bash
dotnet add package DuckDB.EFCoreProvider
```

For EF11, select the EF11 package (requires `net11.0`):

```bash
dotnet add package DuckDB.EFCoreProvider.EF11
```

Package Manager Console: `Install-Package DuckDB.EFCoreProvider`

The [`samples/Quickstart`](samples/Quickstart) console application provides runnable examples of database creation, standard writes, `BulkInsert`, and `Upsert`:

```bash
dotnet run --project samples/Quickstart -f net10.0
```

For the DuckLake backend profile, run `dotnet run --project samples/DuckLake -f net10.0`.

### Configure a record model

```csharp
using Microsoft.EntityFrameworkCore;

builder.Services.AddDbContext<SampleContext>(options =>
    options.UseDuckDB("Data Source=sample.duckdb"));

public sealed class SampleContext(DbContextOptions<SampleContext> options)
    : DbContext(options)
{
    public DbSet<Record> Records => Set<Record>();
    public DbSet<RecordPart> RecordParts => Set<RecordPart>();
}

public sealed class Record
{
    public int Id { get; set; }
    public required string ExternalKey { get; set; }
    public DateOnly CreatedOn { get; set; }
    public ICollection<RecordPart> RecordParts { get; } = [];
}

public sealed class RecordPart
{
    public int Id { get; set; }
    public int RecordId { get; set; }
    public required string Description { get; set; }
    public int Position { get; set; }
    public decimal Metric { get; set; }
    public Record Record { get; set; } = null!;
}
```

EF Core conventions map `Record` and `RecordPart` as a one-to-many aggregate. Standard LINQ and change tracking apply:

```csharp
var record = await db.Records
    .AsNoTracking()
    .Include(current => current.RecordParts)
    .SingleAsync(current => current.ExternalKey == "record-1001");

var aggregateMetric = record.RecordParts.Sum(part => part.Metric);
```

## DuckLake backend profile

DuckLake support is included in the same `DuckDB.EFCoreProvider` NuGet package. The convenience entry point
configures an in-memory DuckDB host, loads the `ducklake` extension, and ensures the catalog is attached and
selected before EF executes a command, including when a caller-owned connection is already open:

```csharp
using DuckDB.EFCoreProvider.Extensions;

builder.Services.AddDbContext<AnalyticsContext>(options =>
    options.UseDuckLake(
        "catalog/analytics.ducklake",
        duckLake => duckLake
            .CatalogName("analytics")
            .DataPath("data/analytics")));
```

Production deployments should configure remote metadata and object storage through a named DuckDB secret:

```csharp
options.UseDuckLake(
    duckLake => duckLake
        .UseNamedSecret("application_lake")
        .CreateIfNotExists(false),
    duckDB => duckDB.ConfigureConnection(connection =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = BuildCreateSecretFromEnvironment();
        command.ExecuteNonQuery();
    }));
```

For example, the connection initializer can create a PostgreSQL-backed DuckLake profile without copying credentials
into EF options:

```sql
CREATE SECRET application_lake (
    TYPE ducklake,
    METADATA_PATH '',
    DATA_PATH 's3://bucket/lake/',
    METADATA_PARAMETERS MAP {'TYPE': 'postgres', 'SECRET': 'application_postgres'});
```

Create the referenced PostgreSQL and object-storage secrets on the same connection. The profile stored in EF options
contains only `application_lake`.

Supported workflows include LINQ, tracked `SaveChanges`, transactions, optimistic concurrency, initial
`EnsureCreated`, EF migrations, appender-backed `BulkInsert`, `MERGE`-backed `Upsert`, read-only profiles, historical LINQ
profiles, typed maintenance, additional local or named-secret catalogs, streaming dynamic SQL, and local-metadata
database-first scaffolding. DuckLake does
not physically enforce keys, foreign keys, unique/check constraints, or indexes, and it does not support
sequences, store-generated values, or `RETURNING`; generate integer keys on the client with `UseHiLo()` instead. `EnsureDeleted`, provider tiered storage,
and EF entity mappings to non-primary attached catalogs are therefore deliberately
unavailable in this profile. See the complete
[DuckLake configuration, security, and limitations guide](docs/DUCKLAKE.md).

DuckLake reads can scale across separate read-only contexts and connections attached to the same catalog when the
metadata backend supports the required client concurrency. Use one `DbContext` per concurrent operation; a context
is not thread-safe. PostgreSQL metadata supports multiple local or remote clients, while a DuckDB metadata file is a
single-client profile: one process, whose writable contexts for the file share one DuckDB host instance
([details](docs/DUCKLAKE.md#concurrency-and-read-scaling)). `ReadOnly()` controls one attachment and does not create
a replica or add application locking.

## Experimental Quack profile

`UseQuack(...)` is an explicitly opt-in remote profile for DuckDB's experimental Quack protocol. It supports LINQ,
tracked writes with sequence, default, and computed values, explicit remote transactions, optional SaveChanges batching,
command-plan replay, typed `BulkInsert`, server-side `Upsert`, and provider-managed server health/diagnostics without
changing the normal `UseDuckDB` or `UseDuckLake` paths.

```csharp
options.UseQuack(
    "quack:analytics.internal:9494",
    configuration["Quack:Token"]!);
```

Remote `EnsureCreated` can provision an empty server schema; `EnsureDeleted` and EF migrations remain server-owned.
Fresh-client import of schemas with physical foreign keys requires
[duckdb-quack PR #248](https://github.com/duckdb/duckdb-quack/pull/248) (`f5c04bb`) or a later build until that fix is
released. Current stock builds can still serve schemas without physical foreign keys; EF relationships and navigations
remain supported. See the complete [Quack configuration, security, architecture, and limitations guide](docs/QUACK.md).

## Encryption at rest

`UseEncryptedDuckDB(...)` stores a context's data in a DuckDB file encrypted with AES-256-GCM. DuckDB accepts an
encryption key only as an `ATTACH` parameter, so the provider hosts the encrypted file on an in-memory database,
attaches it with the application-supplied key, and selects it as the default catalog. Entities, migrations, and the
migrations history table therefore all live inside the encrypted file, and the rest of EF Core is unchanged.

```csharp
services.AddDbContext<AppContext>(options => options
    .UseEncryptedDuckDB(
        "/var/lib/app/secure.duckdb",
        () => keyVault.GetSecret("app-db-key")));
```

The key provider is invoked once per attachment, so keys can be resolved from a vault at connect time rather than
stored in configuration. The `ATTACH` statement runs outside EF Core's command pipeline, so the key never reaches
EF logs, diagnostics, or interceptors. Encryption covers the database file, its WAL, and — because the provider
enables DuckDB's `temp_file_encryption`, which is off by default — the temporary files spilling queries write to
disk. It does not cover Parquet exports, tiered-storage cold files, or DuckLake data paths, which need their own
encryption.

```csharp
options.UseEncryptedDuckDB(path, keyProvider, encrypted => encrypted.CatalogName("vault").ReadOnly());
```

The connection string's data source must be unset or in-memory; the provider normalizes it to
`:memory:?cache=shared` so every connection reaches the same attachment. See the complete
[encryption at rest guide](docs/ENCRYPTION.md) for key rotation, encrypting an existing database, backups, and the
coverage boundaries.

## Configuration and connection strings

The connection string follows DuckDB.NET's format. Most deployments require only `Data Source`, set to a file path or `:memory:`:

| Goal | Connection string |
|---|---|
| **File database** (persisted) | `Data Source=app.duckdb` |
| **In-memory** (lifetime of the connection) | `Data Source=:memory:` |
| **Read-only** existing file | `Data Source=app.duckdb;Access Mode=READ_ONLY` |

> **`:memory:` lifetime** — an in-memory database lives only as long as the underlying connection is open. EF Core opens and closes connections per operation, so for a database that must persist *between* operations use a file, or keep a connection explicitly open (`context.Database.OpenConnection()`).

Provider behaviour is configured through the optional `UseDuckDB(connectionString, duckdb => …)` builder:

| Option | What it does | Default |
|---|---|---|
| `.EnableBulkInsertBatching()` | Merge consecutive `SaveChanges` inserts into one multi-row statement (~10× faster). | off |
| `.EnableBulkUpdateBatching()` | Merge eligible `SaveChanges` updates into one statement (~4× faster). | off |
| `.EnableBulkDeleteBatching()` | Merge eligible `SaveChanges` deletes into one statement (~4× faster). | off |
| `.UseCaseInsensitiveStringSearches()` | Make simple `StartsWith`, `Contains`, and `EndsWith` queries case-insensitive for this context; literal `%` and `_` remain literals. It does not change `==`, `!=` or `IN`. | off |
| `.UseCaseInsensitiveStringComparisons()` | Make string `==`, `!=`, `IN` lists and list `Contains` case-insensitive for this context by adding `COLLATE nocase` to the query. No DuckDB setting or schema change; see [Case-insensitive comparisons](#case-insensitive-comparisons). | off |
| `.MemoryLimit("4GB")` | Cap DuckDB's buffer-manager memory. Accepts `"512MB"`, `"75%"`, etc. | 80% of RAM |
| `.Threads(4)` | Set the global thread count used by DuckDB query execution when the connection opens. | DuckDB default |
| `.CheckpointThreshold("1GB")` | Raise the WAL size that triggers automatic checkpoints; defers ART-index re-serialization during sustained ingest. Pair with explicit `CHECKPOINT` statements at ingest boundaries. | 16 MB |
| `.FileSearchPath("/data")` | Base directory (or comma-separated directories) for resolving relative file paths. | DuckDB default |
| `.StorageCompatibilityVersion("v1.5.0")` | Storage format for new native and encrypted database files. Pin it when an application on DuckDB 2.0 must create files that DuckDB 1.5 can open. | Engine default |
| `.MigrationLockTimeout(TimeSpan.FromMinutes(10))` | Maximum wait for the migrations lock before failing with guidance (use `Timeout.InfiniteTimeSpan` to wait forever). | 5 minutes |
| `.EnableMigrationTableRebuilds()` | Opt in to rebuilding tables for changes the engine cannot apply in place: constraint changes on DuckDB, type conversions and required columns on DuckLake. | off |
| `.LoadExtension("httpfs")` | Install and load a DuckDB extension whenever the connection opens. | none |
| `.LoadExtension("httpfs", DuckDBExtensionLoadMode.LoadOnly)` | Load a preinstalled extension without downloading it; `CallerManaged` records the dependency without running SQL. | install and load |
| `.UseEncryptedDatabase(path, keyProvider)` | Store the context's data in an AES-256-GCM encrypted DuckDB file, attached as the default catalog. | off |
| `.ConfigureConnection(connection => …)` | Run provider-owned connection setup after extensions load; intended for `CREATE SECRET` and similar setup. | none |
| `.UseNetTopologySuite()` | Enable spatial support (requires the `DuckDB.EFCoreProvider.NTS` package). | off |
| `.MaxBatchSize(n)` | Tune the batching merge size (standard EF Core option). | 100 |

```csharp
options.UseDuckDB(
    "Data Source=app.duckdb",
    duckdb => duckdb
        .UseCaseInsensitiveStringSearches()
        .EnableBulkInsertBatching()
        .MemoryLimit("4GB")
        .Threads(4)
        .FileSearchPath("/data,/data/archive"));
```

The batching, memory, thread, and file-search options are explained in detail under [Performance](#performance) and [Memory limit, threads, and file search path](#memory-limit-threads-and-file-search-path).

### Case-insensitive comparisons

`UseCaseInsensitiveStringComparisons()` adds `COLLATE nocase` to one side of each string `=`, `<>`, `IN`, `= ANY(...)`
and `array_contains` comparison the context translates, including joins between unrelated string columns. It changes only that
context's SQL: no DuckDB setting such as `default_collation` is changed, so other connections to the same database are
unaffected, no migration is needed, and it works on DuckLake. `ORDER BY`, `GROUP BY`, `Distinct` and string searches
keep their usual behaviour; combine it with `UseCaseInsensitiveStringSearches()` for `StartsWith`, `Contains` and
`EndsWith`.

- A comparison whose operand already has a collation, from `UseCollation(...)` on the column or
  `EF.Functions.Collate(...)` in the query, keeps that collation, because DuckDB rejects mixing two collations.
- A foreign key compared with its principal key, as navigations and `Include` do, and a column compared with the same
  column, as a group's elements are fetched, stay case-sensitive, so entity graphs and groups stay consistent with the
  change tracker and `GROUP BY`. A `join` on a foreign key written by hand is also left case-sensitive.
- DuckDB evaluates a `nocase` comparison as `lower(...)` over each row, so it does not use an index.
- DuckDB accepts a collation only on `VARCHAR` values, so a string property over an `ENUM` column fails with this
  option.
- `nocase` folds case only: `ß` does not equal `SS`.
- String properties with a value converter are left case-sensitive.

## Data workflows

The provider supports standard EF Core persistence together with DuckDB-specific ingestion, file-query, and archival workflows. See the [capability map](docs/CAPABILITY-MAP.md) for the detailed support matrix and documented engine limitations.

### Stream an unknown result shape

Use the dynamic result API for user-authored analytical SQL whose columns are not known at compile time:

```csharp
await using var result = await context.Database.SqlQueryDynamicRawAsync(sql, cancellationToken);

foreach (var column in result.Columns)
{
    Console.WriteLine($"{column.Name}: {column.DuckDBTypeName} ({column.ClrType.Name})");
}

await foreach (var row in result.ReadRowsAsync(cancellationToken))
{
    // ReadOnlyMemory<object?> aligned with result.Columns by ordinal.
}
```

Rows stream without result-set buffering and own their backing arrays. Values remain the lossless CLR objects
returned by DuckDB.NET; database nulls become `null`. Use `SqlQueryDynamicAsync($"... {value} ...")` or the raw
overload with `{0}` placeholders and a parameter list for values. Raw SQL text is trusted SQL and is not sanitized.
The provider does not impose UI row limits or choose a JSON serialization policy. See the
[type-mapping contract](docs/TYPE-MAPPINGS.md).

When SQL already contains named provider parameters, use `SqlQueryDynamicCommandAsync`. It passes command text
through unchanged (including literal DuckDB `STRUCT`/`MAP` braces), copies the supplied `DbParameter` values, and
does not mutate caller-owned parameters:

```csharp
var parameter = new DuckDBParameter("$minimum", 10);
await using var result = await context.Database.SqlQueryDynamicCommandAsync(
    "SELECT * FROM events WHERE id >= $minimum",
    [parameter],
    cancellationToken);
```

Provider-generated LINQ commands can be captured without opening or querying the database. The returned contract
contains exact command text plus parameter metadata and values; it is a server-command snapshot, not EF's
client-side result shaper or a DuckDB optimizer plan. See the complete
[query command-plan guide](docs/QUERY-COMMAND-PLANS.md) for compiler/tooling boundaries, version support, replay,
type inspection, and security responsibilities:

```csharp
var query = context.Events.Where(e => e.Timestamp < cutoff);
var queryPlan = context.Database.GetDuckDBCommandPlan(query);
var countPlan = context.Database.GetDuckDBCountCommandPlan(query);
var anyPlan = context.Database.GetDuckDBAnyCommandPlan(query);
var sumPlan = context.Database.GetDuckDBSumCommandPlan(
    query.Select(e => (decimal?)e.Amount));
var averagePlan = context.Database.GetDuckDBAverageCommandPlan(
    query.Select(e => (decimal?)e.Amount));
```

Terminal `LongCount`, `Min`, `Max`, `Sum`, and `Average` commands can also be captured. Compose predicates with
`Where` and selectors with `Select` before extraction; `Sum` and `Average` require a projection to `int`, `long`,
`float`, `double`, `decimal`, or the corresponding nullable type.

Replay returns the database result without EF's client-side result shaper. On an empty input, a replayed `Min`,
`Max`, or `Average` plan can therefore yield `null` even where executing the corresponding non-nullable LINQ
terminal operator would apply EF's empty-sequence behavior. Execute the original LINQ operator when those semantics
are required.

Only single-command shapes are supported; split queries are rejected explicitly. A captured plan can be handed to
`SqlQueryDynamicCommandAsync(plan, cancellationToken)` when its runtime result shape is required.

This API is a streaming result-set path. DuckDB.NET currently reports `DbDataReader.RecordsAffected` as `-1`, so the
provider does not infer DML counts by parsing SQL or inspecting result columns. Use `ExecuteSqlRawAsync` for known
`INSERT`, `UPDATE`, or `DELETE` commands when the affected-row count is required.

### Use Dapper or ADO.NET on the context's connection

For hand-written SQL that maps to your own DTOs, or hot paths where you want to skip EF's change tracking and
materialisation, run Dapper (or plain ADO.NET) on `context.Database.GetDbConnection()`. Let EF open the connection
first:

```csharp
await context.Database.OpenConnectionAsync(cancellationToken);
try
{
    var connection = context.Database.GetDbConnection();
    var rows = await connection.QueryAsync<EventRow>(
        "SELECT id AS Id, category AS Category FROM events WHERE ts < $cutoff",
        new { cutoff });
}
finally
{
    await context.Database.CloseConnectionAsync();
}
```

- **Open through EF.** The provider loads extensions, attaches DuckLake and encrypted catalogues, applies settings
  such as the memory limit, and runs `ConfigureConnection` only when EF opens the connection. Dapper opens a closed
  connection itself and skips all of that, so on the DuckLake and encrypted profiles its queries run against the
  empty in-memory host database and fail with errors such as "Table with name ... does not exist".
- **Parameters** use DuckDB's `$name` syntax, with names matching the Dapper argument's members.
- **Transactions** are shared by passing `transaction.GetDbTransaction()` from `BeginTransactionAsync` to Dapper.
  EF and Dapper then commit or roll back together.
- **Mapping** is Dapper's, not EF's: value converters, enum-to-string, JSON, owned and STRUCT mappings do not apply.
  Columns arrive as the CLR types DuckDB.NET returns (see the [type-mapping contract](docs/TYPE-MAPPINGS.md)), and
  you alias them to your DTO's property names. Use EF's `Database.SqlQuery<T>` instead when you want EF's type
  mappings for unmapped result types.
- Dapper relies on runtime code generation and is not suitable for NativeAOT publishing.

The pattern is tested on the native and DuckLake profiles, and the skipped set-up on the native, DuckLake and
encrypted profiles. It has not been tested on the experimental Quack profile.

### Export a query to Parquet

```csharp
await context.Database.ExportToParquetAsync(
    context.Events.Where(e => e.Timestamp < cutoff),
    "/data/archive/events",
    options => options
        .PartitionBy(e => e.Category)
        .OverwriteOrIgnore()
        .Compression(DuckDBParquetCompression.Zstd),
    cancellationToken);
```

Values in the LINQ query remain command parameters. Destination paths are escaped as SQL literals and typed
partition expressions are resolved through EF's column mappings. `PartitionBy` uses exact projected column values,
so prefer stable, low-cardinality keys such as category, tenant, or region rather than a high-cardinality timestamp.
For provider-managed calendar partitions and unified hot+cold reads, use `ToTieredStore` with `ArchiveTierAsync`
instead.

## Implementation patterns

### Generated keys and `RETURNING`

Use `UseAutoIncrement()` for DuckDB-backed generated integer keys. The provider generates sequence-backed migrations and uses `RETURNING` so EF Core receives generated values after `SaveChanges`.

Where sequences are not available, as on DuckLake, use `UseHiLo()` on the model or on a key property. Keys are then generated on the client from blocks reserved in a one-row counter table (`__EFHiLo` by default), which is created on first use above the largest existing key. `SaveChanges` and `BulkInsert` both assign Hi-Lo keys. Blocks are committed outside the caller's transaction, so a rollback leaves a gap rather than reusing values. Hi-Lo also works on native DuckDB; the Quack profile rejects it because its sequences already generate keys. See the [DuckLake guide](docs/DUCKLAKE.md#hi-lo-keys) for concurrency details.

```csharp
using DuckDB.EFCoreProvider.Extensions;
using Microsoft.EntityFrameworkCore;

public class RecordsContext : DbContext
{
    public DbSet<Record> Records => Set<Record>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseDuckDB("Data Source=records.duckdb");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Record>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseAutoIncrement();
            entity.Property(e => e.ReferenceCode).IsConcurrencyToken();
        });
    }
}

public class Record
{
    public int Id { get; set; }
    public required string ReferenceCode { get; set; }
}
```

### Complex properties mapped to DuckDB STRUCT columns

Map complex properties to DuckDB `STRUCT` columns for efficient nested data representation. This enables SQL-level projections of individual struct sub-fields without scalar flattening, and supports filtering and sorting directly on nested fields.

```csharp
using DuckDB.EFCoreProvider.Metadata;
using DuckDB.EFCoreProvider.Extensions;
using Microsoft.EntityFrameworkCore;

public class Customer
{
    public int Id { get; set; }

    [UseStructMapping]
    public required Address Location { get; set; }
}

public class Address
{
    public required string City { get; set; }
    public required string Country { get; set; }
}

public class SampleContext : DbContext
{
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseDuckDB("Data Source=sample.duckdb");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Customer>(e =>
        {
            e.HasKey(c => c.Id);
            e.ComplexProperty(c => c.Location).UseStructMapping();
        });
    }
}
```

STRUCT mapping is automatically inferred from the complex property name and scalar property names. For manual control, use `UseStructMapping` for the physical root column and `HasStructFieldName` for a physical leaf name:

```csharp
e.ComplexProperty(c => c.Location).UseStructMapping("CustomerLocation")
    .Property(l => l.City).HasStructFieldName("city_name");
```

`HasColumnName` controls the EF/synthetic relational column identity used by the provider; it does not rename the physical DuckDB STRUCT leaf. Use `HasStructField("CustomerLocation", "address")` to configure an explicit root and nested path.

Use a mapped STRUCT leaf as a foreign key with `HasStructForeignKey`. The relationship's requiredness is inferred from the mapped leaf: a non-nullable leaf (for example `int CustomerId`) produces a required relationship (INNER JOIN), while a nullable leaf (`int? CustomerId`) produces an optional one (LEFT JOIN):

```csharp
modelBuilder.Entity<Order>(e =>
{
    e.FromParquet("orders.parquet");
    e.ComplexProperty(o => o.Relationship, relationship =>
    {
        relationship.UseStructMapping();
        relationship.Property(r => r.CustomerId)
            .HasStructFieldName("customer_id");
    });

    e.HasOne(o => o.Customer)
        .WithMany(c => c.Orders)
        .HasStructForeignKey(o => o.Relationship.CustomerId);
});

modelBuilder.Entity<Customer>(e => e.FromParquet("customers.parquet"));
```

The mapped leaf is reused as EF relationship plumbing; no duplicate scalar FK or field metadata is needed. Call `.IsRequired()` or `.IsRequired(false)` explicitly to override the inferred join shape. STRUCT foreign keys are query-only and require file-backed entities; physical-table and composite STRUCT foreign keys are rejected.

**Limitations & Behavior:**
- Queries with LINQ projections, filters, sorting, joins, and subqueries are fully supported
- `EnsureCreated`, migrations, and `SaveChanges` are supported (struct columns are created and INSERTs use DuckDB struct literals)
- **Not supported:** `BulkInsert`, `Upsert`, tiered-storage archive/partitions, mapped database views, Parquet export partitioning
- When reading from Parquet files with struct columns via `FromParquet`, struct-mapped complex properties materialize correctly
- Raw SQL (`FromSqlRaw`) and composable raw SQL with struct columns work; mapped views with struct properties are rejected at model build time
- Non-struct complex properties (scalar flattening) continue to work unchanged and are unaffected by this feature

**Convention Inference:**
The `DuckDBStructFieldConvention` automatically infers struct mapping metadata at model finalization:
- Complex property name becomes the struct column name (e.g., `Location` → physical column `"Location"`)
- Scalar property names are lowercased for leaf field names (e.g., `City` → `"city"`)

Override the convention with explicit calls to `UseStructMapping()` and `HasStructField` when your data schema differs from EF property names.

### Query Parquet, CSV, and JSON files

Map an entity directly to a file (or glob pattern) and DuckDB reads it as a table — no physical table required. Use `[FromParquet]`, `[FromCsv]`, or `[FromJsonFile]`; DuckDB auto-detects the CSV/JSON schema and column types. Query SQL uses `read_parquet(...)`, `read_csv(...)`, or `read_json(...)`.
```csharp
using DuckDB.EFCoreProvider.Metadata;
using Microsoft.EntityFrameworkCore;

[FromParquet("data/records/*.parquet")]
public class RecordSnapshot
{
    public int Id { get; set; }
    public required string ReferenceCode { get; set; }
}

[FromCsv("data/groups.csv")]
public class Group
{
    public int Id { get; set; }
    public required string Name { get; set; }
}

[FromJsonFile("data/events.json")]
public class AuditEvent
{
    public int Id { get; set; }
    public required string Kind { get; set; }
}

public class AnalyticsContext : DbContext
{
    public DbSet<RecordSnapshot> RecordSnapshots => Set<RecordSnapshot>();
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseDuckDB("Data Source=:memory:");
}
```

Use the fluent API instead when the path is configured at runtime:

```csharp
using DuckDB.EFCoreProvider.Extensions;

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<RecordSnapshot>().FromParquet("data/records/*.parquet");
    modelBuilder.Entity<Group>().FromCsv("data/groups.csv");
    modelBuilder.Entity<AuditEvent>().FromJsonFile("data/events.json");
}
```

### Tiered storage (hot tables + cold Parquet)

The [tiered-storage compatibility matrix](docs/TIERED-STORAGE-COMPATIBILITY.md) lists the supported registration,
partition, query, lifecycle, and object-store combinations and their acceptance requirements.

Keep recent records hot in the writable DuckDB file and archive older records and their parts to
hive-partitioned Parquet. The offload is **idempotent and crash-safe**. Full guide:
[docs/TIERED-STORAGE.md](docs/TIERED-STORAGE.md).

![A single timeline split by a watermark: rows before it live in the cold Parquet archive, rows at or after it stay hot in the DuckDB file.](docs/images/tiered-storage-boundary.png)

![The cold Parquet archive partitioned first by group and then by effective month, while recent rows remain in the hot DuckDB file.](docs/images/tiered-storage-partitions.svg)

The application may expose two record query paths:

- `Records` queries the normal `Record` entity in the hot DuckDB table. It supports writes, relationships,
  and `Include(i => i.Parts)`.
- `RecordHistory` queries a keyless `RecordHistory` model across the hot table and Parquet archive.

`.WithReadModel<RecordHistory>()` connects the `RecordHistory` model to the provider-generated hot+cold view.
When the application does not want a duplicate CLR projection, `.WithTieredView()` creates and maintains the same
physical view without adding another entity type to this EF model. A separate keyless context can then map the
application's existing entity type to that view.

```csharp
using DuckDB.EFCoreProvider.Extensions;
using DuckDB.EFCoreProvider.Metadata;
using Microsoft.EntityFrameworkCore;

public class SampleContext : DbContext
{
    // Hot Record entities.
    public DbSet<Record> Records => Set<Record>();

    // Read-only Record rows from hot DuckDB + cold Parquet.
    public DbSet<RecordHistory> RecordHistory => Set<RecordHistory>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseDuckDB("Data Source=sample.duckdb");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // EffectiveAt defines the watermark; the ordered builder defines the physical Hive hierarchy.
        modelBuilder.ToTieredStore<Record>(i => i.EffectiveAt, "/var/data/archive/records", TierGranularity.Month)
            .PartitionBy(partitions => partitions
                .By(i => i.GroupId)
                .ByMonth(i => i.EffectiveAt))
            .WithReadModel<RecordHistory>()
            // Cold: RecordParts archive together with their Record.
            .Including<RecordPart>(i => i.Parts);
    }
}
```

The view-only form keeps the writable model free of duplicate history classes:

```csharp
static void ConfigureRecordPartitions(TieredPartitionBuilder<Record> partitions)
    => partitions.ByMonth(record => record.EffectiveAt);

// Writable owner context: Record remains a keyed table entity.
modelBuilder.ToTieredStore<Record>(record => record.EffectiveAt, archivePath)
    .PartitionBy(ConfigureRecordPartitions)
    .WithTieredView() // records_tiered
    .Including<RecordPart>(record => record.Parts, part => part.WithTieredView());

// Separate read-only context: keyless mapping plus equivalent provider-derived pruning.
modelBuilder.Entity<Record>(record =>
{
    record.ToTieredView("records_tiered", ConfigureRecordPartitions);
    record.Ignore(row => row.Parts); // the application owns navigation treatment and historical joins
});
```

`ToTieredView(...)` records the same physical partition plan in the read-only model, so predicates on source
properties receive the same provider-derived Hive-bucket predicates as queries in the tier-owning model. Reusing one
configuration delegate keeps both declarations aligned. The provider also publishes a contract marker derived from
the resolved physical columns, order, transforms, aliases, and store types. A read-only query references that marker
whenever it adds a pruning predicate, so a stale or differently mapped context fails explicitly instead of silently
filtering valid history. Refresh the owner-managed views before deploying a reader built against a changed partition
contract; the read-only context cannot infer model metadata from a different `DbContext` by itself.

`WithTieredView("record_history")` selects an explicit unqualified physical name. Repeated registration is
idempotent when the name agrees; conflicting names fail, including conflicts beneath different roots that share one
descendant entity. When a custom view is also mapped with `WithReadModel<T>()`, call `WithTieredView(name)` first so
both registrations use the same physical name. Renaming a deployed view creates the new view but does not drop the
old object; remove the old view only after its consumers have migrated.

The lifecycle selector may target `DateTime`, `DateOnly`, or their nullable forms; `NULL` roots
and their children remain permanently hot until the application supplies a date. When the source system's stable
identity differs from an EF surrogate primary key,
add `.MatchBy(i => i.ExternalKey)` on the root and, independently, a single or anonymous-object composite key on each
included child that needs it. Match keys require a declared EF key/unique index unless the application explicitly
uses `TierMatchKeyUniqueness.ExternallyEnforced`; archiveable key values must still be non-null. See the
[tiered-storage guide](docs/TIERED-STORAGE.md#stable-hotcold-match-keys) for correction/reopen behavior and the
late-row boundary.

For example, a nullable lifecycle date stays hot while it is `NULL`, an external identity is used instead of a
generated EF key, and the child uses its own composite stable identity:

```csharp
modelBuilder.Entity<Record>()
    .HasIndex(record => record.ExternalKey)
    .IsUnique();
modelBuilder.Entity<RecordPart>()
    .HasIndex(part => new { part.RecordExternalKey, part.PartNumber })
    .IsUnique();

modelBuilder
    .ToTieredStore<Record>(
        record => record.EffectiveAt, // DateTime?: NULL remains hot
        "s3://record-archive/records",
        TierGranularity.Month)
    .MatchBy(record => record.ExternalKey)
    .PartitionBy(partitions => partitions
        .By(record => record.GroupId, "root_group_id")
        .ByMonth(record => record.EffectiveAt, "effective_month"))
    .WithReadModel<RecordHistory>()
    .Including<RecordPart>(
        record => record.Parts,
        parts => parts
            .MatchBy(part => new { part.RecordExternalKey, part.PartNumber })
            .WithReadModel<RecordPartHistory>());
```

The optional names are physical Hive directory/virtual-column aliases; EF queries continue to use `GroupId` and
`EffectiveAt`. This is useful when a child already maps a column such as `GroupId`: naming the inherited root
partition `root_group_id` avoids replacing or colliding with the child's own data. For one exact key plus the
implicit lifecycle bucket, use `.PartitionBy(record => record.GroupId, "root_group_id")`.

A shared child entity/table can be included beneath multiple independent tiered roots. The provider retains a
deterministic binding for every root relationship and builds one combined child history view over the hot table
plus all published root-specific archives. Archive and maintenance operations remain root-scoped. Each physical
child row must resolve to at most one root; preflight and mutating operations reject ambiguous rows before any
Parquet write or hot deletion. See
[sharing one child entity across independent roots](docs/TIERED-STORAGE.md#sharing-one-child-entity-across-independent-roots).

```csharp
db.Database.EnsureCreated();                 // creates the control table + hot/cold view
// (when using Migrate() instead, call db.Database.EnsureTieredStoresCreated() once at startup)

// Move records older than one year from hot DuckDB tables to cold Parquet.
// On successful return, the archived Records and RecordParts have been deleted from DuckDB.
var archiveCutoff = DateTime.UtcNow.AddYears(-1);
var result = await db.Database.ArchiveTierAsync<Record>(
    archiveCutoff,
    new TierArchiveOptions
    {
        Writer = new TierParquetWriterOptions
        {
            Compression = "zstd",
            CompressionLevel = 5,
            RowGroupSize = 122_880,
        },
        Manifest = new TierManifestOptions
        {
            Detail = TierManifestDetail.RepresentativeFiles,
            MaxFilesPerNode = 10,
        },
    });

foreach (var node in result.Nodes)
{
    Console.WriteLine(
        $"{node.Table}: selected={node.SelectedRows}, copied={node.CopiedRows}, "
        + $"deleted={node.DeletedRows}, files={node.Files.Count}");
}

// After validating late rows or corrections below the watermark, publish a new immutable cold generation.
var reconciliation = await db.Database.ReconcileArchiveTierAsync<Record>();

// Limit an approved correction to exact configured root match keys.
var scoped = await db.Database.ReconcileArchiveTierAsync<Record>(
    new TierReconciliationOptions
    {
        Scope = TierMaintenanceScope.ForRootMatchKeys(
            TierRowIdentity.For<Record>(
                new Dictionary<string, object?> { ["ExternalKey"] = recordExternalKey })),
    });

// Explicitly remove a provider row; absence from a hot collection is never interpreted as deletion.
var deleted = await db.Database.ReconcileArchiveTierAsync<Record>(
    new TierReconciliationOptions
    {
        Tombstones =
        [
            TierRowIdentity.For<RecordPart>(
                new Dictionary<string, object?>
                {
                    ["RecordExternalKey"] = recordExternalKey,
                    ["PartNumber"] = partNumber,
                }),
        ],
    });

// Restore one archived aggregate graph to mapped hot tables without changing domain values.
var restored = await db.Database.RestoreArchiveTierAsync<Record>(
    new TierRestoreOptions
    {
        Scope = TierMaintenanceScope.ForRootMatchKeys(
            TierRowIdentity.For<Record>(
                new Dictionary<string, object?> { ["ExternalKey"] = recordExternalKey })),
    });

// Operational diagnostics stay bounded.
var conflicts = await db.Database.GetArchiveConflictsAsync<Record>(offset: 0, limit: 100);
var detached = await db.Database.GetArchiveDetachedDescendantsAsync<Record>(offset: 0, limit: 100);
var inventory = await db.Database.GetArchiveGenerationInventoryAsync<Record>();
var cleanup = await db.Database.PlanArchiveGenerationCleanupAsync<Record>(selectedGenerationIds);
cleanup = await db.Database.RevalidateArchiveGenerationCleanupPlanAsync<Record>(cleanup);
var preflight = await db.Database.PreflightTieredStorageAsync<Record>();

// Persist this serializable checkpoint outside the DuckDB database after each successful publication.
var recoveryCheckpoint =
    await db.Database.CaptureArchiveRecoveryCheckpointAsync<Record>();

// After verified local Provider-metadata loss, the Provider re-derives every path and revalidates exact evidence.
var recoveryPlan =
    await db.Database.PlanArchiveRecoveryAsync<Record>(persistedRecoveryCheckpoint);
var recoveredInventory =
    await db.Database.ApplyArchiveRecoveryAsync<Record>(recoveryPlan);

// Records: hot only, with their RecordParts. Parquet is not queried.
var hotRecords = await db.Records
    .Include(i => i.Parts)
    .ToListAsync();

// RecordHistory: hot + Parquet. No timestamp filter is required.
var allRecords = await db.RecordHistory.ToListAsync();

// RecordHistory with a date range: DuckDB can skip irrelevant monthly Parquet data.
var from = new DateTime(2024, 1, 1);
var toExclusive = new DateTime(2024, 4, 1);
var rangedRecords = await db.RecordHistory
    .Where(i => i.EffectiveAt >= from && i.EffectiveAt < toExclusive)
    .ToListAsync();
```

The `EffectiveAt` filter is optional. With the declared `GroupId` → record-month layout, group-only queries
scan that group's month partitions; adding a date range lets DuckDB prune to the relevant months. The order is
application-defined: reversing the builder calls reverses the directory hierarchy. The shorter
`.PartitionBy(i => i.GroupId)` form means an exact group key followed by an implicit lifecycle month/day
bucket.

Notice `ArchiveTierAsync<Record>` (and `PurgeArchiveOlderThan<Record>`) take **no path** — only the cutoff. The
*where* (the archive path) and the *which date* (the timestamp property) come from the `ToTieredStore<Record>(...)`
configuration, looked up by the root type; the runtime call supplies only the *when*. The cutoff is an exclusive
`DateTime` boundary, not a duration. The provider aligns it down to the configured granularity: with
`TierGranularity.Month`, `new DateTime(2025, 7, 15)` becomes `2025-07-01`, and rows with an `EffectiveAt` before
July are archived. To archive all of June 2025, pass `new DateTime(2025, 7, 1)`. Each table in the aggregate archives
under `<archivePath>/<table>/GroupId=…/EffectiveAt_month=…/`, and the generated views read back from the same
path, so reads and writes always agree on the location. Partition configuration exists only on the aggregate root;
declared children inherit the root values and order.

`ArchiveTierAsync` is a complete hot-to-cold move, not a copy-only operation. It writes the root and all declared
children to Parquet, advances the watermark, refreshes the hot+cold views, and then deletes the archived rows from
the hot DuckDB tables before returning successfully. No separate `RemoveRange`, `ExecuteDelete`, or SQL `DELETE`
is required. Queries through `Records` stop seeing those rows because that set is hot-only; queries through
`RecordHistory` continue seeing them through Parquet.

Run `ArchiveTierAsync` from a scheduled job in the writing process (DuckDB is single-writer).
Scheduling the cutoff one complete day/period behind the clock provides an ingestion grace window. It reduces
late arrivals but does not move rows that arrive after the watermark. Normal archiving leaves those rows hot and
stops on a same-key correction; after validation, `ReconcileArchiveTierAsync` writes and verifies a new immutable
Parquet generation, atomically switches readers, and then safely cleans matching hot copies. Lifecycle-date clears
or moves remain rejected because reopening requires restoring the complete aggregate. Successful operations return
per-table selected/copied/deleted counts, paths/files, window and watermark details; operational failures expose the
same safe partial evidence through `TierArchiveOperationException.PartialResult`.

Conflict handling is deliberately conservative:

- A new stable key below the watermark stays hot until reconciliation.
- The same stable key with identical data is a harmless retry and can be cleaned up safely.
- The same stable key with changed data throws `TierArchivedKeyConflictException`; the cold version remains
  published and the hot correction remains untouched for application validation.
- After approval, reconciliation writes a new Parquet generation and atomically switches readers to it.
- Reconciliation is a key-wise upsert. An absent hot child is not treated as a deletion; child removal needs an
  explicit tombstone or authoritative full-snapshot contract.

`ArchiveTierAsync`, `ReconcileArchiveTierAsync`, and `RestoreArchiveTierAsync` must run outside an application
transaction. Their Parquet writes are external side effects and cannot be rolled back with a DuckDB transaction.
Restore nevertheless commits its hot-table inserts and active-generation metadata/view switch in one internal
DuckDB transaction; a failed publication leaves the previous generation active and rolls the hot inserts back.

#### Archiving, bounded bootstrap, and retention

For an initial archive that must not publish rows older than an explicit lower bound, use the half-open
`BootstrapArchiveTierAsync<Record>(fromInclusive, cutoffExclusive)` operation. Its lower bound must align with the
configured month/day granularity and it is accepted only for the first publication or its exact idempotent retry.
The provider persists both bounds atomically with publication; a retry is exact only while the active watermark still
equals the original cutoff. Older rows stay hot and visible.

For logical cold-tier retention, plan and publish an immutable replacement generation:

```csharp
var plan = await db.Database.PlanArchiveRetentionAsync<Record>(
    new TierArchiveRetentionOptions
    {
        RetainFrom = retainFromUtc,
        RetainedPartitionScopes =
        [
            TierMaintenanceScope.ForPartitionValues(
                new Dictionary<string, object?> { [nameof(Record.GroupId)] = retainedGroupId }),
        ],
    });

var result = await db.Database.PublishArchiveRetentionAsync<Record>(plan);
```

The plan fingerprints the active generation, exact physical/provider catalogue, contracts, aligned lifecycle
boundary, exact declared-partition scopes, and root/descendant counts. Publication copies and verifies retained rows,
atomically switches provider metadata and views, and leaves the previous generation intact for rollback and
separately authorised cleanup. It never changes hot rows or assigns business meaning to the boundary/scopes.

`PurgeArchiveOlderThan<Record>` is the older local-filesystem-only in-place physical purge. It permanently deletes
cold Parquet partitions older than its cutoff, does not delete hot rows or change the archive watermark, and is not
supported for remote archives.

For example, a consumer may decide to keep records hot for 12 months and then cold for another 24 months:

```csharp
var now = DateTime.UtcNow;

// 0-12 months old: remain in hot DuckDB.
// More than 12 months old: move to Parquet and delete from the hot tables.
var archiveCutoff = now.AddMonths(-12);
await db.Database.ArchiveTierAsync<Record>(archiveCutoff);

// The application resolves policy/holds/approvals, then supplies technical inputs.
var plan = await db.Database.PlanArchiveRetentionAsync<Record>(
    new TierArchiveRetentionOptions { RetainFrom = now.AddMonths(-36) });
await db.Database.PublishArchiveRetentionAsync<Record>(plan);
```

Do not use the same cutoff for archive and retention or calculate the retention boundary with
`archiveCutoff.AddMonths(24)`: that moves the boundary forward and can immediately remove the history just archived
from the active representation.

> **Try it now.** The runnable [`samples/TieredStorage`](samples/TieredStorage) console app demonstrates archiving
> and reporting across hot + cold:
> ```bash
> dotnet run --project samples/TieredStorage -f net10.0          # cold archive on the local filesystem (no setup)
>
> # Remote modes: start local MinIO + Azurite, then run against one of them:
> docker compose -f samples/TieredStorage/docker-compose.yml up -d
> dotnet run --project samples/TieredStorage -f net10.0 -- s3     # S3       (httpfs + MinIO)
> dotnet run --project samples/TieredStorage -f net10.0 -- gcs    # GCS      (TYPE gcs + gcs:// through MinIO)
> dotnet run --project samples/TieredStorage -f net10.0 -- azure  # Azure    (azure extension + Azurite)
> ```
> The remote modes target MinIO / Azurite by default. Override `TIER_S3_*`, `TIER_GCS_*`, or `TIER_AZURE_*`
> to point at real S3, Google Cloud Storage, or Azure.

**See the two tiers for yourself.** After a run, the hot rows are `BASE TABLE`s in the `.duckdb` file and the
cold rows are hive-partitioned Parquet in the archive; the generated `*_tiered` views union them. Inspect each
store directly with the [DuckDB CLI](https://duckdb.org/docs/stable/clients/cli/overview) (local mode shown —
no S3 credentials needed):

```bash
# Hot: rows physically in the DuckDB file, plus the watermark that splits hot from cold.
duckdb tiered_sample.duckdb -c "SELECT count(*) FROM Records; SELECT * FROM __duckdb_tier_control;"

# Cold: the Parquet the archive actually wrote (S3 mode: mc ls --recursive local/tier).
ls -R tiered_sample_archive/records/Records

# The view is exactly hot + cold — count all three side by side:
duckdb tiered_sample.duckdb -c "
SELECT (SELECT count(*) FROM Records)                                     AS hot_duckdb,
       (SELECT count(*) FROM read_parquet('tiered_sample_archive/records/Records/**/*.parquet',
                                          hive_partitioning = true))       AS cold_parquet,
       (SELECT count(*) FROM Records_tiered)                              AS union_view;"
#  hot_duckdb + cold_parquet == union_view   (e.g. 13 + 6 == 19)
```

`EXPLAIN SELECT * FROM Records_tiered` makes the union structural: a `UNION` of a `SEQ_SCAN` on the hot
`Records` table beside a `READ_PARQUET` over the archive. (In local mode the sample runs a retention purge at
the end, so some archived partitions are already gone when you look — `hot + cold == union` still holds, with
fewer cold rows; remote modes skip the purge, so you see the full archive.)

**Cold storage on S3, Google Cloud Storage, and Azure.** Point `archivePath` at an object-store URL — `s3://`,
`gcs://`/`gs://`, `r2://` (all via DuckDB's `httpfs` extension), or `az://`/`azure://`/`abfss://` (via the
separate `azure` extension) — and DuckDB reads and writes the archive there directly. Hot data stays in the
local file, cold data on cheap durable storage, one set of views over both. S3 uses a `TYPE s3` secret; GCS uses
a `TYPE gcs` secret with GCS interoperability (HMAC) credentials; Azure uses the `azure` extension and an
Azure-typed secret.

- **`ArchiveTierAsync` works against S3, GCS, and Azure as on local disk.** The sample verifies S3 and the GCS
  URL/secret path against MinIO and Azure against Azurite. MinIO is not a Google Cloud emulator, so use a real
  GCS bucket to validate Google IAM/HMAC and service-specific behavior before production.
- **The S3 failure matrix is reusable against MinIO and real AWS.** Run `scripts/test-tiered-storage-s3.sh` for
  MinIO. Setting `DUCKDB_AWS_S3_TEST_BUCKET` (plus optional prefix/region or paired explicit credentials) runs the
  same first-archive, no-op, restart, failure/retry, reconciliation, and schema-evolution scenarios against a
  unique disposable AWS prefix.
- **Immutable retention publication works on local and remote archives.** It creates and verifies a replacement
  generation, atomically switches the exact active catalogue/views, and leaves the obsolete generation untouched.
  `PurgeArchiveOlderThan` still throws for remote archives. Delete old objects only after generation cleanup inventory
  and separate application authorisation; do not apply blind upload-age expiry to an active archive prefix.

Full guide: [Cold storage on S3 and GCS](docs/TIERED-STORAGE.md#6-cold-storage-on-s3-google-cloud-storage-and-other-object-stores);
the sample above runs the GCS path with `-- gcs`.

**Child view guard (advanced).** In an aggregate, a child row is shown as hot only when its root is on the hot
side of the boundary — a semijoin that keeps reports correct even in the brief window if an archive process
dies between writing Parquet and deleting the hot rows. For deep aggregates where that per-query guard costs
more than it's worth, opt out with `.WithoutHotChildFilter()`; child views become a plain `SELECT * FROM child`,
and the next `ArchiveTierAsync` still self-heals any transient double-count.

```csharp
modelBuilder.ToTieredStore<Record>(i => i.EffectiveAt, "/var/data/archive/records", TierGranularity.Month)
    .WithoutHotChildFilter()                        // trade the crash-window guard for faster child reads
    .WithReadModel<RecordHistory>()
    .Including<RecordPart>(i => i.Parts, part => part.WithReadModel<RecordPartReport>());
```

### Bulk insert

For high-throughput loading, `BulkInsert` / `BulkInsertAsync` append rows directly through DuckDB's columnar `Appender` — much faster than `SaveChanges` for large batches. It is a deliberate raw fast path: it bypasses the change tracker, concurrency checks, and EF command interceptors, and the target table must already exist. The provider still emits one structured start/completion/failure diagnostic for the overall operation.

On native DuckDB, database-generated keys work on this path. When a generated primary key (or any `UseAutoIncrement()` property) still holds its default value, `BulkInsert` reserves values from the column's default, such as its sequence or `uuid()`, in chunks of 8,192 rows and writes them onto the entities before appending. After the call, the supplied entities carry their keys, so a dimension load can feed the fact load that references it. Keys you set yourself are kept. Other columns must be given a value, and reserved sequence values are not returned if the transaction rolls back. The Quack profile reserves keys the same way, evaluating the default on the server. DuckLake has no sequences or column defaults, so on DuckLake configure keys with `UseHiLo()`, which `BulkInsert` also uses, or supply every key yourself.

```csharp
using DuckDB.EFCoreProvider.Extensions;

using var context = new TelemetryContext();
context.Database.EnsureCreated();

var rows = Enumerable.Range(1, 100_000)
    .Select(i => new Measurement { Id = i, Sensor = $"s{i % 10}", Value = i * 0.5 })
    .ToList();

var inserted = context.BulkInsert(rows);
// or: var inserted = await context.BulkInsertAsync(rows);

// With a generated key (modelBuilder.Entity<Product>().Property(p => p.Id).UseAutoIncrement()):
var products = names.Select(name => new Product { Name = name }).ToList();
context.BulkInsert(products);                       // each product.Id is now set
context.BulkInsert(sales.Select(s => new Sale { ProductId = products[s.ProductIndex].Id, Quantity = s.Quantity }));
```

### Upsert

`Upsert` and the default `UpsertAsync` overload insert the supplied entities and update any whose primary key
already exists. `UpsertAsync` also has an overload that accepts a typed conflict-target selector. The selector
must match a primary key, alternate key, or unique index and may contain one property or a composite shape such
as `entity => new { entity.TenantId, entity.ExternalId }`.

Each batch is staged into a temporary table with DuckDB's appender API, then merged into the target table with
a set-based `INSERT ... ON CONFLICT (key) DO UPDATE` or DuckLake `MERGE`. This replaces the usual
read-then-insert-or-update pattern: it removes the existence-check operation and batches the writes, running
roughly an order of magnitude faster in local measurements. All staged non-key and non-conflict columns are
overwritten from the supplied values; an entity with no updateable columns does nothing on conflict.

By default, Upsert chooses the largest row chunk that stays within a 100,000 staged-cell budget. For example,
an insert shape containing four mapped columns uses chunks of up to 25,000 rows. This avoids repeatedly applying
small conflict statements against a growing target index while bounding wide-entity staging. Pass a smaller
`batchSize` explicitly when lower per-statement work or smaller individual statements are more important than
maximum throughput.

```csharp
using DuckDB.EFCoreProvider.Extensions;

using var context = new TelemetryContext();

var rows = new[]
{
    new Measurement { Id = 1, Sensor = "s1", Value = 1.5 }, // updated if Id 1 exists
    new Measurement { Id = 2, Sensor = "s2", Value = 2.5 }, // inserted if Id 2 is new
};

var processed = context.Upsert(rows);
// or: var processed = await context.UpsertAsync(rows);
// batch size is configurable: context.Upsert(rows, batchSize: 200);
```

For a model with a sequence-generated `Id` primary key and a unique `ExternalId`, select the external key:

```csharp
var processed = await context.UpsertAsync(
    events,
    entity => entity.ExternalId,
    cancellationToken: cancellationToken);
```

The alternate-target overload omits sequence-, default-, and auto-increment-backed `ValueGenerated.OnAdd`
columns from staging and insert SQL, so DuckDB applies their defaults for new rows. Existing primary keys are
preserved during conflict updates. After each batch, the stored values of those generated columns are read back
into the supplied entities by matching each staged row to its stored row on the conflict target, so inserted
rows receive their new surrogate keys and updated rows receive their existing ones. This makes a natural-key
dimension upsert usable as the key lookup for the fact load that follows:

```csharp
await context.UpsertAsync(customers, customer => customer.Code);
var customerIds = customers.ToDictionary(customer => customer.Code, customer => customer.Id);

var orders = rawOrders.Select(o => new Order { CustomerId = customerIds[o.CustomerCode], Amount = o.Amount });
await context.BulkInsertAsync(orders);
```

Read-back costs one extra join of each staged batch against the target table, and only runs when the conflict
target is not the primary key and the entity has generated columns. A row whose conflict target contains `NULL`
matches no stored row under SQL semantics, so its entity keeps the values it was supplied with.

By default the conflict target must be backed by a declared primary key, alternate key, or unique index. On native
DuckDB that unique constraint is an in-memory ART index whose per-row write cost and memory footprint grow with
table size under sustained ingest. When the model does not declare a physical unique constraint for the matching
properties, opt into a logical-key merge instead:

```csharp
var processed = await context.UpsertAsync(
    events,
    entity => entity.ExternalId,
    DuckDBUpsertMatchMode.LogicalKeyMerge,
    cancellationToken: cancellationToken);
```

`LogicalKeyMerge` executes a set-based `MERGE INTO` that joins each staged batch against the target table, so no
ART index is maintained for the matching properties. Uniqueness becomes a logical contract: each staged batch
fails before mutation when one staged key matches multiple existing rows (the same protection DuckLake applies),
but the engine does not arbitrate concurrent inserts of the same new key. Because every batch scans the target,
prefer the default unique-target mode for small, frequent upserts against very large tables; prefer
`LogicalKeyMerge` for sustained batch ingest where index maintenance dominates. When the selected properties are
backed by a physical unique constraint, `LogicalKeyMerge` still merges but skips the per-batch uniqueness
validation because the engine enforces it.

When the input contains the same conflict-target value more than once, the last occurrence in input order wins,
matching what sequential per-row upserts would produce. Key-only shapes with no updateable columns keep the first
inserted row per key instead. When the caller already guarantees that conflict-target values are distinct across
the complete input, pass `DuckDBUpsertInputMode.DistinctConflictTargets` to bypass the staging window used for
that deterministic deduplication:

```csharp
var processed = await context.UpsertAsync(
    DuckDBUpsertInputMode.DistinctConflictTargets,
    events,
    entity => entity.ExternalId,
    cancellationToken: cancellationToken);
```

The provider does not validate this input guarantee. Use the default overload whenever duplicates are possible.
Each staged batch is applied separately, so wrap the call in an explicit database transaction if the whole input
must commit atomically.

DuckLake keys and unique indexes are logical metadata rather than physical constraints. Its `MERGE` path uses an
atomic set-based guard and fails before mutating a batch when any staged conflict-target value matches multiple
existing rows. This protects against silently updating several corrupt/duplicate target rows, but it cannot
arbitrate concurrent inserts of the same new logical key; applications with multiple writers must still provide
their own uniqueness guarantee.

Like `BulkInsert`, this is a raw fast path: it bypasses the change tracker, EF optimistic-concurrency checks, and EF
command interceptors and does not support shadow or database-computed columns. The default PK-target overload
still requires supplied primary-key values. Structured provider diagnostics cover the complete upsert rather than
every staging command.

### JSON, owned JSON, and arrays

DuckDB JSON columns can be mapped to `string`, `JsonDocument`, or `JsonElement`. EF Core owned JSON documents can be mapped through `ToJson()`, and CLR arrays/lists map to DuckDB array types. Partial updates inside owned JSON documents are rejected; use whole-column JSON writes for updates.

Nested lists such as `int[][]` and `List<List<string>>` map to native nested `LIST` columns, and dictionaries map to
native `MAP(K, V)` columns. Queries can index into inner lists and use a dictionary's indexer, `ContainsKey` and
`Count`. See the [type-mapping guide](docs/TYPE-MAPPINGS.md#map-columns) for the supported key and value types.

```csharp
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

public class EventRecord
{
    public int Id { get; set; }
    public JsonDocument? Payload { get; set; }
    public List<int> Scores { get; set; } = [];
    public int[][] Matrix { get; set; } = [];                  // INTEGER[][]
    public Dictionary<string, string?> Labels { get; set; } = []; // MAP(VARCHAR, VARCHAR)
    public EventDetails Details { get; set; } = new();
}

public class EventDetails
{
    public string? Source { get; set; }
    public string[] Tags { get; set; } = [];
}

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<EventRecord>(entity =>
    {
        entity.Property(e => e.Payload).HasColumnType("JSON");
        entity.Property(e => e.Scores).HasColumnType("INTEGER[]");
        entity.OwnsOne(e => e.Details, owned => owned.ToJson());
    });
}
```

### Subtotals with ROLLUP, CUBE, and GROUPING SETS

`GroupByRollup`, `GroupByCube`, and `GroupByGroupingSets` (namespace `DuckDB.EFCoreProvider.Extensions`)
work like `GroupBy` but also return subtotal groups, translating to DuckDB's `GROUP BY ROLLUP`, `CUBE`, and
`GROUPING SETS`. They suit star-schema reporting, where a fact table is grouped by dimension attributes reached
through navigations.

```csharp
using DuckDB.EFCoreProvider.Extensions;
using DuckDB.EFCoreProvider.Extensions.DbFunctionsExtensions;

// Detail rows per region and category, a subtotal per region, and a grand total.
var report = await db.Sales
    .GroupByRollup(s => new { s.Store.Region, s.Product.Category })
    .Select(g => new
    {
        g.Key.Region,
        g.Key.Category,
        Revenue = g.Sum(s => s.Amount),
        Level = EF.Functions.Grouping(g.Key.Region, g.Key.Category) // 0 detail, 1 region, 3 total
    })
    .ToListAsync();

// Only the listed sets: per region, per year, and the grand total.
var bySet = await db.Sales
    .GroupByGroupingSets(
        s => new { s.Store.Region, Year = (int?)s.Year },
        k => k.Region,
        k => k.Year,
        k => new { })
    .Select(g => new { g.Key.Region, g.Key.Year, Revenue = g.Sum(s => s.Amount) })
    .ToListAsync();
```

Key members are NULL in subtotal rows, so any value-type member that is rolled up must be nullable
(`Year = (int?)s.Year`); the operators reject a non-nullable one when the query is built. Use
`EF.Functions.Grouping(...)` to tell a subtotal from a genuine NULL key value. Key members must be distinct
scalar values (nested anonymous members and repeated columns are rejected), and only the key and aggregates
can be projected: querying a group's elements (`g.ToList()`,
`g.First()`) is rejected, because subtotal rows do not correspond to source rows by key. `Where` on a
group becomes `HAVING`, and ordering, paging and parameters compose as with `GroupBy`. The same SQL runs on
native DuckDB and DuckLake.

### Latest row per group with QUALIFY

`QualifyRowNumber`, `QualifyRank`, and `QualifyDenseRank` (namespace `DuckDB.EFCoreProvider.Extensions`)
filter an ordered query by a ranking window function, translating to DuckDB's `QUALIFY`. The query's
`OrderBy`/`ThenBy` becomes the window ordering, the first lambda is the partition, and the second lambda filters
on the rank.

```csharp
using DuckDB.EFCoreProvider.Extensions;

// The latest order for each customer.
var latest = await db.Orders
    .OrderByDescending(o => o.PlacedAt)
    .QualifyRowNumber(o => o.CustomerId, n => n == 1)
    .ToListAsync();

// The top three products per region and year, keeping ties.
var top = await db.Sales
    .OrderByDescending(s => s.Amount)
    .QualifyRank(s => new { s.Store.Region, s.Year }, rank => rank <= 3)
    .ToListAsync();
```

An ordering is required, because ranking an unordered partition is not deterministic. Partition and ordering
keys must be scalar values (an anonymous type combines several, and `new { }` ranks all rows as one partition), so
an entity or owned type is rejected. The rank predicate must use the rank, for example `n => n == 1`.
`Take`, `Skip` or `Distinct` before the operator are applied first, and further `Where`, `OrderBy`,
`Select` and paging after it compose as usual.

### Nearest-match joins with ASOF

`AsOfJoin` and `LeftAsOfJoin` match each outer row with the nearest inner row by an ordering key, translating to
DuckDB's `ASOF JOIN`. The condition combines any number of equalities, up to six, with exactly one inequality,
each comparing an outer value with an inner value. With `>=` DuckDB picks the latest inner row at or before the
outer value.

```csharp
using DuckDB.EFCoreProvider.Extensions;

// The price in force at each trade.
var priced = await db.Trades
    .AsOfJoin(
        db.Prices,
        (trade, price) => trade.Symbol == price.Symbol && trade.At >= price.At,
        (trade, price) => new { trade.Id, trade.Quantity, price.Value })
    .ToListAsync();

// Keep trades that have no earlier price; price is null for those.
var all = await db.Trades
    .LeftAsOfJoin(
        db.Prices,
        (trade, price) => trade.Symbol == price.Symbol && trade.At >= price.At,
        (trade, price) => new { trade.Id, Value = (decimal?)price!.Value })
    .ToListAsync();
```

`AsOfJoin` drops outer rows without a match, like an inner join; `LeftAsOfJoin` keeps them. Each compared value
must be a scalar, and an unsupported condition (no inequality, two inequalities, `||`, or a comparison that uses
only one side) is rejected when the operator is called. The same SQL runs on native DuckDB and DuckLake.

### Spatial queries

Spatial support lives in the separate `DuckDB.EFCoreProvider.NTS` project and assembly. Reference that
project/assembly to enable it. It enables the DuckDB spatial extension and maps NetTopologySuite geometry
members/methods into DuckDB spatial SQL.
Geometry is stored in DuckDB's native `GEOMETRY` column type; WKT text is used only as the wire format
to and from the driver (reads project `ST_AsWKT(...)`, writes wrap `ST_GeomFromText(...)`), because
DuckDB.NET cannot yet read the native binary geometry type directly.

```csharp
using DuckDB.EFCoreProvider.NTS.Extensions;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;

builder.Services.AddDbContext<SpatialContext>(options =>
    options.UseDuckDB(
        "Data Source=spatial.duckdb",
        duckdb => duckdb.UseNetTopologySuite()));

public class Site
{
    public int Id { get; set; }
    public Point Location { get; set; } = null!;
}
```

### Memory limit, threads, and file search path

By default DuckDB sizes its buffer manager to **80% of physical RAM**. To cap that — useful when DuckDB shares
a host with other services — set `MemoryLimit`. Use `Threads` to bound the threads DuckDB makes available for
parallel query execution. To resolve relative file paths (for example in `[FromParquet]`) against a base directory
rather than the process working directory, set `FileSearchPath`. All are applied as DuckDB settings when each
connection opens:

```csharp
builder.Services.AddDbContext<ReportingContext>(options =>
    options.UseDuckDB(
        "Data Source=app.duckdb",
        duckdb => duckdb
            .MemoryLimit("4GB")                  // also accepts e.g. "512MB", "75%"
            .Threads(4)                          // positive global DuckDB thread count
            .FileSearchPath("/data,/data/archive")));  // one or more comma-separated directories
```

When not configured, DuckDB's defaults are left untouched. Both `memory_limit` and `threads` are global settings
for a DuckDB database instance: contexts sharing one instance cannot maintain independent values, and a later
connection can change the setting for that instance. DuckDB spills larger-than-memory intermediates to
its temp directory, so a lower memory limit trades memory for more disk spilling on big analytical queries
rather than failing. (For an in-memory database — `Data Source=:memory:` — spilling requires a
`temp_directory`, which DuckDB does not set automatically.)

For the relationship between concurrent `DbContext` instances, a continuous bulk writer, and the shared thread
budget, see the [native DuckDB concurrency guide](docs/NATIVE-DUCKDB-CONCURRENCY.md).

### Errors inside a transaction

A failed statement aborts the whole DuckDB transaction, and DuckDB has no savepoints. If you catch an error such as a
constraint violation inside your own transaction, the changes made before it are lost too. DuckDB itself answers a
later `COMMIT` with success and rolls back. The provider checks first, so `Commit()` and `CommitAsync()` throw a
`DuckDBException` (`Current transaction is aborted`) instead. Roll back or dispose the transaction, then run the whole
unit of work again.

DuckDB 1.5 keeps the transaction after errors found before a statement runs, such as a missing table; DuckDB 2.0 aborts
it after any error. A `COMMIT` sent as SQL, or a transaction committed on the driver's own `DbTransaction` without EF
Core, is not checked.

### Retry write-write conflicts

DuckDB uses optimistic concurrency control. When two transactions change the same row or catalog entry, the later
one fails with a conflict instead of waiting, and the failed transaction has applied nothing. Opt in to a retrying
execution strategy to run the whole operation again:

```csharp
options.UseDuckDB("Data Source=app.db", duckdb => duckdb.EnableRetryOnFailure());

// Or bound the retries.
options.UseDuckDB("Data Source=app.db", duckdb => duckdb.EnableRetryOnFailure(
    maxRetryCount: 3,
    maxRetryDelay: TimeSpan.FromSeconds(2)));

// DuckLake catalog commit conflicts are retried too.
options.UseDuckLake(metadataPath, duckLake => duckLake.DataPath(dataPath),
    duckdb => duckdb.EnableRetryOnFailure());
```

Only DuckDB and DuckLake write-write conflicts are retried. Constraint violations, aborted transactions, and every
other error fail immediately. As with any retrying EF Core strategy, an explicit transaction must run inside the
strategy so the whole transaction can be replayed:

```csharp
var strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async () =>
{
    db.ChangeTracker.Clear();
    await using var transaction = await db.Database.BeginTransactionAsync();
    // Read, change, and SaveChangesAsync here.
    await transaction.CommitAsync();
});
```

`BulkInsert` and `Upsert` called outside a transaction are retried too. Each attempt runs in a provider-owned
transaction, so the whole call, including every `Upsert` batch, commits or rolls back as one unit, and an input that
can only be enumerated once is buffered so a replay sees the same entities. Inside a caller's transaction they run
once, and the caller's strategy replays that transaction instead. Inside a caller's strategy delegate without a
transaction, each call commits in its own transaction and the caller's strategy replays the delegate. Without
`EnableRetryOnFailure()`, neither call starts a transaction, as before. Because a retried call is one transaction, a very large load holds its rows until
it commits and buffers a streamed input in memory; split such a load into several calls, or run it in a context
without retries, when that matters more than automatic replay.

A write-write conflict surfaces as a `DbUpdateException` (or, from `BulkInsert` and `Upsert`, a `DuckDBException`),
not a `DbUpdateConcurrencyException`. To classify one without retrying, call `IsWriteConflict()`:

```csharp
catch (Exception exception) when (exception.IsWriteConflict())
{
    // Re-read and replay the unit of work, or report the conflict.
}
```

A DuckLake commit message set with `SetCommitMessageAsync` belongs
to a caller transaction, so start that transaction inside the strategy too.

DuckDB 1.5.6 does not report a conflict for `UPDATE ... RETURNING` on a table with a primary key, so the provider
sends tracked `SaveChanges` updates as plain `UPDATE` statements, which do. Rows affected come from the statement,
and store-generated values are read back with a separate query in the same transaction. Deletes never conflict in
DuckDB: a delete that overlaps an update wins. See the
[native DuckDB concurrency guide](docs/NATIVE-DUCKDB-CONCURRENCY.md#readwrite-visibility-and-conflicts).

## Compatibility

The shared source builds for EF Core 10.0.16 on `net10.0` and EF Core 11.0.1 on `net11.0`. Both package families are stable releases. The existing package names retain EF10 on both .NET 10 and .NET 11; opt into EF11 with `DuckDB.EFCoreProvider.EF11` (and `DuckDB.EFCoreProvider.EF11.NTS` for spatial support). See [shared development and package selection](docs/EF10-EF11-SUPPORT.md). DuckDB is an embedded analytical database, so some relational features differ from server databases. Unsupported DuckDB features should fail clearly or be documented as provider limitations.

For the full feature support matrix, the DuckDB engine limitations, and the roadmap, see
[docs/CAPABILITY-MAP.md](docs/CAPABILITY-MAP.md). For the `dotnet ef` migrations workflow and its
DuckDB-specific details, see the [migrations guide](docs/MIGRATIONS.md). See also
[CHANGELOG.md](CHANGELOG.md) for release history, [VERSIONING.md](VERSIONING.md) for the
versioning / breaking-change policy, and [SECURITY.md](SECURITY.md) for vulnerability reporting.
The [type-mapping guide](docs/TYPE-MAPPINGS.md) distinguishes EF entity-property mappings from the broader raw
DuckDB.NET reader value surface.

### NativeAOT

Applications published with `PublishAot` can use the provider on native DuckDB and DuckLake, with EF Core's compiled
model and precompiled queries:

```bash
dotnet ef dbcontext optimize --precompile-queries --nativeaot
```

Add `Microsoft.EntityFrameworkCore.GeneratedInterceptors` to the project's `InterceptorsNamespaces`, as EF Core's
NativeAOT guide describes. The test suite publishes a NativeAOT consumer for each profile and runs `SaveChanges`,
`Include`, local-list `Contains`, LIST predicates, `GroupBy`, `ExecuteUpdate`, `FromSql`, `BulkInsert` and `Upsert`
against it, with `DECIMAL`, timestamp, `TIMETZ`, `TimeSpan`, `char`, `BLOB`, `VARCHAR[]` and `BLOB[]` columns.

Limits under NativeAOT:

- LIST columns of value-type elements, such as `int[]` or `List<Guid>`, and MAP columns can be written and used in
  query predicates and parameters, but not read into entities or projections. DuckDB.NET creates the CLR
  collection for these values with runtime generic instantiation, which NativeAOT cannot do. Lists of `string` and
  `byte[]` read normally.
- `EnsureCreated()` needs the design-time model, so create the schema from a migrations script or from
  `dotnet ef dbcontext script` instead.
- A list property's collection type must be an array or a list type with a public parameterless constructor.
- EF Core has NativeAOT gaps of its own, found with EF Core 10.0.10 and reproduced with SQLite where noted. Run
  `dbcontext optimize` for one context type per project, because query precompilation fails on queries of
  another context type. Use `PropertyAccessMode.Property` if the model has primitive collections, because the
  generated backing-field accessors for them fail at run time. Enum properties fail when read, and
  `SqlQuery<T>` fails during query precompilation; SQLite shows both.

## Performance

DuckDB is a columnar analytical engine, which shapes performance:

- **Analytical reads** align with DuckDB's columnar execution model.
- **Bulk loading** via `BulkInsert` / `BulkInsertAsync` (the DuckDB `Appender`) is roughly **two orders of
  magnitude faster** than looping `SaveChanges` (~1M rows/s vs ~6–8k rows/s in local measurements). Use it
  for ETL and large batches.
- **High-frequency small `SaveChanges` writes are slow** — DuckDB is not optimised for many single-row
  `INSERT` statements. This is inherent to the engine, not the provider.

### Faster `SaveChanges` inserts, updates, and deletes

DuckDB is a columnar engine, so the default one-statement-per-row path that EF Core uses for `SaveChanges` is
slow for inserts, updates, and deletes. Three independent, opt-in options merge consecutive operations within
a save into a single multi-row statement:

```csharp
options.UseDuckDB(
    "Data Source=app.duckdb",
    duckdb => duckdb
        .EnableBulkInsertBatching()   // INSERT INTO t (..) VALUES (..),(..),..
        .EnableBulkUpdateBatching()   // UPDATE t SET .. FROM (VALUES (..),(..)) ..
        .EnableBulkDeleteBatching()); // DELETE FROM t WHERE key IN (..)
```

- **Several times faster** in local measurements (all while **keeping change tracking and
  store-generated values**, which `BulkInsert` limits to keys):
  - inserts ~120k rows/s (vs ~12k),
  - updates ~40k rows/s (vs ~9k),
  - deletes ~34k rows/s (vs ~9k) — delete batching is especially effective for **orphan cleanup** and
    **child-collection replacement**, which issue one delete per orphaned row by default.
- **All disabled by default**, and independent (enable any combination). When enabled, each merged run is
  **atomic**: if any row in the run fails, none of the rows in that run are applied, even when `SaveChanges`
  runs without an enclosing transaction. This differs from EF Core's default behaviour (where a failed save
  without a transaction can leave earlier rows applied), which is why it is opt-in. Under EF Core's default
  `AutoTransactionBehaviour.WhenNeeded`, multi-row saves are already transactional, so most applications see no
  behavioural difference.
- **Update and delete batching apply only to safe operations** — those whose `WHERE` clause is the primary
  key (and, for updates, which read no database-computed values back). Operations that use **concurrency
  tokens** (or, for updates, **computed columns**) automatically fall back to the standard per-row path, so
  their concurrency-detection and value-propagation behaviour is unchanged.
- **Merged updates and deletes still report missing rows.** Each merged run is preceded by a count of its keys
  that match exactly one row. If a row was deleted by someone else, or, on DuckLake, which does not enforce keys,
  a key matches more than one row, `SaveChanges` throws `DbUpdateConcurrencyException` before the run changes
  anything. The count costs one extra query per run. On the Quack profile, which runs one statement per command,
  updates and deletes keep the per-row path.
- Tune the merge size with the standard `MaxBatchSize` option. The default of 100 is based on local benchmark
  results; very large batches regress.
- For pure bulk inserts that do not need change tracking or generated values other than keys, `BulkInsert`
  (below) is faster still.

### When to use `BulkInsert` (batch size)

`SaveChanges` costs ~87 µs per row in local measurements because each row is a round-trip. `BulkInsert` has a
small fixed per-call cost (~200 µs once warm) and substantially lower incremental row cost:

| Batch size | Recommendation |
|---|---|
| **< ~5 rows** | Either is fine; prefer `SaveChanges` (you keep change tracking, generated keys, concurrency). |
| **≥ ~10 rows** | Use `BulkInsert` — already several× faster, and the gap grows with size. |
| **hundreds → millions** | Use `BulkInsert` in a single call (it streams internally; chunk only to bound memory). |

Rough throughput: `BulkInsert` ≈ 1M rows/s; `SaveChanges` ≈ 6–8k rows/s. Use a single `BulkInsert` call rather
than repeated `SaveChanges` calls for bulk loads. A BenchmarkDotNet project lives in `test/DuckDB.EFCoreProvider.Benchmarks`; see
[docs/PERFORMANCE.md](docs/PERFORMANCE.md) for full results, the crossover table, methodology, and guidance.

## Diagnostics and logging

Normal queries, `SaveChanges`, connections, transactions, and migrations use EF Core's standard logging,
`DiagnosticSource`, and interceptor pipeline. Provider-owned raw operations additionally publish stable
`DuckDBEventId` start/completion/failure events for:

- `BulkInsert` and `Upsert`;
- Parquet export;
- tiered archive, bootstrap, reconciliation, restore, retention, recovery, and purge operations;
- configured DuckDB extension loading and DuckLake catalogue attachment.

No DuckDB-specific logger interface is required. Use the normal EF Core configuration:

```csharp
using DuckDB.EFCoreProvider.Diagnostics;
using Microsoft.Extensions.Logging;

options.UseDuckDB("Data Source=analytics.duckdb")
    .LogTo(
        Console.WriteLine,
        new[]
        {
            DuckDBEventId.BulkInsertCompleted,
            DuckDBEventId.TieredStorageOperationFailed,
        },
        LogLevel.Information);
```

For structured consumption, use the `LogTo` overload receiving `EventData` or subscribe to EF Core's
`DiagnosticListener`, then cast provider events to `DuckDBOperationEventData`. Its payload exposes the operation,
non-secret target, duration, optional affected-row count, exception, and `DbContext`. Raw paths intentionally remain
outside `DbCommandInterceptor`; the provider emits bounded lifecycle events instead of every internal SQL statement.

## Testing

The repository includes EF Core relational specification coverage plus DuckDB-specific write-provider tests. Use the test-suite script for repeatable local and CI runs:

```bash
scripts/test-suite.sh write-critical
scripts/test-suite.sh write-broad
scripts/test-suite.sh migrations
scripts/test-suite.sh updates
scripts/test-suite.sh all
scripts/test-suite.sh full-project
```

`write-critical` is the minimum gate for write-provider changes. It covers SQL generation, `RETURNING`, generated keys, optimistic concurrency, generated-key migrations, model validation, and read-only existence checks.

`all` is the complete production write-provider gate. `full-project` runs the whole functional test project, including the EF Core specification tests; unsupported cases are skipped with a recorded reason. CI runs `all` first and then `full-project` on both target frameworks, so both must stay green.

## Troubleshooting and FAQ

**`IOException` / "Could not set lock on file" / "database is locked".** DuckDB is **single-writer**: only one process can open a file database for writing at a time. Close other writers (including an open DuckDB CLI, a second app instance, or a held-open connection) before writing or running migrations. Multiple **readers** are fine with `Access Mode=READ_ONLY`.

**My in-memory data disappeared.** `Data Source=:memory:` lives only while its connection is open, and EF Core opens/closes connections per operation. Use a file database, or call `context.Database.OpenConnection()` to keep one connection open for the lifetime you need. See [Configuration and connection strings](#configuration-and-connection-strings).

**My `[FromParquet]` / `[FromCsv]` relative path isn't found.** Relative paths resolve against the process working directory by default. Set a base directory with `.FileSearchPath("/data")`, or use absolute paths. See [Query Parquet, CSV, and JSON files](#query-parquet-csv-and-json-files).

**`SaveChanges` is slow for many rows.** That is inherent to DuckDB's columnar engine, not the provider. Turn on `.EnableBulkInsertBatching()` (and the update/delete equivalents) to keep change tracking while merging writes, or use `BulkInsert` / `Upsert` for raw throughput. See [Performance](#performance).

**`UseDuckDB` / `BulkInsert` / `UseAutoIncrement` not found.** Add `using DuckDB.EFCoreProvider.Extensions;`.

**`BulkInsert` or `Upsert` throws about a missing key or column.** Both are raw fast paths that bypass change tracking. On native DuckDB and Quack, `BulkInsert` reserves generated primary keys from their column default and writes them back; on DuckLake it assigns `UseHiLo()` keys and otherwise requires supplied keys. PK-targeted `Upsert` requires supplied primary-key values (configure the key as `ValueGeneratedNever()`). For a sequence-generated primary key, use the alternate-target `UpsertAsync` overload with a declared alternate key or unique index; it reads the stored generated values back into the supplied entities. Ensure the target table already exists. See [Bulk insert](#bulk-insert) and [Upsert](#upsert).

**Migrations.** For the `dotnet ef` workflow, generated keys, and the DuckDB-specific `ALTER TABLE`/index limitations, see the [migrations guide](docs/MIGRATIONS.md).

**A LINQ query throws a "could not be translated" error.** DuckDB is analytical and a few relational constructs differ from server databases. Check the [capability map](docs/CAPABILITY-MAP.md); as a workaround, materialise earlier (e.g. `AsEnumerable()`) or use a raw SQL query.

## Operations and support

This is a community open-source project, maintained on a best-effort basis. It is **not** affiliated with, or supported by, Microsoft, the .NET Foundation, or the DuckDB project, and it does **not** come with a commercial support contract or SLA.

Operational implications:

- **Support is best-effort.** Issues and pull requests are handled as maintainer time allows. There is no guaranteed response or resolution time.
- **Bus factor is low.** Day-to-day maintenance currently rests with a small number of contributors. If you depend on this provider in production, plan accordingly: pin versions, vendor or fork if you need guarantees, and budget for the possibility of maintaining patches yourself.
- **Versioning.** The package follows semantic versioning. Breaking changes will be reserved for major version bumps where practical; review the release notes before upgrading.
- **Production fit.** DuckDB is an embedded, single-writer analytical (OLAP) database. This provider is intended for analytics, reporting, embedded or edge stores, and Parquet-backed querying. It is **not** a replacement for a server database in high-concurrency, multi-writer OLTP scenarios. See [Compatibility](#compatibility).

Contributions are welcome. If your organisation relies on this provider, contributing fixes, tests, and review is the most effective way to keep it healthy.

## Acknowledgments

This project began as a fork of [**DuckDB.EFCore**](https://github.com/denis-ivanov/DuckDB.EFCore) by [**Denis Ivanov**](https://github.com/denis-ivanov). It is distributed under the same MIT licence; the original copyright notice is retained in [**LICENSE**](https://www.nuget.org/packages/DuckDB.EFCoreProvider.NTS).

This provider is built on top of the [DuckDB.NET](https://github.com/Giorgi/DuckDB.NET) ADO.NET provider.
