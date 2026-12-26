using DuckDB.EFCoreProvider.Extensions;
using DuckDB.EFCoreProvider.Infrastructure.Internal;
using DuckDB.EFCoreProvider.Storage;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DuckDB.EFCoreProvider.Infrastructure;

/// <summary>
///     Allows DuckDB specific configuration to be performed on <see cref="DbContextOptions" />.
/// </summary>
/// <remarks>
///     <para>
///         Instances of this class are returned from a call to
///         <see cref="DuckDBDbContextOptionsBuilderExtensions.UseDuckDB(DbContextOptionsBuilder, string, System.Action{DuckDBDbContextOptionsBuilder})" />
///         and it is not designed to be directly constructed in your application code.
///     </para>
///     <para>
///         See <see href="https://aka.ms/efcore-docs-dbcontext-options">Using DbContextOptions</see>.
///     </para>
/// </remarks>
public class DuckDBDbContextOptionsBuilder : RelationalDbContextOptionsBuilder<DuckDBDbContextOptionsBuilder, DuckDBOptionsExtension>
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="DuckDBDbContextOptionsBuilder" /> class.
    /// </summary>
    /// <param name="optionsBuilder">The core options builder being wrapped.</param>
    public DuckDBDbContextOptionsBuilder(DbContextOptionsBuilder optionsBuilder)
        : base(optionsBuilder)
    {
    }

    /// <summary>Configures an attached DuckLake catalog backed by a local metadata file.</summary>
    /// <remarks>
    ///     For remote metadata, use the action overload and select
    ///     <see cref="DuckLakeDbContextOptionsBuilder.UseNamedSecret" /> or
    ///     <see cref="DuckLakeDbContextOptionsBuilder.UseDefaultSecret" />.
    /// </remarks>
    /// <param name="metadataPath">The local DuckDB file used as the DuckLake metadata catalog.</param>
    /// <param name="duckLakeOptionsAction">Optional DuckLake catalog configuration.</param>
    /// <returns>The DuckDB options builder so that further configuration can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder UseDuckLake(
        string metadataPath,
        Action<DuckLakeDbContextOptionsBuilder>? duckLakeOptionsAction = null)
    {
        var builder = new DuckLakeDbContextOptionsBuilder(OptionsBuilder).UseLocalMetadata(metadataPath);
        duckLakeOptionsAction?.Invoke(builder);
        return this;
    }

    /// <summary>Configures an attached DuckLake catalog.</summary>
    /// <remarks>Call <see cref="DuckLakeDbContextOptionsBuilder.UseLocalMetadata" />,
    /// <see cref="DuckLakeDbContextOptionsBuilder.UseNamedSecret" />, or
    /// <see cref="DuckLakeDbContextOptionsBuilder.UseDefaultSecret" /> in <paramref name="duckLakeOptionsAction" />.</remarks>
    /// <param name="duckLakeOptionsAction">DuckLake metadata, catalog, and access-mode configuration.</param>
    /// <returns>The DuckDB options builder so that further configuration can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder UseDuckLake(Action<DuckLakeDbContextOptionsBuilder> duckLakeOptionsAction)
    {
        ArgumentNullException.ThrowIfNull(duckLakeOptionsAction);
        var builder = new DuckLakeDbContextOptionsBuilder(OptionsBuilder);
        duckLakeOptionsAction(builder);
        return this;
    }

    /// <summary>Configures an experimental remote DuckDB profile over the Quack protocol.</summary>
    /// <param name="endpoint">The <c>quack:</c> endpoint.</param>
    /// <param name="token">The server authentication token. It is not included in EF log or debug fragments.</param>
    /// <param name="quackOptionsAction">Optional transport configuration.</param>
    public virtual DuckDBDbContextOptionsBuilder UseQuack(
        string endpoint,
        string token,
        Action<QuackDbContextOptionsBuilder>? quackOptionsAction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (token.Length < 4)
        {
            throw new ArgumentException("A Quack authentication token must contain at least four characters.", nameof(token));
        }

        var infrastructure = (IDbContextOptionsBuilderInfrastructure)OptionsBuilder;
        var extension = OptionsBuilder.Options.FindExtension<DuckDBOptionsExtension>()
            ?? throw new InvalidOperationException("Configure DuckDB before configuring Quack.");
        infrastructure.AddOrUpdateExtension(extension.WithQuackOptions(new QuackOptions
        {
            Endpoint = endpoint,
            Token = token
        }));

        quackOptionsAction?.Invoke(new QuackDbContextOptionsBuilder(OptionsBuilder));
        return this;
    }

    /// <summary>
    ///     Stores the context's data in an encrypted DuckDB database file, attached to an in-memory host
    ///     database and selected as the default catalog.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         DuckDB encrypts the database file and its write-ahead log with AES-256-GCM. The key is accepted
    ///         only as an <c>ATTACH</c> parameter, so the provider opens an in-memory host database and attaches
    ///         <paramref name="path" /> to it; the connection string's data source must therefore be unset or an
    ///         in-memory database, and the provider normalizes it to <c>:memory:?cache=shared</c> so every
    ///         connection the context opens reaches the same attachment.
    ///     </para>
    ///     <para>
    ///         The attach statement is executed directly on the DuckDB connection rather than through EF Core's
    ///         command pipeline, so the key never reaches EF logs, diagnostics, or interceptors. Resolve it from a
    ///         secret store inside <paramref name="keyProvider" /> rather than holding it in configuration; the
    ///         provider stores only the callback. It is invoked whenever the database is attached, and again
    ///         when a context finds the database already attached: the shared attachment is only reused after
    ///         the context's key is proven against a fingerprint of the key that attached it, so a wrong or
    ///         rotated-away key cannot inherit another context's access.
    ///     </para>
    ///     <para>
    ///         Encryption covers the database file, its WAL, and — through
    ///         <see cref="DuckDBEncryptedDatabaseOptionsBuilder.EncryptTemporaryFiles" />, which is enabled by
    ///         default — the temporary files queries spill to disk. It does not cover Parquet, CSV, or JSON files
    ///         written by exports or tiered storage.
    ///     </para>
    /// </remarks>
    /// <param name="path">The encrypted DuckDB database file. It is created on first attachment if missing.</param>
    /// <param name="keyProvider">Resolves the encryption key. It is invoked whenever the database is attached or an existing attachment is verified against this context's key.</param>
    /// <param name="encryptedDatabaseOptionsAction">Optional catalog alias, access-mode, and temporary-file configuration.</param>
    /// <returns>The DuckDB options builder so that further configuration can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder UseEncryptedDatabase(
        string path,
        Func<string> keyProvider,
        Action<DuckDBEncryptedDatabaseOptionsBuilder>? encryptedDatabaseOptionsAction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(keyProvider);

        WithOption(e => e.WithEncryptedDatabase(new DuckDBEncryptedDatabaseOptions
        {
            Path = path,
            KeyProvider = keyProvider,
            CatalogName = DuckDBEncryptedDatabaseOptions.DeriveCatalogName(path)
        }));

        encryptedDatabaseOptionsAction?.Invoke(new DuckDBEncryptedDatabaseOptionsBuilder(OptionsBuilder));
        return this;
    }

    /// <summary>
    ///     Appends NULLS FIRST to all ORDER BY clauses. This is important for the tests which were written
    ///     for SQL Server. Note that to fully implement null-first ordering indexes also need to be generated
    ///     accordingly, and since this isn't done this feature isn't publicly exposed.
    /// </summary>
    /// <param name="reverseNullOrdering">True to enable reverse null ordering; otherwise, false.</param>
    internal virtual DuckDBDbContextOptionsBuilder ReverseNullOrdering(bool reverseNullOrdering = true)
        => WithOption(e => e.WithReverseNullOrdering(reverseNullOrdering));

    /// <summary>
    ///     Configures simple <see cref="string.StartsWith(string)" />, <see cref="string.Contains(string)" />,
    ///     and <see cref="string.EndsWith(string)" /> queries to use case-insensitive DuckDB matching.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This is a context-wide opt-in and is disabled by default. Both the string and character overloads
    ///         are affected. When enabled, search text is escaped before it is passed to DuckDB's
    ///         <c>ilike_escape</c> function, so <c>%</c> and <c>_</c> retain their literal .NET meanings.
    ///     </para>
    ///     <para>
    ///         DuckDB determines the case-folding semantics. Calling this method does not change the database,
    ///         connection, or process globally; it only affects queries translated by contexts using these options.
    ///     </para>
    /// </remarks>
    /// <param name="enable"><see langword="true" /> to enable case-insensitive string searches; otherwise, <see langword="false" />.</param>
    /// <returns>The DuckDB options builder so that further configuration can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder UseCaseInsensitiveStringSearches(bool enable = true)
        => WithOption(e => e.WithCaseInsensitiveStringSearches(enable));

    /// <summary>
    ///     Configures string <c>==</c>, <c>!=</c>, and <c>IN</c> comparisons, including
    ///     <see cref="Enumerable.Contains{TSource}(IEnumerable{TSource}, TSource)" /> over a list of strings, to use
    ///     DuckDB's <c>NOCASE</c> collation.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         This is a context-wide opt-in and is disabled by default. It is applied in each translated query by
    ///         adding <c>COLLATE nocase</c> to one operand of the comparison, so it needs no migration, works with
    ///         existing databases and the DuckLake profile, and does not change any DuckDB setting. It applies to the
    ///         string equalities the query performs, including joins between unrelated string columns.
    ///     </para>
    ///     <para>
    ///         A comparison is left unchanged when either operand is a column whose property has an explicit
    ///         collation, configured with <c>UseCollation</c>, or is already collated with <c>EF.Functions.Collate</c>,
    ///         and when a string property has a value converter. Comparisons between a foreign key and its principal
    ///         key, as navigations and <c>Include</c> produce, and between a column and the same column, as a group's
    ///         elements are fetched by, stay case-sensitive so that entity graphs and groups stay consistent.
    ///         Ordering, grouping, <c>Distinct</c>, and the <c>StartsWith</c>, <c>Contains</c>, and <c>EndsWith</c>
    ///         searches are not affected; use <see cref="UseCaseInsensitiveStringSearches" /> for the searches.
    ///     </para>
    ///     <para>
    ///         DuckDB evaluates a <c>NOCASE</c> comparison as <c>lower(column) = value</c>, so an equality filter on
    ///         an indexed column scans the table instead of using the index. <c>NOCASE</c> folds case character by
    ///         character, so, for example, <c>ß</c> does not match <c>SS</c>. DuckDB accepts a collation only on
    ///         <c>VARCHAR</c> values, so a string property over an <c>ENUM</c> column fails with this option.
    ///     </para>
    /// </remarks>
    /// <param name="enable"><see langword="true" /> to enable case-insensitive string comparisons; otherwise, <see langword="false" />.</param>
    /// <returns>The DuckDB options builder so that further configuration can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder UseCaseInsensitiveStringComparisons(bool enable = true)
        => WithOption(e => e.WithCaseInsensitiveStringComparisons(enable));

    /// <summary>
    ///     Merges consecutive inserts within a <see cref="DbContext.SaveChanges()" /> batch into a single
    ///     multi-row <c>INSERT ... VALUES (..),(..)</c> statement. This is roughly an order of magnitude faster
    ///     than the default per-row insert path on DuckDB's columnar engine.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Disabled by default. When enabled, each run of consecutive inserts is executed as one statement
    ///         and is therefore <b>atomic</b>: if any row in the run violates a constraint, none of the rows in
    ///         that run are persisted — even when <see cref="DbContext.SaveChanges()" /> runs without an
    ///         enclosing transaction. This differs from EF Core's default behaviour, where a failed save without
    ///         a transaction may leave earlier rows committed.
    ///     </para>
    ///     <para>
    ///         For pure bulk loads that do not need change tracking or store-generated values, prefer the even
    ///         faster appender-based <c>BulkInsert</c> / <c>BulkInsertAsync</c> extension methods.
    ///     </para>
    /// </remarks>
    /// <param name="enable"><see langword="true" /> to enable insert batching; otherwise, <see langword="false" />.</param>
    public virtual DuckDBDbContextOptionsBuilder EnableBulkInsertBatching(bool enable = true)
        => WithOption(e => e.WithBulkInsertBatching(enable));

    /// <summary>
    ///     Merges consecutive eligible updates within a <see cref="DbContext.SaveChanges()" /> batch into a
    ///     single <c>UPDATE ... FROM (VALUES (..),(..))</c> statement. This is roughly an order of magnitude
    ///     faster than the default per-row update path on DuckDB's columnar engine.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Disabled by default. When enabled, each run of consecutive eligible updates is executed as one
    ///         statement and is therefore <b>atomic</b>: if any row in the run fails, none of the rows in that
    ///         run are updated — even when <see cref="DbContext.SaveChanges()" /> runs without an enclosing
    ///         transaction.
    ///     </para>
    ///     <para>
    ///         Only updates whose <c>WHERE</c> clause is the primary key and which do not read database-computed
    ///         or store-generated values back are merged. Updates that use concurrency tokens or have computed
    ///         columns fall back to the standard per-row path, preserving their concurrency-detection and
    ///         value-propagation behaviour.
    ///     </para>
    /// </remarks>
    /// <param name="enable"><see langword="true" /> to enable update batching; otherwise, <see langword="false" />.</param>
    public virtual DuckDBDbContextOptionsBuilder EnableBulkUpdateBatching(bool enable = true)
        => WithOption(e => e.WithBulkUpdateBatching(enable));

    /// <summary>
    ///     Merges consecutive eligible deletes within a <see cref="DbContext.SaveChanges()" /> batch into a
    ///     single <c>DELETE ... WHERE key IN (..)</c> statement (or, for composite keys,
    ///     <c>DELETE ... USING (VALUES (..),(..))</c>). This is up to roughly twenty times faster than the
    ///     default per-row delete path on DuckDB and is particularly effective for orphan cleanup and
    ///     child-collection replacement.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Disabled by default. When enabled, each run of consecutive eligible deletes is executed as one
    ///         statement and is therefore <b>atomic</b>: if the statement fails, none of the rows in that run
    ///         are deleted — even when <see cref="DbContext.SaveChanges()" /> runs without an enclosing
    ///         transaction.
    ///     </para>
    ///     <para>
    ///         Only deletes whose <c>WHERE</c> clause is the primary key are merged. Deletes that use
    ///         concurrency tokens fall back to the standard per-row path, preserving their concurrency-detection
    ///         behaviour.
    ///     </para>
    /// </remarks>
    /// <param name="enable"><see langword="true" /> to enable delete batching; otherwise, <see langword="false" />.</param>
    public virtual DuckDBDbContextOptionsBuilder EnableBulkDeleteBatching(bool enable = true)
        => WithOption(e => e.WithBulkDeleteBatching(enable));

    /// <summary>
    ///     Sets DuckDB's <c>memory_limit</c> — the maximum memory the DuckDB buffer manager may use — applied
    ///     when a connection opens.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When not configured, DuckDB uses its default of 80% of physical RAM. Setting a value caps that,
    ///         which is useful when DuckDB shares a host with other services. DuckDB spills larger-than-memory
    ///         intermediates to its temp directory, so a lower limit trades memory for more disk spilling on
    ///         large analytical queries rather than failing.
    ///     </para>
    ///     <para>
    ///         The value uses DuckDB's size syntax, for example <c>"4GB"</c>, <c>"512MB"</c>, or <c>"75%"</c>.
    ///     </para>
    /// </remarks>
    /// <param name="memoryLimit">The memory limit (for example <c>"4GB"</c>).</param>
    public virtual DuckDBDbContextOptionsBuilder MemoryLimit(string memoryLimit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryLimit);

        return WithOption(e => e.WithMemoryLimit(memoryLimit));
    }

    /// <summary>
    ///     Sets DuckDB's <c>threads</c> setting — the maximum number of threads used for parallel query execution —
    ///     when a connection opens.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         DuckDB defines <c>threads</c> as a global setting for a database instance. Contexts that share an
    ///         instance cannot maintain independent thread limits; opening a connection with a different configured
    ///         value changes the setting for that shared instance.
    ///     </para>
    ///     <para>When not configured, DuckDB chooses its default based on the available CPU resources.</para>
    /// </remarks>
    /// <param name="threads">The positive number of threads available to DuckDB query execution.</param>
    public virtual DuckDBDbContextOptionsBuilder Threads(int threads)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads);

        return WithOption(e => e.WithThreads(threads));
    }

    /// <summary>
    ///     Sets DuckDB's <c>checkpoint_threshold</c> — the WAL size at which DuckDB triggers an automatic
    ///     checkpoint — applied when a connection opens.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         DuckDB's default is 16 MB. Automatic checkpoints re-serialize the in-memory ART indexes that back
    ///         primary keys, alternate keys, and unique indexes, so on large indexed tables frequent checkpoints
    ///         dominate sustained ingest cost and grow with table size. Raising the threshold defers that work;
    ///         pair it with an explicit <c>CHECKPOINT</c> statement at ingest boundaries to bound WAL size and
    ///         crash-recovery time.
    ///     </para>
    ///     <para>
    ///         Like <c>memory_limit</c>, this is a global setting for the DuckDB instance; the last connection to
    ///         open with a configured value wins. The value uses DuckDB's size syntax, for example <c>"1GB"</c>.
    ///     </para>
    /// </remarks>
    /// <param name="checkpointThreshold">The WAL size threshold (for example <c>"1GB"</c>).</param>
    public virtual DuckDBDbContextOptionsBuilder CheckpointThreshold(string checkpointThreshold)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointThreshold);

        return WithOption(e => e.WithCheckpointThreshold(checkpointThreshold));
    }

    /// <summary>
    ///     Sets DuckDB's <c>file_search_path</c> — one or more comma-separated directories that relative file
    ///     paths are resolved against — applied when a connection opens.
    /// </summary>
    /// <remarks>
    ///     Useful when querying file sources (for example <c>read_parquet</c> via <c>[FromParquet]</c>) with
    ///     relative paths: they are resolved against this base directory instead of the process working
    ///     directory. When not configured, DuckDB's default is left in place. Multiple directories may be
    ///     supplied comma-separated, for example <c>"/data,/data/archive"</c>.
    /// </remarks>
    /// <param name="fileSearchPath">The directory (or comma-separated directories) to search.</param>
    public virtual DuckDBDbContextOptionsBuilder FileSearchPath(string fileSearchPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileSearchPath);

        return WithOption(e => e.WithFileSearchPath(fileSearchPath));
    }

    /// <summary>
    ///     Pins the DuckDB storage format written to database files that the provider creates or attaches.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A database file created by a newer DuckDB release uses that release's storage format by default and
    ///         cannot be opened by older releases. Pinning a version, for example <c>"v1.5.0"</c>, keeps new files
    ///         readable by every client from that release onwards, which matters for mixed-version fleets and for
    ///         rolling an application back.
    ///     </para>
    ///     <para>
    ///         The version applies to the connection string's database file and to an encrypted database
    ///         configured with <see cref="UseEncryptedDatabase" />. DuckDB reads it when a file is first opened in a
    ///         process, so it does not rewrite an existing file, and contexts sharing one database file must agree
    ///         on it: a native connection fails when the database instance it joins was opened with another
    ///         version. A caller-supplied connection must carry <c>storage_compatibility_version</c> in its own
    ///         connection string.
    ///     </para>
    ///     <para>
    ///         DuckDB 2.0 writes new encrypted files in its own format too, so set <c>"v1.5.0"</c> when DuckDB 1.5
    ///         clients must open them. An encrypted database rejects versions below <c>"v1.5.0"</c>, because DuckDB
    ///         would silently fall back to its legacy encryption scheme for them.
    ///     </para>
    ///     <para>
    ///         DuckLake always writes its DuckDB metadata catalog in the newest storage format, so this option
    ///         cannot be combined with <see cref="UseDuckLake(Action{DuckLakeDbContextOptionsBuilder})" />.
    ///         <see cref="DuckLakeDbContextOptionsBuilder.DuckLakeVersion" /> selects the DuckLake specification
    ///         instead, but it does not change that file format.
    ///     </para>
    ///     <para>
    ///         Use a release version such as <c>"v1.5.0"</c>, or <c>"latest"</c>. The loaded DuckDB engine rejects
    ///         a version it does not know when the database is opened.
    ///     </para>
    /// </remarks>
    /// <param name="version">The storage version, for example <c>"v1.5.0"</c>.</param>
    /// <returns>The same builder instance so that multiple calls can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder StorageCompatibilityVersion(string version)
    {
        var normalized = DuckDBStorageVersions.NormalizeStorageCompatibilityVersion(version, nameof(version));

        return WithOption(e => e.WithStorageCompatibilityVersion(normalized));
    }

    /// <summary>
    ///     Sets the maximum time to wait for the migrations lock before failing.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Migrations take a database-wide lock (a row in the <c>__EFMigrationsLock</c> table) so that two
    ///         processes cannot apply migrations concurrently. If a process crashes while holding the lock, the
    ///         row is left behind and later migrators would otherwise wait forever. After this timeout the wait
    ///         fails with a <see cref="TimeoutException" /> explaining how to clear a stale lock.
    ///     </para>
    ///     <para>
    ///         Defaults to five minutes when not configured. Pass <see cref="Timeout.InfiniteTimeSpan" /> to
    ///         wait indefinitely.
    ///     </para>
    /// </remarks>
    /// <param name="timeout">
    ///     The maximum wait time (must be positive), or <see cref="Timeout.InfiniteTimeSpan" />.
    /// </param>
    public virtual DuckDBDbContextOptionsBuilder MigrationLockTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "The migration lock timeout must be positive, or Timeout.InfiniteTimeSpan to wait indefinitely.");
        }

        return WithOption(e => e.WithMigrationLockTimeout(timeout));
    }

    /// <summary>
    ///     Enables an opt-in table-rebuild strategy for migration constraint changes which DuckDB cannot
    ///     apply with <c>ALTER TABLE</c>.
    /// </summary>
    /// <remarks>
    ///     The migration copies the table into a temporary backup, recreates the target table from the EF
    ///     model, copies compatible columns back, and recreates indexes. This requires temporary disk space
    ///     approximately equal to the table and an exclusive writer window. Disabled by default.
    ///     On DuckLake it also rebuilds tables for column type conversions, required columns added to existing
    ///     tables and columns made required, which DuckLake cannot apply in place. Such a rebuild also applies the
    ///     migration's other column changes to that table, and fills added and newly required columns from the
    ///     migration's default value. A rebuilt DuckLake table is a new table, so time travel on it cannot reach back
    ///     past the rebuild.
    /// </remarks>
    /// <param name="enable"><see langword="true" /> to enable table rebuilds; otherwise, <see langword="false" />.</param>
    public virtual DuckDBDbContextOptionsBuilder EnableMigrationTableRebuilds(bool enable = true)
        => WithOption(e => e.WithMigrationTableRebuilds(enable));

    /// <summary>
    ///     Retries a unit of work that fails because of a DuckDB or DuckLake write-write conflict with a
    ///     concurrent transaction, using <see cref="DuckDBRetryingExecutionStrategy" /> with EF Core's default
    ///     retry count and maximum delay.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Only conflicts are retried; constraint violations and other errors fail immediately. With retries
    ///         enabled, start explicit transactions inside <c>context.Database.CreateExecutionStrategy()</c> so the
    ///         complete transaction is replayed. <c>BulkInsert</c> and <c>Upsert</c> called outside a transaction are
    ///         retried too, each attempt in a provider-owned transaction.
    ///     </para>
    /// </remarks>
    /// <returns>The same builder instance so that multiple calls can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder EnableRetryOnFailure()
        => ExecutionStrategy(dependencies => new DuckDBRetryingExecutionStrategy(dependencies));

    /// <summary>
    ///     Retries a unit of work that fails because of a DuckDB or DuckLake write-write conflict, up to
    ///     <paramref name="maxRetryCount" /> times.
    /// </summary>
    /// <param name="maxRetryCount">The maximum number of retry attempts.</param>
    /// <returns>The same builder instance so that multiple calls can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder EnableRetryOnFailure(int maxRetryCount)
        => ExecutionStrategy(dependencies => new DuckDBRetryingExecutionStrategy(dependencies, maxRetryCount));

    /// <summary>
    ///     Retries a unit of work that fails because of a DuckDB or DuckLake write-write conflict, up to
    ///     <paramref name="maxRetryCount" /> times with at most <paramref name="maxRetryDelay" /> between attempts.
    /// </summary>
    /// <remarks>
    ///     DuckDB conflicts are in-process and clear as soon as the competing transaction finishes, so a short
    ///     maximum delay is usually appropriate for native DuckDB.
    /// </remarks>
    /// <param name="maxRetryCount">The maximum number of retry attempts.</param>
    /// <param name="maxRetryDelay">The maximum delay between retries.</param>
    /// <returns>The same builder instance so that multiple calls can be chained.</returns>
    public virtual DuckDBDbContextOptionsBuilder EnableRetryOnFailure(int maxRetryCount, TimeSpan maxRetryDelay)
        => ExecutionStrategy(
            dependencies => new DuckDBRetryingExecutionStrategy(dependencies, maxRetryCount, maxRetryDelay));

    /// <summary>Installs and loads a DuckDB extension whenever a provider-owned connection opens.</summary>
    /// <remarks>
    ///     Use <c>httpfs</c> for S3-compatible storage and <c>azure</c> for Azure Blob Storage. Extension
    ///     names are validated as identifiers and cannot contain SQL fragments.
    /// </remarks>
    /// <param name="extension">The DuckDB extension name.</param>
    public virtual DuckDBDbContextOptionsBuilder LoadExtension(string extension)
        => LoadExtension(extension, DuckDBExtensionLoadMode.InstallAndLoad);

    /// <summary>Configures a DuckDB extension using an explicit installation/loading mode.</summary>
    /// <param name="extension">The DuckDB extension name.</param>
    /// <param name="mode">Whether the provider installs and loads, only loads, or leaves setup to the caller.</param>
    public virtual DuckDBDbContextOptionsBuilder LoadExtension(
        string extension,
        DuckDBExtensionLoadMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }

        if (!char.IsAsciiLetter(extension[0])
            || extension.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
        {
            throw new ArgumentException("DuckDB extension names may contain only ASCII letters, digits, and underscores.", nameof(extension));
        }

        return WithOption(e => e.WithExtension(extension, mode));
    }

    /// <summary>
    ///     Registers initialization that runs after configured extensions are loaded on every provider-owned
    ///     connection.
    /// </summary>
    /// <remarks>
    ///     This is intended for connection-scoped setup such as <c>CREATE SECRET</c>. Commands executed by the
    ///     callback are not passed through EF Core command logging, which prevents credentials from appearing
    ///     in generated SQL logs. Resolve credentials inside the callback rather than storing them in the EF model.
    /// </remarks>
    /// <param name="initializer">The connection initialization callback.</param>
    public virtual DuckDBDbContextOptionsBuilder ConfigureConnection(Action<DuckDBConnection> initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        return WithOption(e => e.WithConnectionInitializer(initializer));
    }
}