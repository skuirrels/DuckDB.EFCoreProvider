using DuckDB.EFCoreProvider.Extensions.Internal;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Json;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBBlobTypeMapping : ByteArrayTypeMapping
{
    public static new DuckDBBlobTypeMapping Default { get; } = new(DuckDBTypeMappingSource.BlobTypeName);

    public DuckDBBlobTypeMapping(string storeType, DbType? dbType = System.Data.DbType.Binary)
        : this(
            new RelationalTypeMappingParameters(
                new CoreTypeMappingParameters(
                    typeof(byte[]),
                    jsonValueReaderWriter: JsonByteArrayReaderWriter.Instance),
                storeType,
                dbType: dbType))
    {
    }

    protected DuckDBBlobTypeMapping(RelationalTypeMappingParameters parameters) : base(parameters)
    {
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters)
    {
        return new DuckDBBlobTypeMapping(parameters);
    }

    /// <inheritdoc />
    protected override void ConfigureParameter(DbParameter parameter)
    {
        parameter.ConfigureNameAndMetadata(this);
        base.ConfigureParameter(parameter);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     DuckDB 1.5 reads EF's default <c>X'...'</c> literal as a string, so each byte is written as a
    ///     <c>\xHH</c> escape in a string cast to <c>BLOB</c>.
    /// </remarks>
    protected override string GenerateNonNullSqlLiteral(object value)
    {
        var bytes = (byte[])value;
        var builder = new StringBuilder(bytes.Length * 4 + 8);
        builder.Append('\'');
        foreach (var b in bytes)
        {
            builder.Append("\\x").Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return builder.Append("'::BLOB").ToString();
    }

    /// <inheritdoc />
    public override MethodInfo GetDataReaderMethod()
    {
        return typeof(DbDataReader).GetRuntimeMethod(nameof(DbDataReader.GetStream), [typeof(int)])!;
    }

    /// <inheritdoc />
    public override Expression CustomizeDataReaderExpression(Expression expression)
    {
        var streamType = typeof(Stream);
        var readStreamMethod = typeof(DuckDBBlobTypeMapping).GetMethod(nameof(ReadStream), BindingFlags.Static | BindingFlags.Public)!;
        return Expression.Call(readStreamMethod, expression);
    }

    /// <summary>
    ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
    ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
    ///     any release.
    /// </summary>
    /// <remarks>
    ///     Public because precompiled queries call it directly from generated shaper code.
    /// </remarks>
    public static byte[] ReadStream(Stream stream)
    {
        // DuckDB.NET returns a seekable UnmanagedMemoryStream over the blob's native memory, so the length
        // is known up front: read once into an exact-size array instead of double-buffering through a
        // growing MemoryStream plus ToArray (which allocated ~2x the blob's size per row).
        if (stream.CanSeek)
        {
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }

        using var memoryStream = new MemoryStream();
        stream.CopyTo(memoryStream);
        return memoryStream.ToArray();
    }
}