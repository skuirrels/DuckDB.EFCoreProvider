using DuckDB.EFCoreProvider.Extensions;
using DuckDB.EFCoreProvider.Internal;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Text;

namespace DuckDB.EFCoreProvider.Infrastructure.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBOptionsExtension : RelationalOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;
    private bool _loadSpatialite;
    private bool _bulkInsertBatching;
    private bool _bulkUpdateBatching;
    private bool _bulkDeleteBatching;
    private string? _memoryLimit;
    private int? _threads;
    private string? _checkpointThreshold;
    private string? _fileSearchPath;
    private string? _storageCompatibilityVersion;
    private TimeSpan? _migrationLockTimeout;
    private bool _migrationTableRebuilds;
    private bool _caseInsensitiveStringSearches;
    private bool _caseInsensitiveStringComparisons;
    private IReadOnlyList<DuckDBExtensionConfiguration> _configuredExtensions = [];
    private Action<DuckDBConnection>? _connectionInitializer;
    private DuckDBEncryptedDatabaseOptions? _encryptedDatabase;
    private DuckLakeOptions? _duckLakeOptions;
    private QuackOptions? _quackOptions;

    public DuckDBOptionsExtension()
    {
    }

    protected DuckDBOptionsExtension(DuckDBOptionsExtension copyFrom)
        : base(copyFrom)
    {
        ReverseNullOrdering = copyFrom.ReverseNullOrdering;
        _loadSpatialite = copyFrom._loadSpatialite;
        _bulkInsertBatching = copyFrom._bulkInsertBatching;
        _bulkUpdateBatching = copyFrom._bulkUpdateBatching;
        _bulkDeleteBatching = copyFrom._bulkDeleteBatching;
        _memoryLimit = copyFrom._memoryLimit;
        _threads = copyFrom._threads;
        _checkpointThreshold = copyFrom._checkpointThreshold;
        _fileSearchPath = copyFrom._fileSearchPath;
        _storageCompatibilityVersion = copyFrom._storageCompatibilityVersion;
        _migrationLockTimeout = copyFrom._migrationLockTimeout;
        _migrationTableRebuilds = copyFrom._migrationTableRebuilds;
        _caseInsensitiveStringSearches = copyFrom._caseInsensitiveStringSearches;
        _caseInsensitiveStringComparisons = copyFrom._caseInsensitiveStringComparisons;
        _configuredExtensions = copyFrom._configuredExtensions;
        _connectionInitializer = copyFrom._connectionInitializer;
        _encryptedDatabase = copyFrom._encryptedDatabase;
        _duckLakeOptions = copyFrom._duckLakeOptions;
        _quackOptions = copyFrom._quackOptions;
    }

    /// <summary>
    /// <see langword="true"/> if reverse null ordering is enabled; otherwise, <see langword="false" />.
    /// </summary>
    public virtual bool ReverseNullOrdering { get; private set; }

    /// <summary>
    /// <see langword="true"/> if the DuckDB spatial extension should be loaded; otherwise, <see langword="false" />.
    /// </summary>
    public virtual bool LoadSpatialite => _loadSpatialite;

    /// <summary>
    ///     <see langword="true" /> if consecutive inserts within a <see cref="DbContext.SaveChanges()" /> batch
    ///     should be merged into a single multi-row <c>INSERT ... VALUES (..),(..)</c> statement; otherwise,
    ///     <see langword="false" />.
    /// </summary>
    /// <remarks>
    ///     When enabled, a run of inserts is executed as one statement, which is roughly an order of magnitude
    ///     faster on DuckDB but is <b>atomic</b>: if any row in the run fails, none of the rows in that run are
    ///     persisted, even when no enclosing transaction is used. Disabled by default to preserve EF Core's
    ///     standard per-row insert semantics.
    /// </remarks>
    public virtual bool BulkInsertBatching => _bulkInsertBatching;

    /// <summary>
    ///     <see langword="true" /> if consecutive updates within a <see cref="DbContext.SaveChanges()" /> batch
    ///     should be merged into a single <c>UPDATE ... FROM (VALUES (..),(..))</c> statement; otherwise,
    ///     <see langword="false" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When enabled, a run of eligible updates is executed as one statement, which is roughly an order of
    ///         magnitude faster on DuckDB but is <b>atomic</b>: if any row in the run fails, none of the rows in
    ///         that run are updated, even when no enclosing transaction is used.
    ///     </para>
    ///     <para>
    ///         Only updates whose <c>WHERE</c> clause is the primary key and which read no store-generated or
    ///         computed columns back are merged; updates with concurrency tokens or database-computed columns
    ///         fall back to the standard per-row path so their concurrency and value-propagation semantics are
    ///         preserved. Disabled by default.
    ///     </para>
    /// </remarks>
    public virtual bool BulkUpdateBatching => _bulkUpdateBatching;

    /// <summary>
    ///     <see langword="true" /> if consecutive deletes within a <see cref="DbContext.SaveChanges()" /> batch
    ///     should be merged into a single <c>DELETE ... WHERE key IN (..)</c> (or, for composite keys,
    ///     <c>DELETE ... USING (VALUES (..),(..))</c>) statement; otherwise, <see langword="false" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When enabled, a run of eligible deletes is executed as one statement, which is up to roughly
    ///         twenty times faster on DuckDB but is <b>atomic</b>: if the statement fails, none of the rows in
    ///         that run are deleted, even when no enclosing transaction is used.
    ///     </para>
    ///     <para>
    ///         Only deletes whose <c>WHERE</c> clause is the primary key are merged; deletes with concurrency
    ///         tokens fall back to the standard per-row path so their concurrency-detection semantics are
    ///         preserved. Disabled by default.
    ///     </para>
    /// </remarks>
    public virtual bool BulkDeleteBatching => _bulkDeleteBatching;

    /// <summary>
    ///     The value applied to DuckDB's <c>memory_limit</c> setting when a connection opens (for example
    ///     <c>"4GB"</c>), or <see langword="null" /> to leave DuckDB's default (80% of physical RAM) in place.
    /// </summary>
    public virtual string? MemoryLimit => _memoryLimit;

    /// <summary>
    ///     The positive value applied to DuckDB's global <c>threads</c> setting when a connection opens, or
    ///     <see langword="null" /> to leave DuckDB's default in place.
    /// </summary>
    public virtual int? Threads => _threads;

    /// <summary>
    ///     The value applied to DuckDB's <c>checkpoint_threshold</c> setting when a connection opens (for example
    ///     <c>"4GB"</c>) — the WAL size at which DuckDB triggers an automatic checkpoint — or
    ///     <see langword="null" /> to leave DuckDB's default (16 MB) in place.
    /// </summary>
    public virtual string? CheckpointThreshold => _checkpointThreshold;

    /// <summary>
    ///     The value applied to DuckDB's <c>file_search_path</c> setting when a connection opens — one or more
    ///     comma-separated directories that relative file paths (for example in <c>read_parquet</c>) are
    ///     resolved against — or <see langword="null" /> to leave DuckDB's default in place.
    /// </summary>
    public virtual string? FileSearchPath => _fileSearchPath;

    /// <summary>
    ///     The DuckDB storage format version (for example <c>"v1.5.0"</c>) written to database files that the
    ///     provider creates or attaches, or <see langword="null" /> to let the engine write its default format.
    /// </summary>
    public virtual string? StorageCompatibilityVersion => _storageCompatibilityVersion;

    /// <summary>
    ///     The maximum time to wait for the migrations lock (the <c>__EFMigrationsLock</c> table row) before
    ///     failing with a <see cref="TimeoutException" />, <see cref="Timeout.InfiniteTimeSpan" /> to wait
    ///     indefinitely, or <see langword="null" /> to use the default of five minutes.
    /// </summary>
    public virtual TimeSpan? MigrationLockTimeout => _migrationLockTimeout;

    /// <summary>
    ///     <see langword="true" /> when migration operations unsupported by DuckDB's in-place
    ///     <c>ALTER TABLE</c> surface may rebuild the affected table; otherwise, <see langword="false" />.
    /// </summary>
    public virtual bool MigrationTableRebuilds => _migrationTableRebuilds;

    /// <summary>
    ///     <see langword="true" /> when simple <see cref="string.StartsWith(string)" />,
    ///     <see cref="string.Contains(string)" />, and <see cref="string.EndsWith(string)" /> queries use
    ///     DuckDB's case-insensitive matching semantics; otherwise, <see langword="false" />.
    /// </summary>
    public virtual bool CaseInsensitiveStringSearches => _caseInsensitiveStringSearches;

    /// <summary>
    ///     <see langword="true" /> when string <c>==</c>, <c>!=</c>, and <c>IN</c>/<c>Contains</c> comparisons use
    ///     DuckDB's <c>NOCASE</c> collation in queries; otherwise, <see langword="false" />.
    /// </summary>
    public virtual bool CaseInsensitiveStringComparisons => _caseInsensitiveStringComparisons;

    /// <summary>DuckDB extension names configured for compatibility with the original one-mode API.</summary>
    public virtual IReadOnlyList<string> ExtensionsToLoad
        => _configuredExtensions.Select(extension => extension.Name).ToArray();

    /// <summary>DuckDB extension dependencies and their connection-open modes.</summary>
    public virtual IReadOnlyList<DuckDBExtensionConfiguration> ConfiguredExtensions => _configuredExtensions;

    /// <summary>An optional provider-owned connection initializer invoked after extensions are loaded.</summary>
    public virtual Action<DuckDBConnection>? ConnectionInitializer => _connectionInitializer;

    /// <summary>The attached encrypted database profile, or <see langword="null" /> when the database is not encrypted.</summary>
    internal virtual DuckDBEncryptedDatabaseOptions? EncryptedDatabase => _encryptedDatabase;

    /// <summary>The attached DuckLake catalog profile, or <see langword="null" /> for native DuckDB mode.</summary>
    internal virtual DuckLakeOptions? DuckLakeOptions => _duckLakeOptions;

    /// <summary>The experimental Quack remote profile, or <see langword="null" /> for an in-process profile.</summary>
    internal virtual QuackOptions? QuackOptions => _quackOptions;

    protected override RelationalOptionsExtension Clone()
    {
        return new DuckDBOptionsExtension(this);
    }

    public override void ApplyServices(IServiceCollection services)
    {
        services.AddEntityFrameworkDuckDB();
    }

    public virtual DuckDBOptionsExtension WithLoadSpatialite(bool loadSpatialite)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._loadSpatialite = loadSpatialite;

        return clone;
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified value.
    /// </summary>
    /// <param name="bulkInsertBatching"><see langword="true" /> to merge consecutive inserts into a single multi-row statement; otherwise, <see langword="false" />.</param>
    public virtual DuckDBOptionsExtension WithBulkInsertBatching(bool bulkInsertBatching)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._bulkInsertBatching = bulkInsertBatching;

        return clone;
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified value.
    /// </summary>
    /// <param name="bulkUpdateBatching"><see langword="true" /> to merge consecutive eligible updates into a single multi-row statement; otherwise, <see langword="false" />.</param>
    public virtual DuckDBOptionsExtension WithBulkUpdateBatching(bool bulkUpdateBatching)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._bulkUpdateBatching = bulkUpdateBatching;

        return clone;
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified value.
    /// </summary>
    /// <param name="bulkDeleteBatching"><see langword="true" /> to merge consecutive eligible deletes into a single statement; otherwise, <see langword="false" />.</param>
    public virtual DuckDBOptionsExtension WithBulkDeleteBatching(bool bulkDeleteBatching)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._bulkDeleteBatching = bulkDeleteBatching;

        return clone;
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified DuckDB <c>memory_limit</c>
    ///     value (for example <c>"4GB"</c>), or <see langword="null" /> to leave DuckDB's default in place.
    /// </summary>
    public virtual DuckDBOptionsExtension WithMemoryLimit(string? memoryLimit)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._memoryLimit = memoryLimit;

        return clone;
    }

    /// <summary>
    ///     Returns a copy configured with the specified positive DuckDB <c>threads</c> value, or
    ///     <see langword="null" /> to leave the default in place.
    /// </summary>
    public virtual DuckDBOptionsExtension WithThreads(int? threads)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._threads = threads;

        return clone;
    }

    /// <summary>
    ///     Returns a copy configured with the specified DuckDB <c>checkpoint_threshold</c> value (for example
    ///     <c>"4GB"</c>), or <see langword="null" /> to leave DuckDB's default in place.
    /// </summary>
    public virtual DuckDBOptionsExtension WithCheckpointThreshold(string? checkpointThreshold)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._checkpointThreshold = checkpointThreshold;

        return clone;
    }

    /// <summary>
    ///     Returns a copy configured to write the specified DuckDB storage format version (for example
    ///     <c>"v1.5.0"</c>), or <see langword="null" /> to let the engine write its default format.
    /// </summary>
    public virtual DuckDBOptionsExtension WithStorageCompatibilityVersion(string? storageCompatibilityVersion)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._storageCompatibilityVersion = storageCompatibilityVersion;

        return clone;
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified DuckDB <c>file_search_path</c>
    ///     value (one or more comma-separated directories), or <see langword="null" /> to leave the default.
    /// </summary>
    public virtual DuckDBOptionsExtension WithFileSearchPath(string? fileSearchPath)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._fileSearchPath = fileSearchPath;

        return clone;
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified migrations-lock wait limit,
    ///     <see cref="Timeout.InfiniteTimeSpan" /> to wait indefinitely, or <see langword="null" /> to use the
    ///     default of five minutes.
    /// </summary>
    public virtual DuckDBOptionsExtension WithMigrationLockTimeout(TimeSpan? migrationLockTimeout)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone._migrationLockTimeout = migrationLockTimeout;

        return clone;
    }

    /// <summary>Returns a copy configured with the specified table-rebuild behaviour.</summary>
    public virtual DuckDBOptionsExtension WithMigrationTableRebuilds(bool migrationTableRebuilds)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._migrationTableRebuilds = migrationTableRebuilds;
        return clone;
    }

    /// <summary>Returns a copy configured with the specified string-search behaviour.</summary>
    public virtual DuckDBOptionsExtension WithCaseInsensitiveStringSearches(bool caseInsensitiveStringSearches)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._caseInsensitiveStringSearches = caseInsensitiveStringSearches;
        return clone;
    }

    /// <summary>Returns a copy configured with the specified string-comparison behaviour.</summary>
    public virtual DuckDBOptionsExtension WithCaseInsensitiveStringComparisons(bool caseInsensitiveStringComparisons)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._caseInsensitiveStringComparisons = caseInsensitiveStringComparisons;
        return clone;
    }

    /// <summary>Returns a copy that installs and loads the specified DuckDB extension.</summary>
    public virtual DuckDBOptionsExtension WithExtension(string extension)
        => WithExtension(extension, DuckDBExtensionLoadMode.InstallAndLoad);

    /// <summary>Returns a copy configured with the specified DuckDB extension and load mode.</summary>
    public virtual DuckDBOptionsExtension WithExtension(
        string extension,
        DuckDBExtensionLoadMode mode)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        var existing = Array.FindIndex(
            _configuredExtensions.ToArray(),
            configured => string.Equals(configured.Name, extension, StringComparison.OrdinalIgnoreCase));
        clone._configuredExtensions = existing < 0
            ? [.. _configuredExtensions, new DuckDBExtensionConfiguration(extension, mode)]
            : _configuredExtensions.Select(
                    (configured, index) => index == existing
                        ? new DuckDBExtensionConfiguration(configured.Name, mode)
                        : configured)
                .ToArray();
        return clone;
    }

    /// <summary>Returns a copy with an additional connection initializer.</summary>
    public virtual DuckDBOptionsExtension WithConnectionInitializer(Action<DuckDBConnection> initializer)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._connectionInitializer = _connectionInitializer + initializer;
        return clone;
    }

    /// <summary>
    ///     Returns a copy configured with an attached encrypted database, hosted by a shared in-memory DuckDB
    ///     instance because DuckDB accepts an encryption key only as an <c>ATTACH</c> parameter.
    /// </summary>
    internal virtual DuckDBOptionsExtension WithEncryptedDatabase(DuckDBEncryptedDatabaseOptions options)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._encryptedDatabase = options;

        if (Connection is not null)
        {
            return clone;
        }

        var hostConnectionString = BuildEncryptedHostConnectionString(ConnectionString);
        return string.Equals(hostConnectionString, ConnectionString, StringComparison.Ordinal)
            ? clone
            : (DuckDBOptionsExtension)clone.WithConnectionString(hostConnectionString);
    }

    /// <summary>
    ///     Returns the host connection string for an encrypted database, defaulting an unset or plain in-memory
    ///     data source to the shared in-memory instance so every context connection attaches the same file once.
    /// </summary>
    internal static string BuildEncryptedHostConnectionString(string? connectionString)
    {
        var builder = new DuckDBConnectionStringBuilder();
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            builder.ConnectionString = connectionString;
        }

        if (!IsInMemoryDataSource(builder.DataSource))
        {
            throw new InvalidOperationException(
                $"UseEncryptedDatabase cannot be combined with the file data source '{builder.DataSource}'. DuckDB "
                + "accepts an encryption key only when a database is attached, so the provider hosts the encrypted "
                + "file on an in-memory database. Pass the encrypted file to UseEncryptedDatabase and leave the "
                + "connection string's data source unset or ':memory:?cache=shared'.");
        }

        builder.DataSource = DuckDBConnectionStringBuilder.InMemorySharedDataSource;
        return builder.ToString();
    }

    /// <summary>
    ///     <see langword="true" /> when the data source is unset or an in-memory database, shared or not.
    /// </summary>
    internal static bool IsInMemoryDataSource(string? dataSource)
        => string.IsNullOrWhiteSpace(dataSource)
           || dataSource.StartsWith(DuckDBConnectionStringBuilder.InMemoryDataSource, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns a copy configured with an attached DuckLake catalog.</summary>
    internal virtual DuckDBOptionsExtension WithDuckLakeOptions(DuckLakeOptions options)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._duckLakeOptions = options;
        if (!clone._configuredExtensions.Any(
                extension => string.Equals(extension.Name, "ducklake", StringComparison.OrdinalIgnoreCase)))
        {
            clone._configuredExtensions =
            [
                .. clone._configuredExtensions,
                new DuckDBExtensionConfiguration("ducklake", DuckDBExtensionLoadMode.InstallAndLoad),
            ];
        }

        return clone;
    }

    /// <summary>Returns a copy configured to execute provider commands through Quack.</summary>
    internal virtual DuckDBOptionsExtension WithQuackOptions(QuackOptions options)
    {
        var clone = (DuckDBOptionsExtension)Clone();
        clone._quackOptions = options;
        return clone;
    }

    /// <inheritdoc />
    public override void Validate(IDbContextOptions options)
    {
        base.Validate(options);

        if (_duckLakeOptions is not null && _quackOptions is not null)
        {
            throw new InvalidOperationException("UseQuack and UseDuckLake cannot be combined on the same DbContext.");
        }

        if (_quackOptions is not null)
        {
            if (Connection is not null)
            {
                throw new InvalidOperationException(
                    "UseQuack cannot be combined with a caller-supplied DbConnection because the provider must "
                    + "own the local DuckDB transport connection and attach the remote Quack catalog.");
            }

            if (!_quackOptions.Endpoint.StartsWith("quack:", StringComparison.OrdinalIgnoreCase)
                || _quackOptions.Endpoint.Length == "quack:".Length)
            {
                throw new InvalidOperationException("A Quack endpoint must use the quack: URI scheme and include a host.");
            }

            if (_quackOptions.Token.Length < 4)
            {
                throw new InvalidOperationException("A Quack authentication token must contain at least four characters.");
            }

            if (_connectionInitializer is not null)
            {
                throw new InvalidOperationException(
                    "ConfigureConnection accepts an in-process DuckDBConnection and cannot be used with UseQuack. "
                    + "Configure server-side extensions and secrets on the Quack server instead.");
            }

            if (!Enum.IsDefined(_quackOptions.ExtensionLoadMode))
            {
                throw new InvalidOperationException("The configured Quack extension load mode is invalid.");
            }
        }

        if (_encryptedDatabase is not null)
        {
            ValidateEncryptedDatabase();
        }

        ValidateVersionOptions(options);

        if (_duckLakeOptions is null)
        {
            return;
        }

        var catalogNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in _duckLakeOptions.AdditionalCatalogs.Prepend(_duckLakeOptions))
        {
            if (!catalogNames.Add(profile.CatalogName))
            {
                throw new InvalidOperationException(
                    $"DuckLake catalog alias '{profile.CatalogName}' is configured more than once.");
            }

            if (profile.AdditionalCatalogs.Count > 0 && !ReferenceEquals(profile, _duckLakeOptions))
            {
                throw new InvalidOperationException("Nested additional DuckLake catalog profiles are not supported.");
            }

            ValidateDuckLakeProfile(profile);
        }
    }

    /// <summary>
    ///     Validates the storage and DuckLake versions. EF calls <see cref="Validate" /> only when it builds an
    ///     internal service provider, and contexts that differ only in these options share one, so each context's
    ///     connection calls this as well. Without it, a version that weakens encryption could reach DuckDB.
    /// </summary>
    internal void ValidateVersionOptions(IDbContextOptions options)
    {
        if (_storageCompatibilityVersion is not null)
        {
            ValidateStorageCompatibilityVersion();
        }

        var duckLakeVersion = _duckLakeOptions?.AdditionalCatalogs
            .Prepend(_duckLakeOptions)
            .FirstOrDefault(profile => profile is { DuckLakeVersion: not null, IsReadOnly: false })
            ?.DuckLakeVersion;
        if (duckLakeVersion is not null
            && !DuckDBEngineCapabilities.FromOptions(options).SupportsDuckLakeVersionSelection)
        {
            throw new InvalidOperationException(
                $"DuckLakeVersion('{duckLakeVersion}') requires DuckDB 2.0 or later, but the loaded native library is "
                + $"DuckDB {DuckDBNativeEngine.Version}. Its DuckLake extension cannot select a specification version. "
                + "Remove DuckLakeVersion(...) to use the extension's default.");
        }
    }

    private void ValidateStorageCompatibilityVersion()
    {
        if (_quackOptions is not null)
        {
            throw new InvalidOperationException(
                "StorageCompatibilityVersion cannot be combined with UseQuack because the remote server owns its "
                + "database files. Configure storage_compatibility_version on the Quack server instead.");
        }

        if (_duckLakeOptions is not null)
        {
            throw new InvalidOperationException(
                "StorageCompatibilityVersion cannot be combined with UseDuckLake because DuckLake always writes its "
                + "DuckDB metadata catalog in the engine's newest storage format. On DuckDB 2.0 or later, "
                + "UseDuckLake(..., duckLake => duckLake.DuckLakeVersion(...)) selects the DuckLake specification.");
        }

        // The setting must reach DuckDB before the main database file is opened, so it travels in the
        // connection string. A value already present there must agree with the configured one.
        if (_encryptedDatabase is not null
            && DuckDBStorageVersions.GetRelease(_storageCompatibilityVersion!) is { } release
            && release < DuckDBStorageVersions.MinimumEncryptedStorageVersion)
        {
            throw new InvalidOperationException(
                $"StorageCompatibilityVersion('{_storageCompatibilityVersion}') cannot be combined with "
                + "UseEncryptedDatabase. DuckDB writes an encrypted file with an explicit storage version below v1.5.0 "
                + "using its legacy encryption scheme, and rejects versions below v1.4.0. Use 'v1.5.0' or later, or "
                + "leave the version unset to use the engine's default format.");
        }

        var connectionString = Connection?.ConnectionString ?? ConnectionString;
        var configured = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : FindConnectionStringValue(connectionString, DuckDBStorageVersions.StorageCompatibilityVersionKey);
        if (configured is not null
            && !string.Equals(configured, _storageCompatibilityVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"StorageCompatibilityVersion('{_storageCompatibilityVersion}') conflicts with "
                + $"'{DuckDBStorageVersions.StorageCompatibilityVersionKey}={configured}' in the connection string. "
                + "Configure the storage version in one place.");
        }

        if (Connection is not null && configured is null && _encryptedDatabase is null)
        {
            throw new InvalidOperationException(
                "StorageCompatibilityVersion cannot be applied to a caller-supplied DbConnection because DuckDB reads "
                + "the storage version only when the database file is opened. Add "
                + $"'{DuckDBStorageVersions.StorageCompatibilityVersionKey}={_storageCompatibilityVersion}' to that "
                + "connection's connection string, or let the provider create the connection.");
        }
    }

    internal static string? FindConnectionStringValue(string connectionString, string key)
    {
        var builder = new DuckDBConnectionStringBuilder { ConnectionString = connectionString };
        return builder.TryGetValue(key, out var value) ? value?.ToString() : null;
    }

    private void ValidateEncryptedDatabase()
    {
        if (_quackOptions is not null)
        {
            throw new InvalidOperationException(
                "UseQuack and UseEncryptedDatabase cannot be combined on the same DbContext because the remote "
                + "server owns its database files. Configure encryption at rest on the Quack server instead.");
        }

        if (_duckLakeOptions is not null)
        {
            throw new InvalidOperationException(
                "UseDuckLake and UseEncryptedDatabase cannot be combined on the same DbContext because a DuckLake "
                + "catalog stores its data outside the attached DuckDB file. Encrypt DuckLake storage with the "
                + "metadata backend's and object store's own encryption.");
        }

        if (Connection is not null)
        {
            throw new InvalidOperationException(
                "UseEncryptedDatabase cannot be combined with a caller-supplied DbConnection because the provider "
                + "must own the host connection to attach the encrypted database with its key. Configure the "
                + "encrypted file through UseEncryptedDatabase and let the provider create the connection.");
        }

        var dataSource = new DuckDBConnectionStringBuilder { ConnectionString = ConnectionString }.DataSource;
        if (!IsInMemoryDataSource(dataSource))
        {
            throw new InvalidOperationException(
                "An encrypted database is attached to an in-memory DuckDB host, so the connection string's data "
                + "source must be unset or an in-memory database. Pass the encrypted file to UseEncryptedDatabase.");
        }

        // UseEncryptedDatabase normalizes the data source it sees, but a connection string applied afterwards
        // replaces it. A plain in-memory source gives every connection its own DuckDB instance, and each
        // instance would attach the encrypted file independently — including two writable attachments of the
        // same file at once — so only shared in-memory hosts are accepted.
        if (!string.IsNullOrWhiteSpace(dataSource)
            && !dataSource.Contains("?cache=shared", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"An encrypted database requires a shared in-memory host so every connection reaches the same "
                + $"attachment, but the connection string's data source is '{dataSource}'. Use "
                + $"'{DuckDBConnectionStringBuilder.InMemorySharedDataSource}', or leave the data source unset "
                + "and let the provider supply it.");
        }
    }

    private static void ValidateDuckLakeProfile(DuckLakeOptions profile)
    {
        if (profile.MetadataSource is null
            || !profile.UsesSecret && string.IsNullOrWhiteSpace(profile.MetadataSource))
        {
            throw new InvalidOperationException(
                "The DuckLake profile has no metadata source. Call UseLocalMetadata(...) or UseNamedSecret(...).");
        }

        if (profile.IsReadOnly && (profile.CreateIfNotExists || profile.AutomaticMigration))
        {
            throw new InvalidOperationException(
                "A read-only DuckLake profile cannot create a missing catalog or perform automatic catalog migration.");
        }

        if (profile.IsReadOnly && profile.DuckLakeVersion is not null)
        {
            throw new InvalidOperationException(
                $"A read-only DuckLake profile cannot select DuckLake specification '{profile.DuckLakeVersion}', "
                + "because the version applies only when a catalog is created or migrated.");
        }

        if (profile.OverrideDataPath && string.IsNullOrWhiteSpace(profile.DataPath))
        {
            throw new InvalidOperationException("OverrideDataPath requires a DuckLake data path.");
        }

        if (profile.SnapshotVersion is not null && profile.SnapshotTime is not null)
        {
            throw new InvalidOperationException(
                "A DuckLake historical profile can select either a snapshot identifier or a timestamp, not both.");
        }

        if ((profile.SnapshotVersion is not null || profile.SnapshotTime is not null) && !profile.IsReadOnly)
        {
            throw new InvalidOperationException("A DuckLake historical profile must be read-only.");
        }
    }

    /// <summary>
    ///     Returns a copy of the current instance configured with the specified value.
    /// </summary>
    /// <param name="reverseNullOrdering"><see langword="true"/> to enable reverse null ordering; otherwise, <see langword="false"/>.</param>
    internal virtual DuckDBOptionsExtension WithReverseNullOrdering(bool reverseNullOrdering)
    {
        var clone = (DuckDBOptionsExtension)Clone();

        clone.ReverseNullOrdering = reverseNullOrdering;

        return clone;
    }

    public override DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : RelationalExtensionInfo(extension)
    {
        private int? _serviceProviderHash;
        private string? _logFragment;

        private new DuckDBOptionsExtension Extension
            => (DuckDBOptionsExtension)base.Extension;

        public override bool IsDatabaseProvider
            => true;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo otherInfo
               && Extension.ReverseNullOrdering == otherInfo.Extension.ReverseNullOrdering
               && Extension.CaseInsensitiveStringSearches == otherInfo.Extension.CaseInsensitiveStringSearches
               && Extension.CaseInsensitiveStringComparisons == otherInfo.Extension.CaseInsensitiveStringComparisons
               && (Extension.EncryptedDatabase is null) == (otherInfo.Extension.EncryptedDatabase is null)
               && (Extension.DuckLakeOptions is null) == (otherInfo.Extension.DuckLakeOptions is null)
               && (Extension.QuackOptions is null) == (otherInfo.Extension.QuackOptions is null);

        public override string LogFragment
        {
            get
            {
                if (_logFragment == null)
                {
                    var builder = new StringBuilder();

                    builder.Append(base.LogFragment);

                    if (Extension.ReverseNullOrdering)
                    {
                        builder.Append(nameof(Extension.ReverseNullOrdering)).Append(' ');
                    }

                    if (Extension.CaseInsensitiveStringSearches)
                    {
                        builder.Append(nameof(Extension.CaseInsensitiveStringSearches)).Append(' ');
                    }

                    if (Extension.CaseInsensitiveStringComparisons)
                    {
                        builder.Append(nameof(Extension.CaseInsensitiveStringComparisons)).Append(' ');
                    }

                    if (Extension.EncryptedDatabase is not null)
                    {
                        builder.Append("EncryptedDatabase ");
                    }

                    if (Extension.DuckLakeOptions is not null)
                    {
                        builder.Append("DuckLake ");
                    }

                    if (Extension.QuackOptions is not null)
                    {
                        builder.Append("Quack ");
                    }

                    _logFragment = builder.ToString();
                }

                return _logFragment;
            }
        }

        public override int GetServiceProviderHashCode()
        {
            if (_serviceProviderHash == null)
            {
                var hashCode = new HashCode();

                hashCode.Add(Extension.ReverseNullOrdering);
                hashCode.Add(Extension.CaseInsensitiveStringSearches);
                hashCode.Add(Extension.CaseInsensitiveStringComparisons);
                hashCode.Add(Extension.EncryptedDatabase is not null);
                hashCode.Add(Extension.DuckLakeOptions is not null);
                hashCode.Add(Extension.QuackOptions is not null);

                _serviceProviderHash = hashCode.ToHashCode();
            }

            return _serviceProviderHash.Value;
        }

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["DuckDB"] = "1";
            debugInfo["DuckDB.EFCoreProvider:" + nameof(ReverseNullOrdering)] = Extension.ReverseNullOrdering.GetHashCode()
                .ToString(CultureInfo.InvariantCulture);
            debugInfo["DuckDB.EFCoreProvider:" + nameof(CaseInsensitiveStringSearches)] = Extension.CaseInsensitiveStringSearches
                .GetHashCode().ToString(CultureInfo.InvariantCulture);
            debugInfo["DuckDB.EFCoreProvider:" + nameof(CaseInsensitiveStringComparisons)] = Extension.CaseInsensitiveStringComparisons
                .GetHashCode().ToString(CultureInfo.InvariantCulture);
            debugInfo["DuckDB.EFCoreProvider:EncryptedDatabase"] = (Extension.EncryptedDatabase is not null).GetHashCode()
                .ToString(CultureInfo.InvariantCulture);
            debugInfo["DuckDB.EFCoreProvider:DuckLake"] = (Extension.DuckLakeOptions is not null).GetHashCode()
                .ToString(CultureInfo.InvariantCulture);
            debugInfo["DuckDB.EFCoreProvider:Quack"] = (Extension.QuackOptions is not null).GetHashCode()
                .ToString(CultureInfo.InvariantCulture);
        }
    }
}