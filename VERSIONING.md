# Versioning & Breaking-Change Policy

`DuckDB.EFCoreProvider` follows [Semantic Versioning 2.0.0](https://semver.org/) (`MAJOR.MINOR.PATCH`).

## What each part means

- **MAJOR** — incremented for a breaking change to the supported public API, or when the provider
  drops an existing Entity Framework Core target (see *EF Core alignment* below).
- **MINOR** — new, backward-compatible functionality (additional translations, type mappings, options,
  newly supported EF Core features).
- **PATCH** — backward-compatible bug fixes and documentation/build changes.

## What counts as "public API"

The supported surface is the API a host application uses directly:

- the `UseDuckDB(...)` configuration extension methods and their options;
- public extension methods under `DuckDB.EFCoreProvider.Extensions` (e.g. `UseAutoIncrement()`, `FromParquet`);
- the `[FromParquet]` attribute and other public metadata/builder APIs;
- the spatial entry point `UseNetTopologySuite()`.

**Not covered by SemVer** (may change in any release, including PATCH):

- Everything in an `Internal` namespace, and any API marked with the EF Core internal-API warnings
  (`EF1001`, `EF9100`). These exist to satisfy EF Core provider contracts and follow EF Core's own
  "internal API" stability policy — i.e. none.
- Generated SQL text. SQL shape may change between any versions as translations improve; only observable
  query *results* are treated as behaviour.

## Release lines

Provider 1.x and 2.x are maintained side by side, one line for each DuckDB major version.

| Branch | Packages | Bundled DuckDB |
|---|---|---|
| `main` | None; shared development for both lines | 1.5, until a 2.0 driver is adopted |
| `release/1.x` | `1.*`, for EF10 and EF11 | 1.5 |
| `release/2.x` | `2.*`, for EF10 and EF11 | 2.0 |

- Features and fixes land on `main` first, then reach each line by a pull request that cherry-picks them with
  `git cherry-pick -x`. A change that only concerns one DuckDB version may go straight to its release branch.
- Every 1.x feature must also exist in 2.x. Shared source keeps working on both engines through
  `IDuckDBEngineCapabilities`, so the lines differ only in their driver, version, validation baselines and release notes.
- Prepare each release on its release branch and tag it there. Copy its changelog entry to `main`.
- Once 2.x is stable, publish 1.x GitHub releases with `--latest=false`.
- `release/2.x` starts from `v1.37.0` and cannot publish yet; see [2.x release status](#2x-release-status). Until its
  version is raised to 2.0.0, the publish workflow rejects a `v2.0.0` tag.

### 2.x release status

Last checked: 29 December 2026.

There is no 2.x release yet, because two things are missing:

1. **A DuckDB 2.0 release without a known data-loss bug.** In DuckDB 2.0.0 and 2.0.1, a committed `UPDATE` that replaces
   a `NULL` in a text, JSON or binary column can be lost when the process ends without closing the database, for example
   when it is killed. There is no error. It affects tables with a secondary index, and only some patterns of writes. See
   [duckdb/duckdb#30811](https://github.com/duckdb/duckdb/issues/30811). DuckDB's development branch has the fix, but no
   release does. DuckDB 2.0.2 is planned for 13 January 2027, and the fix is not confirmed for it.
2. **A driver package that bundles that release.** The newest 2.x `Skuirrels.DuckDB.NET.Data.Full` package is 2.0.0, which
   bundles DuckDB 2.0.0. The new package must also include the changes from driver 1.5.8.

Until then:

- Use provider 1.x. It bundles DuckDB 1.5.6, which does not have this bug, and still receives features and fixes.
- Do not override the driver with a 2.0 package or load a DuckDB 2.0.0 or 2.0.1 library yourself. Either brings the bug
  into your application.

`WalRecoveryTests` reproduces the bug through EF Core. It is part of the production test gate, so CI fails on any branch
that bundles an affected DuckDB. The [2.0 readiness analysis](docs/DUCKDB-2.0-READINESS.md#release-blocker-a-committed-update-can-be-lost) has the details.

## EF Core alignment

- Develop features once in shared source and run tests against both EF versions. EF-specific API adapters
  stay at their existing integration points.
- Package identity selects the EF line. `DuckDB.EFCoreProvider` and `DuckDB.EFCoreProvider.NTS` target EF10;
  `DuckDB.EFCoreProvider.EF11` and `DuckDB.EFCoreProvider.EF11.NTS` target EF11. Assembly names, namespaces
  and public entry points remain unchanged. Reference only one family in an application.
- Both families share one version number. EF11 shipped as previews from core `1.26.0-preview.1` to
  `1.30.0-preview.1` (NTS `1.1.0-preview.1` and `1.1.0-preview.2`) and is stable from
  `1.31.0`. Adding EF11 does not consume provider major version 2, which is reserved for the anticipated
  DuckDB 2 transition. Existing public-API breaking-change rules still apply.
- The EF10 packages contain only `net10.0` assets and work in compatible newer .NET applications,
  including `net11.0`, while retaining EF10. The EF11 packages contain only `net11.0` assets.
- EF10 dependencies allow servicing versions from `10.0.16` up to, but excluding, `10.1.0`. EF11 dependencies
  allow servicing versions from `11.0.1` up to, but excluding, `11.1.0`.
- Microsoft EF packages remain aligned within each target. Neither family has prerelease
  dependencies.
- `scripts/pack.sh 10`, `scripts/pack.sh 11`, or `scripts/pack.sh all` select the package family explicitly.
  Direct `dotnet pack` requires `-p:DuckDBEFCoreMajorVersion=10` or `11`; ambiguous multi-EF packages are rejected.
- Each family validates its API against its own last published release: EF10 against `1.30.0` / `1.1.0`,
  EF11 against `1.30.0-preview.1` / `1.1.0-preview.2`. No cross-target JSON mapping suppressions are needed.
- Every target must pass the production and compatibility gates. Package CI additionally tests
  .NET10/EF10, .NET11/EF10 and .NET11/EF11 consumers and diagnoses incompatible EF dependency combinations.
- Publishing selects exactly one family. EF10 releases use `v<core-version>` tags; EF11 uses
  `ef11-v<core-version>` tags. Manual publishing requires an explicit EF major selection. Release tags are
  checked against the selected project's evaluated package version before packing. A combined GitHub release
  uses the EF10 version tag and publishes the EF11 family by manual dispatch at that same immutable tag.

## Deprecation

Where practical, public API that is being removed will first be marked `[Obsolete]` in a MINOR release with
a migration note, and removed no earlier than the next MAJOR release.

## Documented limitations are not bugs

Behaviours listed in [`docs/CAPABILITY-MAP.md`](docs/CAPABILITY-MAP.md) as DuckDB engine limitations are
intentional and are not treated as defects. Changing them depends on DuckDB itself, not the provider.

## Release notes

Each release documents notable changes in the package release notes / repository history. Review them
before upgrading, especially across MINOR bumps that may change generated SQL.
