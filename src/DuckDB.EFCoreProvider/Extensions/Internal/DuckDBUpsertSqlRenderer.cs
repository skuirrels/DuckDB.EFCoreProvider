using DuckDB.EFCoreProvider.Infrastructure.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using System.Collections.Immutable;
using System.Text;

namespace DuckDB.EFCoreProvider.Extensions.Internal;

internal sealed class DuckDBUpsertSqlRenderer(ISqlGenerationHelper sqlGenerationHelper)
{
    private const string CardinalityError =
        "The upsert conflict target matched multiple existing rows; logical key uniqueness is required.";

    internal string RenderCreateTemporaryTable(DuckDBUpsertPlan plan, string temporaryTable)
        => RenderCreateStagingTable(plan, temporaryTable, temporary: true);

    internal string RenderCreateStagingTable(
        DuckDBUpsertPlan plan,
        string stagingTable,
        bool temporary,
        string? stagingSchema = null)
    {
        var insertColumnList = RenderColumnList(plan.InsertColumns);
        var stagingTarget = temporary ? Delimit(stagingTable) : Delimit(stagingTable, stagingSchema);
        return $"CREATE {(temporary ? "TEMPORARY " : string.Empty)}TABLE {stagingTarget} AS SELECT {insertColumnList} "
               + $"FROM {Delimit(plan.Table, plan.Schema)} WHERE false;";
    }

    internal string RenderUpsertFromTemporaryTable(
        DuckDBUpsertPlan plan,
        string temporaryTable,
        string? temporarySchema = null)
        => plan.Strategy switch
        {
            DuckDBUpsertStrategy.InsertOnConflict => RenderInsertOnConflict(plan, temporaryTable, temporarySchema),
            DuckDBUpsertStrategy.Merge => RenderMerge(plan, temporaryTable, temporarySchema),
            _ => throw new NotSupportedException($"DuckDB upsert strategy '{plan.Strategy}' is not supported."),
        };

    internal string RenderUpsertBatch(
        DuckDBUpsertPlan plan,
        string temporaryTable,
        string? temporarySchema = null)
        => RenderUpsertFromTemporaryTable(plan, temporaryTable, temporarySchema)
           + " " + RenderClearStagingTable(temporaryTable, temporarySchema);

    internal string RenderClearStagingTable(string stagingTable, string? stagingSchema = null)
        => $"DELETE FROM {Delimit(stagingTable, stagingSchema)};";

    // Returns one row per staged row, in append (input) order: the number of stored rows that match it on
    // the conflict target, then the stored value of each read-back column. A staged row whose conflict
    // target contains NULL matches nothing, and duplicate logical keys match more than once; callers only
    // assign values from rows with exactly one match.
    internal string RenderReadBack(DuckDBUpsertPlan plan, string stagingTable, string? stagingSchema = null)
    {
        var stagedAlias = Delimit("__duckdb_upsert_staged");
        var storedAlias = Delimit("__duckdb_upsert_stored");
        return new StringBuilder()
            .Append("SELECT count(")
            .Append(Qualify(storedAlias, plan.ConflictColumns[0]))
            .Append(')')
            .AppendJoin(string.Empty, plan.ReadBackColumns.Select(column => $", any_value({Qualify(storedAlias, column)})"))
            .Append(" FROM ")
            .Append(Delimit(stagingTable, stagingSchema))
            .Append(" AS ")
            .Append(stagedAlias)
            .Append(" LEFT JOIN ")
            .Append(Delimit(plan.Table, plan.Schema))
            .Append(" AS ")
            .Append(storedAlias)
            .Append(" ON ")
            .AppendJoin(
                " AND ",
                plan.ConflictColumns.Select(column => $"{Qualify(storedAlias, column)} = {Qualify(stagedAlias, column)}"))
            .Append(" GROUP BY ")
            .Append(stagedAlias)
            .Append(".rowid ORDER BY ")
            .Append(stagedAlias)
            .Append(".rowid;")
            .ToString();
    }

    internal string RenderDropTemporaryTable(string temporaryTable, string? temporarySchema = null)
        => $"DROP TABLE IF EXISTS {Delimit(temporaryTable, temporarySchema)};";

    internal string RenderInsertValues<TEntity>(
        DuckDBUpsertPlan plan,
        string stagingTable,
        string? stagingSchema,
        IReadOnlyList<TEntity> entities)
        where TEntity : class
    {
        if (plan.ValueAccessors.Length != plan.InsertColumns.Length)
        {
            throw new InvalidOperationException("The configured upsert plan does not contain remote value accessors.");
        }

        return RenderInsertValues(stagingTable, stagingSchema, plan.InsertColumns, plan.ValueAccessors, entities);
    }

    internal string RenderInsertValues<TEntity>(
        string table,
        string? schema,
        IReadOnlyList<string> columns,
        ImmutableArray<DuckDBUpsertValueAccessor> valueAccessors,
        IReadOnlyList<TEntity> entities)
        where TEntity : class
    {
        if (entities.Count == 0)
        {
            throw new ArgumentException("At least one entity is required.", nameof(entities));
        }

        var sql = new StringBuilder()
            .Append("INSERT INTO ")
            .Append(Delimit(table, schema))
            .Append(" (")
            .Append(RenderColumnList(columns))
            .Append(") VALUES ");
        for (var rowIndex = 0; rowIndex < entities.Count; rowIndex++)
        {
            if (rowIndex > 0)
            {
                sql.Append(", ");
            }

            sql.Append('(');
            for (var columnIndex = 0; columnIndex < valueAccessors.Length; columnIndex++)
            {
                if (columnIndex > 0)
                {
                    sql.Append(", ");
                }

                sql.Append(valueAccessors[columnIndex].GenerateSqlLiteral(entities[rowIndex]));
            }

            sql.Append(')');
        }

        return sql.Append(';').ToString();
    }

    private string RenderInsertOnConflict(
        DuckDBUpsertPlan plan,
        string temporaryTable,
        string? temporarySchema)
    {
        var insertColumnList = RenderColumnList(plan.InsertColumns);
        var conflictSuffix = new StringBuilder()
            .Append(" ON CONFLICT (")
            .AppendJoin(", ", plan.ConflictColumns.Select(Delimit))
            .Append(')')
            .Append(plan.UpdateColumns.Length == 0
                ? " DO NOTHING"
                : " DO UPDATE SET " + string.Join(
                    ", ",
                    plan.UpdateColumns.Select(column => $"{Delimit(column)} = excluded.{Delimit(column)}")))
            .ToString();

        return $"INSERT INTO {Delimit(plan.Table, plan.Schema)} ({insertColumnList}) "
               + $"SELECT {insertColumnList} FROM {RenderStagedSource(plan, temporaryTable, temporarySchema)}{conflictSuffix};";
    }

    // ON CONFLICT DO UPDATE and MERGE apply only one staged row per conflict key, and which duplicate
    // they pick is engine-defined. Appended rowids preserve input order, so updating shapes retain the
    // greatest rowid and key-only MERGE shapes retain the least. Native key-only ON CONFLICT DO NOTHING
    // already keeps the first row and can skip the window scan.
    private string RenderStagedSource(
        DuckDBUpsertPlan plan,
        string temporaryTable,
        string? temporarySchema)
    {
        if (plan.InputMode == DuckDBUpsertInputMode.DistinctConflictTargets
            || plan.UpdateColumns.Length == 0 && plan.Strategy == DuckDBUpsertStrategy.InsertOnConflict)
        {
            return Delimit(temporaryTable, temporarySchema);
        }

        var insertColumnList = RenderColumnList(plan.InsertColumns);
        var rowNumber = Delimit("__duckdb_upsert_row_number");
        return $"(SELECT {insertColumnList} FROM (SELECT {insertColumnList}, "
               + $"row_number() OVER (PARTITION BY {RenderColumnList(plan.ConflictColumns)} ORDER BY rowid "
               + $"{(plan.UpdateColumns.Length == 0 ? "ASC" : "DESC")}) AS {rowNumber} "
               + $"FROM {Delimit(temporaryTable, temporarySchema)}) AS {Delimit("__duckdb_upsert_ranked")} "
               + $"WHERE {rowNumber} = 1)";
    }

    private string RenderMerge(DuckDBUpsertPlan plan, string temporaryTable, string? temporarySchema)
    {
        var targetAlias = Delimit("target");
        var sourceAlias = Delimit("source");
        var insertColumnList = RenderColumnList(plan.InsertColumns);
        var stagedSource = RenderStagedSource(plan, temporaryTable, temporarySchema);
        var source = plan.RequiresTargetCardinalityValidation
            ? RenderCardinalityValidatedSource(plan, stagedSource)
            : stagedSource;
        var matchPredicates = plan.ConflictColumns.Select(
            column => $"{Qualify(targetAlias, column)} = {Qualify(sourceAlias, column)}");
        var updateAssignments = plan.UpdateColumns.Select(
            column => $"{Delimit(column)} = {Qualify(sourceAlias, column)}");
        var sourceValues = plan.InsertColumns.Select(column => Qualify(sourceAlias, column));

        var sql = new StringBuilder()
            .Append("MERGE INTO ")
            .Append(Delimit(plan.Table, plan.Schema))
            .Append(" AS ")
            .Append(targetAlias)
            .Append(" USING ")
            .Append(source)
            .Append(" AS ")
            .Append(sourceAlias)
            .Append(" ON ")
            .AppendJoin(" AND ", matchPredicates);

        if (plan.UpdateColumns.Length > 0)
        {
            sql.Append(" WHEN MATCHED THEN UPDATE SET ").AppendJoin(", ", updateAssignments);
        }

        return sql
            .Append(" WHEN NOT MATCHED THEN INSERT (")
            .Append(insertColumnList)
            .Append(") VALUES (")
            .AppendJoin(", ", sourceValues)
            .Append(");")
            .ToString();
    }

    private string RenderCardinalityValidatedSource(DuckDBUpsertPlan plan, string stagedSource)
    {
        var incomingAlias = Delimit("__duckdb_upsert_incoming");
        var existingAlias = Delimit("__duckdb_upsert_existing");
        var stagedAlias = Delimit("__duckdb_upsert_staged");
        var duplicateKeysAlias = Delimit("__duckdb_upsert_duplicate_keys");
        var guardAlias = Delimit("__duckdb_upsert_cardinality_guard");
        var validColumn = Delimit("__duckdb_upsert_cardinality_valid");
        var matches = plan.ConflictColumns.Select(
            column => $"{Qualify(existingAlias, column)} = {Qualify(stagedAlias, column)}");
        var existingConflictColumns = plan.ConflictColumns.Select(column => Qualify(existingAlias, column));

        return new StringBuilder()
            .Append("(SELECT ")
            .Append(incomingAlias)
            .Append(".* FROM ")
            .Append(stagedSource)
            .Append(" AS ")
            .Append(incomingAlias)
            .Append(" CROSS JOIN (SELECT CASE WHEN count(*) > 0 THEN error('")
            .Append(CardinalityError)
            .Append("') ELSE true END AS ")
            .Append(validColumn)
            .Append(" FROM (SELECT ")
            .AppendJoin(", ", existingConflictColumns)
            .Append(" FROM ")
            .Append(Delimit(plan.Table, plan.Schema))
            .Append(" AS ")
            .Append(existingAlias)
            .Append(" SEMI JOIN ")
            .Append(stagedSource)
            .Append(" AS ")
            .Append(stagedAlias)
            .Append(" ON ")
            .AppendJoin(" AND ", matches)
            .Append(" GROUP BY ")
            .AppendJoin(", ", existingConflictColumns)
            .Append(" HAVING count(*) > 1 LIMIT 1) AS ")
            .Append(duplicateKeysAlias)
            .Append(") AS ")
            .Append(guardAlias)
            .Append(" WHERE ")
            .Append(guardAlias)
            .Append('.')
            .Append(validColumn)
            .Append(')')
            .ToString();
    }

    private string RenderColumnList(IReadOnlyList<string> columns)
        => string.Join(", ", columns.Select(Delimit));

    private string Qualify(string delimitedAlias, string column)
        => $"{delimitedAlias}.{Delimit(column)}";

    private string Delimit(string identifier)
        => sqlGenerationHelper.DelimitIdentifier(identifier);

    private string Delimit(string identifier, string? schema)
        => sqlGenerationHelper.DelimitIdentifier(identifier, schema);
}