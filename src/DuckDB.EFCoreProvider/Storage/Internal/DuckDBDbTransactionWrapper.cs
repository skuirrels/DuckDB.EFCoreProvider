using System.Data;
using System.Data.Common;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     Wraps the driver's <see cref="DbTransaction" /> to expose a concrete <see cref="IsolationLevel" />, because
///     DuckDB.NET reports <see cref="IsolationLevel.Unspecified" /> for all transactions, and to refuse to commit a
///     transaction that DuckDB has aborted.
/// </summary>
internal sealed class DuckDBDbTransactionWrapper(DbTransaction inner, IsolationLevel isolationLevel) : DbTransaction
{
    public override IsolationLevel IsolationLevel { get; } = isolationLevel;

    protected override DbConnection DbConnection => inner.Connection!;

    public override void Commit()
    {
        ThrowIfAborted(inner);
        inner.Commit();
    }

    public override void Rollback() => inner.Rollback();

    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await ThrowIfAbortedAsync(inner, cancellationToken).ConfigureAwait(false);
        await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public override Task RollbackAsync(CancellationToken cancellationToken = default) => inner.RollbackAsync(cancellationToken);

    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }

    public override ValueTask DisposeAsync() => inner.DisposeAsync();

    /// <summary>
    ///     Throws DuckDB's own error when a failed statement has aborted the transaction. DuckDB accepts
    ///     <c>COMMIT</c> there, reports success and rolls back, so the caller would believe its earlier writes were
    ///     saved.
    /// </summary>
    /// <remarks>
    ///     DuckDB has no function that reports this state. It rejects every statement in an aborted transaction, so the
    ///     cheapest one is executed. Which errors abort a transaction depends on the engine version, and a failed command
    ///     may not have gone through EF Core, so the failures themselves are not tracked. The transaction stays open for
    ///     the caller to roll back or dispose.
    /// </remarks>
    internal static void ThrowIfAborted(DbTransaction transaction)
    {
        if (transaction.Connection is not { State: ConnectionState.Open } connection)
        {
            // Committing reports the reason.
            return;
        }

        using var command = CreateProbe(connection, transaction);
        command.ExecuteScalar();
    }

    /// <inheritdoc cref="ThrowIfAborted" />
    internal static async Task ThrowIfAbortedAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction.Connection is not { State: ConnectionState.Open } connection)
        {
            return;
        }

        var command = CreateProbe(connection, transaction);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static DbCommand CreateProbe(DbConnection connection, DbTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1";
        return command;
    }
}