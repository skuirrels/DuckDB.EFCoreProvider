using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBRelationalTransaction : RelationalTransaction
{
    public DuckDBRelationalTransaction(
        IRelationalConnection connection,
        DbTransaction transaction,
        Guid transactionId,
        IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger,
        bool transactionOwned,
        ISqlGenerationHelper sqlGenerationHelper)
        : base(connection, transaction, transactionId, logger, transactionOwned, sqlGenerationHelper)
    {
    }

    /// <summary>
    ///     Returns <see langword="false" />, because DuckDB does not support savepoints.
    /// </summary>
    public override bool SupportsSavepoints => false;

    /// <inheritdoc />
    /// <remarks>
    ///     Throws when an earlier error has aborted the transaction, instead of reporting a commit that saved nothing.
    /// </remarks>
    public override void Commit()
    {
        if (IsExternal(out var transaction))
        {
            DuckDBDbTransactionWrapper.ThrowIfAborted(transaction);
        }

        base.Commit();
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Throws when an earlier error has aborted the transaction, instead of reporting a commit that saved nothing.
    /// </remarks>
    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (IsExternal(out var transaction))
        {
            await DuckDBDbTransactionWrapper.ThrowIfAbortedAsync(transaction, cancellationToken).ConfigureAwait(false);
        }

        await base.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // A transaction started by the application on the driver's connection and passed to UseTransaction. The provider's
    // own transactions are wrapped and check themselves, also when they are committed through GetDbTransaction().
    private bool IsExternal(out DbTransaction transaction)
    {
        transaction = this.GetDbTransaction();
        return transaction is not DuckDBDbTransactionWrapper;
    }
}