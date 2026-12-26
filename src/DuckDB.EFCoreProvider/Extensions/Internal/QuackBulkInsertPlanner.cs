using DuckDB.EFCoreProvider.Infrastructure.Internal;
using DuckDB.EFCoreProvider.Storage.Internal;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore.Storage;

namespace DuckDB.EFCoreProvider.Extensions.Internal;

/// <summary>Decides how the rows of a Quack bulk insert reach the server.</summary>
internal static class QuackBulkInsertPlanner
{
    /// <summary>
    ///     Whether the rows can travel as typed chunks through the attached catalog. Otherwise the insert has to be sent
    ///     as SQL for the server to bind.
    /// </summary>
    internal static bool CanSendTypedChunks(
        QuackDbConnection connection,
        ISqlGenerationHelper sqlGenerationHelper,
        string schema,
        string table,
        IReadOnlyList<(string Name, string? Default)> serverColumns)
        => CanUseAttachedCatalog(connection.EngineCapabilities, connection.HasActiveTransaction)
            && !serverColumns.Any(column => ReadsSequence(column.Default))
            && CanSendTypedChunks(serverColumns, GetAttachedColumns(connection, sqlGenerationHelper, schema, table));

    /// <summary>
    ///     Whether a statement against the attached catalog runs in the caller's transaction, if there is one.
    /// </summary>
    internal static bool CanUseAttachedCatalog(IDuckDBEngineCapabilities capabilities, bool hasActiveTransaction)
        => !hasActiveTransaction || capabilities.SupportsRemoteBulkInsertInTransaction;

    /// <summary>
    ///     Whether the attached catalog describes the server's table well enough to send typed chunks for it.
    /// </summary>
    /// <remarks>
    ///     The attached catalog is the server's catalog as it was when the connection attached. DuckDB binds the insert
    ///     against it and then sends the chunks by position, so a table whose columns have changed since would fail or
    ///     store values in the wrong columns. DuckDB also binds every column default, even though a bulk insert supplies
    ///     every column, and a sequence that a default draws from exists only on the server.
    /// </remarks>
    internal static bool CanSendTypedChunks(
        IReadOnlyList<(string Name, string? Default)> serverColumns,
        IReadOnlyList<string>? attachedColumns)
        => attachedColumns is not null
            && !serverColumns.Any(column => ReadsSequence(column.Default))
            && serverColumns.Select(column => column.Name).SequenceEqual(attachedColumns, StringComparer.Ordinal);

    /// <summary>The target's columns in the attached catalog, or <see langword="null" /> if it does not hold the table.</summary>
    internal static IReadOnlyList<string>? GetAttachedColumns(
        QuackDbConnection connection,
        ISqlGenerationHelper sqlGenerationHelper,
        string schema,
        string table)
    {
        using var command = connection.InnerConnection.CreateCommand();

        // DuckDB 1.5 does not list the tables of an attached Quack catalog in duckdb_columns().
        command.CommandText = "DESCRIBE " + string.Join(
            ".",
            sqlGenerationHelper.DelimitIdentifier(connection.RemoteCatalogName),
            sqlGenerationHelper.DelimitIdentifier(schema),
            sqlGenerationHelper.DelimitIdentifier(table)) + ";";
        try
        {
            var columns = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                columns.Add(reader.GetString(0));
            }

            return columns;
        }
        catch (DuckDBException exception) when (IsMissingFromCatalog(exception))
        {
            return null;
        }
    }

    // A match inside a string literal only sends the rows by the slower route, which accepts every target.
    internal static bool ReadsSequence(string? columnDefault)
        => columnDefault is not null
            && (columnDefault.Contains("nextval", StringComparison.OrdinalIgnoreCase)
                || columnDefault.Contains("currval", StringComparison.OrdinalIgnoreCase));

    // The driver reports errors raised while binding without their DuckDB error type.
    private static bool IsMissingFromCatalog(DuckDBException exception)
        => exception.Message.StartsWith("Catalog Error:", StringComparison.Ordinal);
}