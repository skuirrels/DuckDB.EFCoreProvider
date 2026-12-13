using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

namespace DuckDB.EFCoreProvider.Query.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
/// <remarks>
///     <para>
///         A split query runs its main query and each collection query separately, and EF matches their rows by the
///         ordering it appends to every one of them. When the page (<c>LIMIT</c>/<c>OFFSET</c>) sits in a joined
///         subquery, for example a lateral <c>Take</c> after <c>SelectMany</c> or paging pushed down before a
///         reference join, EF 10.0.16 and 11.0.1 add that ordering only to the outer query. The subquery stays
///         ordered by a non-unique expression, so each execution can choose different rows and the collections come
///         back empty or incomplete.
///     </para>
///     <para>
///         This postprocessor copies every outer ordering on a subquery column into that subquery when it is paged,
///         recursing through nested subqueries, so all of a split query's commands choose the same rows. It mirrors
///         EF Core's own fix for dotnet/efcore#39206 (#39865 on <c>release/10.0</c>) and is a no-op once EF ships it,
///         because the ordering is then already present. Single queries run once and are left unchanged.
///     </para>
/// </remarks>
public sealed class DuckDBSplitQueryPagedSubqueryOrderingPostprocessor : ExpressionVisitor
{
    /// <summary>
    ///     The shared stateless instance.
    /// </summary>
    public static DuckDBSplitQueryPagedSubqueryOrderingPostprocessor Instance { get; } = new();

    private DuckDBSplitQueryPagedSubqueryOrderingPostprocessor()
    {
    }

    /// <summary>
    ///     Applies the paged-subquery ordering to a translated query when it is a split query.
    /// </summary>
    public Expression Process(Expression query)
        => query is ShapedQueryExpression shapedQuery && SplitCollectionFinder.ContainsSplitCollection(shapedQuery.ShaperExpression)
            ? Visit(shapedQuery)
            : query;

    /// <inheritdoc />
    [return: NotNullIfNotNull(nameof(expression))]
    public override Expression? Visit(Expression? expression)
        => expression switch
        {
            ShapedQueryExpression shapedQuery => shapedQuery
                .UpdateQueryExpression(Visit(shapedQuery.QueryExpression))
                .UpdateShaperExpression(Visit(shapedQuery.ShaperExpression)),
            SelectExpression select => PropagateOrderings((SelectExpression)base.Visit(select)),
            _ => base.Visit(expression)
        };

    private static SelectExpression PropagateOrderings(SelectExpression select)
    {
        foreach (var ordering in select.Orderings)
        {
            if (ordering.Expression is ColumnExpression column)
            {
                select = PropagateToSubquery(select, column, ordering.IsAscending);
            }
        }

        return select;
    }

    // Mirrors EF Core's SelectExpression.AppendIdentifierOrderingToPagedSubquery.
    private static SelectExpression PropagateToSubquery(SelectExpression select, ColumnExpression column, bool ascending)
    {
        for (var i = 0; i < select.Tables.Count; i++)
        {
            var table = select.Tables[i];
            if (table.UnwrapJoin() is not SelectExpression subquery
                || subquery.Alias != column.TableAlias)
            {
                continue;
            }

            var projection = subquery.Projection.FirstOrDefault(p => p.Alias == column.Name);
            if (projection is null)
            {
                return select;
            }

            var updatedSubquery = subquery;
            if ((subquery.Limit is not null || subquery.Offset is not null)
                && !subquery.Orderings.Any(o => o.Expression.Equals(projection.Expression)))
            {
                updatedSubquery = updatedSubquery.Update(
                    updatedSubquery.Tables,
                    updatedSubquery.Predicate,
                    updatedSubquery.GroupBy,
                    updatedSubquery.Having,
                    updatedSubquery.Projection,
                    [.. updatedSubquery.Orderings, new OrderingExpression(projection.Expression, ascending)],
                    updatedSubquery.Offset,
                    updatedSubquery.Limit);
            }

            if (projection.Expression is ColumnExpression innerColumn)
            {
                updatedSubquery = PropagateToSubquery(updatedSubquery, innerColumn, ascending);
            }

            if (ReferenceEquals(updatedSubquery, subquery))
            {
                return select;
            }

            var tables = select.Tables.ToArray();
            tables[i] = table is JoinExpressionBase join ? join.Update(updatedSubquery) : updatedSubquery;

            return select.Update(
                tables,
                select.Predicate,
                select.GroupBy,
                select.Having,
                select.Projection,
                select.Orderings,
                select.Offset,
                select.Limit);
        }

        return select;
    }

    private sealed class SplitCollectionFinder : ExpressionVisitor
    {
        private bool _found;

        public static bool ContainsSplitCollection(Expression shaper)
        {
            var finder = new SplitCollectionFinder();
            finder.Visit(shaper);
            return finder._found;
        }

        [return: NotNullIfNotNull(nameof(expression))]
        public override Expression? Visit(Expression? expression)
        {
            if (_found)
            {
                return expression;
            }

            if (expression is RelationalSplitCollectionShaperExpression)
            {
                _found = true;
                return expression;
            }

            return base.Visit(expression);
        }
    }
}