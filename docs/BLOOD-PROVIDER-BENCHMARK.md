# Comparison with DuckDB.BloodProvider

Date: 31 December 2026

[DuckDB.BloodProvider](https://github.com/skuirrels/DuckDB.BloodProvider) offers similar features to this provider for
the Blood programming language, which compiles to native code. This page compares the two for time, memory allocated
and peak process memory.

## Result

With both on DuckDB 2.0.1, neither provider is faster at everything:

- This provider is faster at `BulkInsert` (1.3 to 1.6 times) and at batched updates (1.2 times).
- BloodProvider is faster at large reads (2.2 to 3.4 times), batched inserts (1.4 times) and cold start (14 times).
- Unbatched saves, single-row lookups, upserts and aggregation are within about 6% of each other, which this
  benchmark cannot separate from noise.
- BloodProvider's peak memory is lower in every workload except `BulkInsert`.

**DuckDB 2.0.1 is not the version that this provider ships.** BloodProvider at the tested commit cannot load on DuckDB
1.5: it links `duckdb_create_timestamp_tz_ns`, which 1.5.6 does not have. The common version was therefore 2.0.1. See
[the shipped version](#duckdb-156-the-shipped-version) for this provider's figures on DuckDB 1.5.6.

## Like for like on DuckDB 2.0.1

Medians; lower is better. Each cell shows this provider, then BloodProvider. Time is per operation.

| Workload | Time (ms) | Allocated (MiB) | Peak process memory (MiB) |
|---|---:|---:|---:|
| Idle, database open | n/a | n/a | 119 / **31** |
| `BulkInsert`, 100,000 rows | **22.1** / 29.6 | 0.01 / 0.00 | **172** / 228 |
| `BulkInsert`, including building the rows | **33.4** / 52.2 | **11.4** / 138.9 | **208** / 236 |
| Insert 1,000 rows, batched | 17.6 / **12.5** | 5.0 / **2.5** | 157 / **48** |
| Update 1,000 rows, batched | **22.5** / 28.1 | 4.2 / **3.5** | 185 / **75** |
| Insert 1,000 rows, unbatched | 127 / 134 | 7.4 / **3.4** | 150 / **43** |
| Update 1,000 rows, unbatched | 188 / 194 | 6.5 / **3.9** | 156 / **47** |
| Read 100,000 rows | 27.9 / **8.3** | **27.9** / 32.1 | 189 / **55** |
| Filtered read, 25,000 rows | 6.3 / **2.8** | **7.0** / 8.0 | 176 / **49** |
| Single-row lookup | 0.257 / 0.256 | 0.009 / **0.003** | 153 / **50** |
| Upsert 10,000 rows into 100,000 | 6.1 / 5.8 | 0.09 / **0.00** | 180 / **91** |
| Group by over 2,000,000 rows | 8.8 / 8.7 | 0.04 / **0.03** | 169 / **66** |
| Cold start to first row, whole process | 336 / **24** | n/a | 123 / **30** |

### Reading the figures

- **.NET baseline.** This provider's process uses 88 MiB more than BloodProvider's before it does any work. That
  accounts for most of the memory difference in the smaller workloads.
- **Bulk inserts.** `BulkInsert` takes ordinary entity objects. BloodProvider takes each row as a map from column name to
  value, so building the rows allocates 12 times as much.
- **Large reads.** Much of the difference is .NET's concurrent garbage collection, not provider code. See below.

## Turning off concurrent garbage collection

`DOTNET_gcConcurrent=0`, or `<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>` in the project file,
makes operations that keep many new objects faster, at the cost of a higher memory peak. This provider on DuckDB 2.0.1:

| Workload | Time, default (ms) | Time, off (ms) | Peak, default (MiB) | Peak, off (MiB) |
|---|---:|---:|---:|---:|
| Read 100,000 rows | 27.9 | 12.9 | 189 | 213 |
| Filtered read, 25,000 rows | 6.3 | 3.3 | 176 | 208 |
| `BulkInsert`, including building the rows | 33.4 | 24.6 | 208 | 220 |

The setting applies to the whole process and can lengthen pauses in applications with a large heap. Measure your own
application before changing it.

## DuckDB 1.5.6, the shipped version

This provider on both DuckDB versions. Allocations are the same, and peak memory on 1.5.6 is up to 17 MiB lower.

| Workload | 1.5.6 (ms) | 2.0.1 (ms) | 2.0.1 relative to 1.5.6 |
|---|---:|---:|---:|
| `BulkInsert`, 100,000 rows | 20.6 | 22.1 | 1.1 |
| `BulkInsert`, including building the rows | 32.3 | 33.4 | 1.0 |
| Insert 1,000 rows, batched | 10.2 | 17.6 | 1.7 |
| Update 1,000 rows, batched | 11.9 | 22.5 | 1.9 |
| Insert 1,000 rows, unbatched | 51.9 | 127.2 | 2.5 |
| Update 1,000 rows, unbatched | 59.7 | 187.5 | 3.1 |
| Read 100,000 rows | 24.9 | 27.9 | 1.1 |
| Filtered read, 25,000 rows | 6.0 | 6.3 | 1.1 |
| Single-row lookup | 0.080 | 0.257 | 3.2 |
| Upsert 10,000 rows into 100,000 | 4.8 | 6.1 | 1.3 |
| Group by over 2,000,000 rows | 7.9 | 8.8 | 1.1 |
| Cold start to first row, whole process | 329 | 336 | 1.0 |

DuckDB 2.0.1 makes small statements 2 to 3 times slower, which is more than most differences between the two providers.
[`DUCKDB-2.0-READINESS.md`](DUCKDB-2.0-READINESS.md) covers the move to DuckDB 2.0.

## Method

- **Hardware:** Apple M4 Pro, 24 GB, macOS 27.2.1. Other desktop applications were running, with a load average of
  3.5 to 5 on 14 cores. Treat differences below about 10% as noise.
- **This provider:** source build of `4468b22` (after 1.37.1), .NET 11, EF Core 11.0.1, and
  `Skuirrels.DuckDB.NET.Data.Full` 1.5.8, which bundles DuckDB 1.5.6. For the DuckDB 2.0.1 runs, only the native library
  was replaced.
- **BloodProvider:** commit `bd4f81b`, Blood 0.0.28, default release build.
- **DuckDB:** both used the same Homebrew 2.0.1 library, a database file on disk and one DuckDB thread. Each kept its
  connection open, except in the cold start.
- **Timing:** every workload ran in its own process, three times, in alternating order. Each launch warmed up for 3
  seconds (12 for batched saves), then took 10 samples, so medians cover 30 samples. Single-row lookups average 200
  lookups per sample. Cold start covers 20 launches. Resetting the table between samples is not timed.
- **Allocated** counts all memory requested by .NET or Blood code during one operation. It excludes DuckDB's own memory.
- **Peak process memory** is the maximum resident set size, including DuckDB, warm-up and table resets. The value is the
  median of the launches.
- **Same results:** before timing, both providers inserted, bulk inserted, updated, upserted and read the same data. All
  seven row counts and data checksums matched.
- **API differences:** this provider returns entities. BloodProvider returns untyped values, which its harness copies
  into a typed struct for the read and lookup workloads.

## Reproduce

```bash
scripts/bench-blood-provider.sh check
scripts/bench-blood-provider.sh run /tmp/blood-comparison
```

The harnesses are in
[`test/DuckDB.EFCoreProvider.ProviderComparison`](../test/DuckDB.EFCoreProvider.ProviderComparison). The raw data is in
[`benchmark-data/blood-provider-2026-12-31`](benchmark-data/blood-provider-2026-12-31): `summary.csv` has the medians and
ranges, `samples.csv` every timing, and `processes.csv` every memory peak. The lanes are `ef` and `blood` (DuckDB 2.0.1),
`ef-shipped` (1.5.6), and `ef-nc` (2.0.1 with concurrent garbage collection off).
