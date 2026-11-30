using DuckDB.EFCoreProvider.Extensions.Internal;
using DuckDB.NET.Native;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Json;
using System.Data;
using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBTimestampTypeMapping : RelationalTypeMapping
{
    private static readonly MethodInfo GetDateTime = typeof(DbDataReader)
        .GetRuntimeMethod(nameof(DbDataReader.GetDateTime), [typeof(int)])!;

    private static readonly MethodInfo ConvertDateTimeToDateTimeOffsetMethod
        = typeof(DuckDBTimestampTypeMapping).GetMethod(
            nameof(ConvertDateTimeToDateTimeOffset),
            BindingFlags.Public | BindingFlags.Static,
            [typeof(DateTime)])!;

    private static readonly Dictionary<DuckDBType, string> Formats = new()
    {
        [DuckDBType.TimestampNs] = @"TIMESTAMP_NS '{0:yyyy-MM-dd HH\:mm\:ss.fffffff}'",
        [DuckDBType.Timestamp] = @"TIMESTAMP '{0:yyyy-MM-dd HH\:mm\:ss.ffffff}'",
        [DuckDBType.TimestampMs] = @"TIMESTAMP_MS '{0:yyyy-MM-dd HH\:mm\:ss.fff}'",
        [DuckDBType.TimestampS] = @"TIMESTAMP_S '{0:yyyy-MM-dd HH\:mm\:ss}'",
        [DuckDBType.TimestampTz] = @"TIMESTAMPTZ '{0:yyyy-MM-dd HH\:mm\:ss.fffffffzzz}'"
    };

    public static readonly DuckDBTimestampTypeMapping TimestampNs = new(
        typeof(DateTime),
        "TIMESTAMP_NS",
        System.Data.DbType.DateTime,
        JsonDateTimeReaderWriter.Instance,
        DuckDBType.TimestampNs);

    public static readonly DuckDBTimestampTypeMapping Timestamp = new(
        typeof(DateTime),
        "TIMESTAMP",
        System.Data.DbType.DateTime,
        JsonDateTimeReaderWriter.Instance,
        DuckDBType.Timestamp);

    public static readonly DuckDBTimestampTypeMapping TimestampMs = new(
        typeof(DateTime),
        "TIMESTAMP_MS",
        System.Data.DbType.DateTime,
        JsonDateTimeReaderWriter.Instance,
        DuckDBType.TimestampMs);

    public static readonly DuckDBTimestampTypeMapping TimestampS = new(
        typeof(DateTime),
        "TIMESTAMP_S",
        System.Data.DbType.DateTime,
        JsonDateTimeReaderWriter.Instance,
        DuckDBType.TimestampS);

    public static readonly DuckDBTimestampTypeMapping TimestampTz = new DuckDBTimestampTzTypeMapping();

    /// <summary>
    ///     The <c>TIMESTAMP</c> mapping that compiled models clone. The clone takes its precision from the store type.
    /// </summary>
    public static DuckDBTimestampTypeMapping Default => Timestamp;

    public DuckDBTimestampTypeMapping(
        Type clrType,
        string storeType,
        DbType dbType,
        JsonValueReaderWriter jsonValueReaderWriter,
        DuckDBType duckDbType)
        : base(
            storeType: storeType,
            clrType: clrType,
            dbType: dbType,
            jsonValueReaderWriter: jsonValueReaderWriter)
    {
        DuckDbType = duckDbType;
    }

    protected DuckDBTimestampTypeMapping(RelationalTypeMappingParameters parameters, DuckDBType duckDbType)
        : base(parameters)
    {
        DuckDbType = duckDbType;
    }

    protected virtual DuckDBType DuckDbType { get; private set; }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters)
    {
        return new DuckDBTimestampTypeMapping(parameters, ResolveDuckDbType(parameters.StoreType, DuckDbType));
    }

    // A compiled model rebuilds a TIMESTAMP_MS mapping, for example, by cloning Default with the new store type, so
    // the DuckDB type that selects the literal format and parameter metadata follows the store type.
    private static DuckDBType ResolveDuckDbType(string storeType, DuckDBType fallback)
        => storeType.ToUpperInvariant() switch
        {
            "TIMESTAMP_NS" => DuckDBType.TimestampNs,
            "TIMESTAMP_MS" => DuckDBType.TimestampMs,
            "TIMESTAMP_S" => DuckDBType.TimestampS,
            "TIMESTAMP" or "DATETIME" or "TIMESTAMP WITHOUT TIME ZONE" => DuckDBType.Timestamp,
            _ => fallback
        };

    /// <inheritdoc />
    public override MethodInfo GetDataReaderMethod()
    {
        return DbType switch
        {
            System.Data.DbType.DateTime => GetDateTime,
            // DuckDB.NET exposes TIMESTAMPTZ through GetValue/GetDateTime as a UTC DateTime.
            // Keep the raw reader type here and perform the provider-specific conversion in
            // CustomizeDataReaderExpression so STRUCT extraction can use the same mapping path.
            System.Data.DbType.DateTimeOffset => GetDateTime,
            _ => base.GetDataReaderMethod()
        };
    }

    /// <inheritdoc />
    public override Expression CustomizeDataReaderExpression(Expression expression)
        => DbType == System.Data.DbType.DateTimeOffset
            && expression.Type == typeof(DateTime)
            ? Expression.Call(ConvertDateTimeToDateTimeOffsetMethod, expression)
            : expression;

    /// <summary>
    ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
    ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
    ///     any release.
    /// </summary>
    /// <remarks>
    ///     Public because precompiled queries call it directly from generated shaper code.
    /// </remarks>
    public static DateTimeOffset ConvertDateTimeToDateTimeOffset(DateTime value)
        => new(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);

    /// <inheritdoc />
    protected override void ConfigureParameter(DbParameter parameter)
    {
        parameter.ConfigureNameAndMetadata(this);
        base.ConfigureParameter(parameter);
    }

    /// <inheritdoc />
    protected override string SqlLiteralFormatString => Formats[DuckDbType];
}