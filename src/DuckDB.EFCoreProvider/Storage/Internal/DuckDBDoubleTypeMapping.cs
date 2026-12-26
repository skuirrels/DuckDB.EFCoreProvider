using DuckDB.EFCoreProvider.Extensions.Internal;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using System.Globalization;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBDoubleTypeMapping : DoubleTypeMapping
{
    /// <summary>
    ///     The default mapping, which compiled models clone from.
    /// </summary>
    public static new DuckDBDoubleTypeMapping Default { get; } = new();

    public DuckDBDoubleTypeMapping() : base("DOUBLE", System.Data.DbType.Double)
    {
    }

    protected DuckDBDoubleTypeMapping(RelationalTypeMappingParameters parameters) : base(parameters)
    {
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters)
    {
        return new DuckDBDoubleTypeMapping(parameters);
    }

    /// <inheritdoc />
    protected override string GenerateNonNullSqlLiteral(object value)
    {
        // DuckDB reads a bare NaN or Infinity as a column name.
        var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        return double.IsFinite(number)
            ? base.GenerateNonNullSqlLiteral(value)
            : $"'{number.ToString(CultureInfo.InvariantCulture)}'::DOUBLE";
    }

    /// <inheritdoc />
    protected override void ConfigureParameter(DbParameter parameter)
    {
        parameter.ConfigureNameAndMetadata(this);
        base.ConfigureParameter(parameter);
    }
}