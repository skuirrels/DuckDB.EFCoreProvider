using DuckDB.EFCoreProvider.Diagnostics.Internal;
using DuckDB.EFCoreProvider.Extensions.Internal;
using DuckDB.EFCoreProvider.Infrastructure.Internal;
using DuckDB.EFCoreProvider.Storage.Internal;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Data.Common;

namespace DuckDB.EFCoreProvider.Extensions;

/// <summary>
///     High-throughput bulk-insert helpers backed by the DuckDB.NET <c>Appender</c> API.
/// </summary>
/// <remarks>
///     <para>
///         These methods bypass the EF Core change tracker and update pipeline and append rows directly to
///         the underlying table via DuckDB's columnar appender. This is dramatically faster than
///         <see cref="DbContext.SaveChanges()" /> for loading large batches, but it is intentionally a
///         raw fast path:
///     </para>
///     <list type="bullet">
///         <item><description>no change tracking, concurrency checks, or EF command interceptors; provider lifecycle
///             diagnostics are emitted for the complete bulk operation;</description></item>
///         <item><description>store-generated values are limited to keys: on native DuckDB, a generated primary key or
///             <c>UseAutoIncrement()</c> property that still holds its default value is reserved from the column default
///             (for example its sequence) and written back to the entity before the row is appended; every other
///             mapped column must be given a value;</description></item>
///         <item><description>the target table must already exist;</description></item>
///         <item><description>with <c>EnableRetryOnFailure()</c> and no active transaction, the whole call runs in a
///             provider-owned transaction and is replayed after a write-write conflict; an input that is not a
///             collection is buffered first so a replay sees the same entities, and a very large load then commits
///             as one transaction instead of in autocommit chunks;</description></item>
///         <item><description>EF column mappings and value converters are applied; shadow properties,
///             computed/generated columns, and unmapped columns are not supported.</description></item>
///     </list>
///     <para>
///         The per-call setup (resolving the physical column order and compiling the row writer) is
///         cached per entity type + table, so repeated bulk-insert calls avoid that fixed overhead.
///     </para>
/// </remarks>
public static class DuckDBBulkExtensions
{
    /// <summary>
    ///     Bulk-inserts the supplied entities into their mapped table using the DuckDB appender.
    /// </summary>
    /// <returns>The number of rows appended.</returns>
    public static int BulkInsert<TEntity>(this DbContext context, IEnumerable<TEntity> entities)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entities);

        return DuckDBRetryableWrite.Execute(context, entities, static (attemptContext, items) => BulkInsertAttempt(attemptContext, items));
    }

    private static int BulkInsertAttempt<TEntity>(DbContext context, IEnumerable<TEntity> entities)
        where TEntity : class
    {
        var operation = DuckDBOperationDiagnostics.StartCommand(
            context,
            DuckDBProviderOperation.BulkInsert,
            nameof(BulkInsert),
            typeof(TEntity).Name);

        try
        {
            var (entityType, table, schema) = ResolveTarget(context, typeof(TEntity));
            entities = DuckDBClientKeyAssignment.Assign(context, entityType, entities);
            var dbConnection = context.Database.GetDbConnection();
            var openedHere = dbConnection.State != ConnectionState.Open;

            if (openedHere)
            {
                context.Database.OpenConnection();
            }

            int count;
            try
            {
                if (dbConnection is QuackDbConnection
                    {
                        EngineCapabilities.SupportsRemoteBulkInsert: true
                    } quackConnection)
                {
                    var plan = DuckDBBulkInsertPlanner<TEntity>.GetOrCreate(
                        quackConnection,
                        entityType,
                        table,
                        schema,
                        quackConnection.EngineCapabilities.SupportsBulkInsertKeyReservation);
                    count = AppendRemote(
                        quackConnection,
                        plan,
                        entities,
                        context.GetService<ISqlGenerationHelper>(),
                        CancellationToken.None);
                }
                else
                {
                    var connection = dbConnection as DuckDBConnection
                        ?? throw UnexpectedConnection(dbConnection);
                    var plan = DuckDBBulkInsertPlanner<TEntity>.GetOrCreate(
                        connection!,
                        entityType,
                        table,
                        schema,
                        context.GetService<IDuckDBEngineCapabilities>().SupportsBulkInsertKeyReservation);
                    count = Append(connection!, plan, entities);
                }
            }
            finally
            {
                if (openedHere)
                {
                    context.Database.CloseConnection();
                }
            }

            operation.Complete(count);
            return count;
        }
        catch (Exception exception)
        {
            operation.Fail(exception);
            throw;
        }
    }

    /// <summary>
    ///     Asynchronously bulk-inserts the supplied entities into their mapped table using the DuckDB appender.
    /// </summary>
    /// <returns>The number of rows appended.</returns>
    public static async Task<int> BulkInsertAsync<TEntity>(
        this DbContext context,
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entities);

        return await DuckDBRetryableWrite.ExecuteAsync(
            context,
            entities,
            static (attemptContext, items, token) => BulkInsertAttemptAsync(attemptContext, items, token),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> BulkInsertAttemptAsync<TEntity>(
        DbContext context,
        IEnumerable<TEntity> entities,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var operation = DuckDBOperationDiagnostics.StartCommand(
            context,
            DuckDBProviderOperation.BulkInsert,
            nameof(BulkInsert),
            typeof(TEntity).Name);

        try
        {
            var (entityType, table, schema) = ResolveTarget(context, typeof(TEntity));
            entities = DuckDBClientKeyAssignment.Assign(context, entityType, entities);
            var dbConnection = context.Database.GetDbConnection();
            var openedHere = dbConnection.State != ConnectionState.Open;

            if (openedHere)
            {
                await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            }

            int count;
            try
            {
                if (dbConnection is QuackDbConnection
                    {
                        EngineCapabilities.SupportsRemoteBulkInsert: true
                    } quackConnection)
                {
                    var plan = DuckDBBulkInsertPlanner<TEntity>.GetOrCreate(
                        quackConnection,
                        entityType,
                        table,
                        schema,
                        quackConnection.EngineCapabilities.SupportsBulkInsertKeyReservation);
                    count = AppendRemote(
                        quackConnection,
                        plan,
                        entities,
                        context.GetService<ISqlGenerationHelper>(),
                        cancellationToken);
                }
                else
                {
                    var connection = dbConnection as DuckDBConnection
                        ?? throw UnexpectedConnection(dbConnection);
                    var plan = DuckDBBulkInsertPlanner<TEntity>.GetOrCreate(
                        connection!,
                        entityType,
                        table,
                        schema,
                        context.GetService<IDuckDBEngineCapabilities>().SupportsBulkInsertKeyReservation);
                    count = Append(connection!, plan, entities);
                }
            }
            finally
            {
                if (openedHere)
                {
                    await context.Database.CloseConnectionAsync().ConfigureAwait(false);
                }
            }

            operation.Complete(count);
            return count;
        }
        catch (Exception exception)
        {
            operation.Fail(exception);
            throw;
        }
    }

    private static int Append<TEntity>(
        DuckDBConnection connection,
        DuckDBBulkInsertPlan<TEntity> plan,
        IEnumerable<TEntity> entities)
        where TEntity : class
    {
        using var appender = connection.CreateAppender(plan.Schema, plan.Table);
        if (plan.KeyReservations.Count > 0)
        {
            return AppendWithReservedKeys(connection, appender, plan, entities);
        }

        var count = 0;
        foreach (var entity in entities)
        {
            appender.AppendRow(entity, plan.WriteRow);
            count++;
        }

        return count;
    }

    /// <summary>
    ///     Appends rows in chunks, reserving database-generated keys for each chunk before its rows are written,
    ///     so the supplied entities carry their keys once the call returns.
    /// </summary>
    private static int AppendWithReservedKeys<TEntity>(
        DuckDBConnection connection,
        DuckDBAppender appender,
        DuckDBBulkInsertPlan<TEntity> plan,
        IEnumerable<TEntity> entities)
        where TEntity : class
    {
        var chunk = new TEntity[KeyReservationChunkSize];
        var buffered = 0;
        var count = 0;

        foreach (var entity in entities)
        {
            chunk[buffered++] = entity;
            if (buffered == chunk.Length)
            {
                count += AppendChunk(connection, appender, plan, chunk, buffered);
                buffered = 0;
            }
        }

        if (buffered > 0)
        {
            count += AppendChunk(connection, appender, plan, chunk, buffered);
        }

        return count;
    }

    private static int AppendChunk<TEntity>(
        DuckDBConnection connection,
        DuckDBAppender appender,
        DuckDBBulkInsertPlan<TEntity> plan,
        TEntity[] chunk,
        int count)
        where TEntity : class
    {
        foreach (var reservation in plan.KeyReservations)
        {
            reservation.Apply(connection, chunk, count);
        }

        for (var i = 0; i < count; i++)
        {
            appender.AppendRow(chunk[i], plan.WriteRow);
        }

        Array.Clear(chunk, 0, count);
        return count;
    }

    private static IEnumerable<TEntity> ReserveKeysInChunks<TEntity>(
        DbConnection connection,
        DuckDBBulkInsertPlan<TEntity> plan,
        IEnumerable<TEntity> entities)
        where TEntity : class
    {
        var chunk = new TEntity[KeyReservationChunkSize];
        var buffered = 0;
        foreach (var entity in entities)
        {
            chunk[buffered++] = entity;
            if (buffered == chunk.Length)
            {
                foreach (var reserved in ReserveChunk(connection, plan, chunk, buffered))
                {
                    yield return reserved;
                }

                buffered = 0;
            }
        }

        if (buffered > 0)
        {
            foreach (var reserved in ReserveChunk(connection, plan, chunk, buffered))
            {
                yield return reserved;
            }
        }
    }

    private static TEntity[] ReserveChunk<TEntity>(
        DbConnection connection,
        DuckDBBulkInsertPlan<TEntity> plan,
        TEntity[] chunk,
        int count)
        where TEntity : class
    {
        foreach (var reservation in plan.KeyReservations)
        {
            reservation.Apply(connection, chunk, count);
        }

        var reserved = chunk[..count];
        Array.Clear(chunk, 0, count);
        return reserved;
    }

    // Large enough that reservation queries are a small fraction of append time, small enough to keep the
    // buffered entity references bounded for streamed sources.
    private const int KeyReservationChunkSize = 8192;

    // Bounds the size of one rendered statement, which holds every value as SQL text.
    private const int RemoteValuesBatchSize = 1000;

    private static NotSupportedException UnexpectedConnection(DbConnection connection)
        => new(
            $"BulkInsert requires the connection selected by the configured DuckDB engine capabilities, " +
            $"but found '{connection.GetType().Name}'.");

    private static int AppendRemote<TEntity>(
        QuackDbConnection connection,
        DuckDBBulkInsertPlan<TEntity> plan,
        IEnumerable<TEntity> entities,
        ISqlGenerationHelper sqlGenerationHelper,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        // The plan is cached, so the server's columns are read again for each call.
        var serverColumns = DuckDBBulkInsertPlanner<TEntity>.GetColumns(connection, plan.Table, plan.Schema, database: null);
        var attachedColumns = serverColumns.Any(column => QuackBulkInsertPlanner.ReadsSequence(column.Default))
            ? null
            : QuackBulkInsertPlanner.GetAttachedColumns(connection, sqlGenerationHelper, plan.Schema, plan.Table);
        return QuackBulkInsertPlanner.CanSendTypedChunks(serverColumns, attachedColumns)
            ? AppendThroughAttachedCatalog(connection, plan, entities, sqlGenerationHelper)
            : InsertRemoteValues(connection, plan, entities, sqlGenerationHelper, cancellationToken);
    }

    /// <summary>
    ///     Sends the rows as <c>INSERT ... VALUES</c> statements that the server binds itself. An insert that needs
    ///     more than one statement runs in a remote transaction, so that it stays all-or-nothing.
    /// </summary>
    private static int InsertRemoteValues<TEntity>(
        QuackDbConnection connection,
        DuckDBBulkInsertPlan<TEntity> plan,
        IEnumerable<TEntity> entities,
        ISqlGenerationHelper sqlGenerationHelper,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var renderer = new DuckDBUpsertSqlRenderer(sqlGenerationHelper);
        if (plan.KeyReservations.Count > 0)
        {
            entities = ReserveKeysInChunks(connection, plan, entities);
        }

        DbTransaction? transaction = null;
        try
        {
            var count = 0;
            var batch = new List<TEntity>();
            foreach (var entity in entities)
            {
                if (batch.Count == RemoteValuesBatchSize)
                {
                    if (transaction is null && !connection.HasActiveTransaction)
                    {
                        transaction = connection.BeginTransaction();
                    }

                    InsertBatch(batch);
                    count += batch.Count;
                    batch.Clear();
                }

                batch.Add(entity);
            }

            if (batch.Count > 0)
            {
                InsertBatch(batch);
                count += batch.Count;
            }

            if (transaction is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
            }

            return count;
        }
        finally
        {
            transaction?.Dispose();
        }

        void InsertBatch(List<TEntity> rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.CommandText = renderer.RenderInsertValues(
                plan.Table,
                plan.Schema,
                plan.Columns,
                plan.ValueAccessors,
                rows);
            command.ExecuteNonQuery();
        }
    }

    private static int AppendThroughAttachedCatalog<TEntity>(
        QuackDbConnection connection,
        DuckDBBulkInsertPlan<TEntity> plan,
        IEnumerable<TEntity> entities,
        ISqlGenerationHelper sqlGenerationHelper)
        where TEntity : class
    {
        var temporaryTable = $"__duckdb_quack_bulk_{Guid.NewGuid():N}";
        var delimitedTemporaryTable = sqlGenerationHelper.DelimitIdentifier(temporaryTable);
        var delimitedTarget = string.Join(
            ".",
            sqlGenerationHelper.DelimitIdentifier(connection.RemoteCatalogName),
            sqlGenerationHelper.DelimitIdentifier(plan.Schema),
            sqlGenerationHelper.DelimitIdentifier(plan.Table));
        var columns = string.Join(", ", plan.Columns.Select(sqlGenerationHelper.DelimitIdentifier));

        var failed = true;
        try
        {
            ExecuteDirect(
                connection.InnerConnection,
                $"CREATE TEMPORARY TABLE {delimitedTemporaryTable} AS SELECT {columns} FROM {delimitedTarget} WHERE false;");

            // Generated keys are reserved from the remote column default, so the remote sequence advances exactly
            // as an INSERT through SaveChanges would advance it.
            if (plan.KeyReservations.Count > 0)
            {
                entities = ReserveKeysInChunks(connection, plan, entities);
            }

            var count = 0;
            using (var appender = connection.InnerConnection.CreateAppender(temporaryTable))
            {
                foreach (var entity in entities)
                {
                    appender.AppendRow(entity, plan.WriteRow);
                    count++;
                }
            }

            ExecuteDirect(
                connection.InnerConnection,
                $"INSERT INTO {delimitedTarget} ({columns}) SELECT {columns} FROM {delimitedTemporaryTable};");
            failed = false;
            return count;
        }
        finally
        {
            ExecuteDirect(
                connection.InnerConnection,
                $"DROP TABLE IF EXISTS {delimitedTemporaryTable};",
                suppressFailure: failed);
        }
    }

    private static void ExecuteDirect(DuckDBConnection connection, string commandText, bool suppressFailure = false)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = commandText;
            command.ExecuteNonQuery();
        }
        catch when (suppressFailure)
        {
        }
    }

    private static (IEntityType EntityType, string Table, string Schema) ResolveTarget(DbContext context, Type clrType)
    {
        var entityType = context.Model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"'{clrType.Name}' is not part of the model.");

        var table = entityType.GetTableName()
            ?? throw new InvalidOperationException($"'{clrType.Name}' is not mapped to a table; bulk insert is not supported.");
        var schema = entityType.GetSchema() ?? "main";

        return (entityType, table, schema);
    }
}