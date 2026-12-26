using Microsoft.EntityFrameworkCore.Query;
using System.Linq.Expressions;

namespace DuckDB.EFCoreProvider.Query.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBQueryTranslationPostprocessor : RelationalQueryTranslationPostprocessor
{
    // Both visitors are stateless, so a single shared instance is safe across compilations.
    private static readonly DuckDBUnnestPostprocessor UnnestPostprocessor = new();
    private static readonly DuckDBWholeStructProjectionExpressionVisitor WholeStructProjectionVisitor = new();

    private readonly bool _caseInsensitiveStringComparisons;

    public DuckDBQueryTranslationPostprocessor(
        QueryTranslationPostprocessorDependencies dependencies,
        RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
        RelationalQueryCompilationContext queryCompilationContext)
        : base(dependencies, relationalDependencies, queryCompilationContext)
    {
    }

    public DuckDBQueryTranslationPostprocessor(
        QueryTranslationPostprocessorDependencies dependencies,
        RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
        RelationalQueryCompilationContext queryCompilationContext,
        bool caseInsensitiveStringComparisons)
        : this(dependencies, relationalDependencies, queryCompilationContext)
    {
        _caseInsensitiveStringComparisons = caseInsensitiveStringComparisons;
    }

    /// <inheritdoc />
    protected override Expression ProcessTypeMappings(Expression expression)
    {
        return new DuckDBTypeMappingPostprocessor(
                Dependencies,
                RelationalDependencies,
                (RelationalQueryCompilationContext)QueryCompilationContext)
            .Process(expression);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Base postprocessing applies the final projections immediately before pruning and rewrites table aliases
    ///     immediately after it. Grouping sets and ASOF joins are applied here because only at this point is every SELECT immutable
    ///     while still holding the GROUP BY terms and join predicates recorded during translation.
    /// </remarks>
    protected override Expression Prune(Expression query)
    {
        if (QueryCompilationContext is DuckDBQueryCompilationContext { GroupingSets.Count: > 0 } duckDBContext)
        {
            query = new DuckDBGroupingSetsPostprocessor(duckDBContext.GroupingSets).Process(query);
        }

        if (QueryCompilationContext is DuckDBQueryCompilationContext { AsOfJoins.Count: > 0 } asOfContext)
        {
            query = new DuckDBAsOfJoinPostprocessor(asOfContext.AsOfJoins, RelationalDependencies.SqlExpressionFactory)
                .Process(query);
        }

        return base.Prune(query);
    }

    /// <inheritdoc />
    public override Expression Process(Expression query)
    {
        var result = base.Process(query);

        result = DuckDBSplitQueryPagedSubqueryOrderingPostprocessor.Instance.Process(result);
        result = new DuckDBTierPartitionPruningExpressionVisitor(
                QueryCompilationContext.Model,
                RelationalDependencies.SqlExpressionFactory,
                RelationalDependencies.TypeMappingSource)
            .Visit(result);
        result = UnnestPostprocessor.Visit(result);
        result = new DuckDBStructFieldRewritingExpressionVisitor().Visit(result);
        result = WholeStructProjectionVisitor.Visit(result);
        result = new DuckDBStructItselfNullCheckRewritingExpressionVisitor(RelationalDependencies.SqlExpressionFactory)
            .Visit(result);
        result = new DuckDBFileSourceQueryRootRewritingExpressionVisitor(RelationalDependencies.SqlExpressionFactory)
            .Visit(result);
        result = new DuckDBUpdateJoinFlatteningExpressionVisitor(RelationalDependencies.SqlExpressionFactory)
            .Visit(result);

        if (_caseInsensitiveStringComparisons)
        {
            result = new DuckDBCaseInsensitiveComparisonExpressionVisitor(RelationalDependencies.SqlExpressionFactory)
                .Visit(result);
        }

        return result;
    }
}