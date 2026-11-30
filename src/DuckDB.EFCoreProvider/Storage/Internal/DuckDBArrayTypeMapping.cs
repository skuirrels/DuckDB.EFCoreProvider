using DuckDB.EFCoreProvider.Extensions.Internal;
using DuckDB.EFCoreProvider.Storage.ValueConverters;
using DuckDB.NET.Native;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Collections;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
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
public abstract class DuckDBArrayTypeMapping : RelationalTypeMapping
{
    protected DuckDBArrayTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    public override RelationalTypeMapping ElementTypeMapping
    {
        get
        {
            var elementTypeMapping = base.ElementTypeMapping;

            Debug.Assert(
                elementTypeMapping is not null,
                "DuckDBArrayTypeMapping without an element type mapping");
            Debug.Assert(
                elementTypeMapping is RelationalTypeMapping,
                "DuckDBArrayTypeMapping with non-relational element type mapping");
            return (RelationalTypeMapping)elementTypeMapping;
        }
    }
}

public class DuckDBArrayTypeMapping<TCollection, TConcreteCollection, TElement> : DuckDBArrayTypeMapping
{
    public static DuckDBArrayTypeMapping<TCollection, TConcreteCollection, TElement> Default { get; } = new();

    public virtual DuckDBType? DuckDBDbType { get; }

    public DuckDBArrayTypeMapping(RelationalTypeMapping elementTypeMapping)
        : this(elementTypeMapping.StoreType + "[]", elementTypeMapping)
    {
    }

    public DuckDBArrayTypeMapping(string storeType, RelationalTypeMapping elementTypeMapping)
        : this(CreateParameters(storeType, elementTypeMapping, factories: null))
    {
        Debug.Assert(storeType.EndsWith("[]", StringComparison.Ordinal), "DuckDBArrayTypeMapping created for a non-array store type");
    }

    /// <summary>
    ///     Creates the mapping with the converter, comparer and JSON reader/writer built by the given factories rather
    ///     than by runtime generic instantiation. Compiled models use this constructor, so the generated code names
    ///     every generic type and NativeAOT applications can construct the mapping.
    /// </summary>
    /// <param name="storeType">The LIST store type, such as <c>INTEGER[]</c>.</param>
    /// <param name="elementTypeMapping">The element mapping.</param>
    /// <param name="createConverter">
    ///     Creates the collection converter from the element converter, or <see langword="null" /> when the mapping
    ///     has no converter.
    /// </param>
    /// <param name="createComparer">
    ///     Creates the collection comparer from the element comparer, or <see langword="null" /> when the mapping has
    ///     no comparer. A nullable value-type element receives the comparer of its underlying type.
    /// </param>
    /// <param name="createJsonValueReaderWriter">
    ///     Creates the collection JSON reader/writer from the element reader/writer, or <see langword="null" /> when the
    ///     mapping has none.
    /// </param>
    public DuckDBArrayTypeMapping(
        string storeType,
        RelationalTypeMapping elementTypeMapping,
        Func<ValueConverter?, ValueConverter>? createConverter,
        Func<ValueComparer, ValueComparer>? createComparer,
        Func<JsonValueReaderWriter, JsonValueReaderWriter>? createJsonValueReaderWriter)
        : this(
            CreateParameters(
                storeType,
                elementTypeMapping,
                new Factories(createConverter, createComparer, createJsonValueReaderWriter)))
    {
        Debug.Assert(storeType.EndsWith("[]", StringComparison.Ordinal), "DuckDBArrayTypeMapping created for a non-array store type");
    }

    private sealed record Factories(
        Func<ValueConverter?, ValueConverter>? CreateConverter,
        Func<ValueComparer, ValueComparer>? CreateComparer,
        Func<JsonValueReaderWriter, JsonValueReaderWriter>? CreateJsonValueReaderWriter);

    private static RelationalTypeMappingParameters CreateParameters(
        string storeType,
        RelationalTypeMapping elementMapping,
        Factories? factories)
    {
        ValueConverter? converter = null;

        var elementType = typeof(TCollection).TryGetElementType(typeof(IEnumerable<>)) ?? typeof(TCollection).GetElementType();

        Debug.Assert(elementType is not null, "modelElementType cannot be null");
        Debug.Assert(elementType == typeof(TElement), "DuckDBArrayTypeMapping element type does not match TElement");

        if (factories is not null)
        {
            converter = factories.CreateConverter?.Invoke(elementMapping.Converter);
        }
        else if (elementMapping.Converter is { } elementConverter)
        {
            var providerElementType = elementConverter.ProviderClrType;

            if (elementType.IsNullableValueType())
            {
                providerElementType = providerElementType.MakeNullable();
            }

            converter = (ValueConverter)Activator.CreateInstance(
                typeof(DuckDBArrayConverter<,,>).MakeGenericType(
                    typeof(TCollection), typeof(TConcreteCollection), typeof(List<>).MakeGenericType(providerElementType)),
                elementConverter)!;
        }
        else if (typeof(TCollection) != typeof(TConcreteCollection) || typeof(TCollection).IsArray
                 || typeof(TCollection) == typeof(ReadOnlyCollection<TElement>)
                 || typeof(TCollection) == typeof(ObservableCollection<TElement>)
                 || typeof(TCollection) == typeof(Collection<TElement>))
        {
            converter = (ValueConverter)Activator.CreateInstance(
                typeof(DuckDBArrayConverter<,,>).MakeGenericType(
                    typeof(TCollection), typeof(TConcreteCollection), typeof(List<>).MakeGenericType(elementType)))!;
        }

        var elementComparer = elementMapping is DuckDBArrayTypeMapping
            ? new DuckDBNestedListElementComparer<TElement>(elementMapping.Comparer)
            : elementMapping.Comparer;

#pragma warning disable EF1001
        var comparer = typeof(TCollection).IsArray && typeof(TCollection).GetArrayRank() > 1
            // Multidimensional arrays have no element value comparer here, so change tracking compares them by
            // reference. This is a known limitation; single-dimension arrays and lists use a deep comparer.
            ? null
            : factories is not null
                ? factories.CreateComparer?.Invoke(elementComparer)
            : (ValueComparer?)Activator.CreateInstance(
                elementType.IsNullableValueType() || elementMapping.Comparer.Type.IsNullableValueType()
                    ? typeof(ListOfNullableValueTypesComparer<,>)
                        .MakeGenericType(typeof(TConcreteCollection), elementType.UnwrapNullableType())
                    : elementType.IsValueType
                        ? typeof(ListOfValueTypesComparer<,>).MakeGenericType(typeof(TConcreteCollection), elementType)
                        : typeof(ListOfReferenceTypesComparer<,>).MakeGenericType(typeof(TConcreteCollection), elementType),
                elementComparer.ToNullableComparer(elementType)!);
#pragma warning restore EF1001

        var elementJsonReaderWriter = elementMapping.JsonValueReaderWriter;
        if (elementJsonReaderWriter is not null && !typeof(TElement).UnwrapNullableType().IsAssignableTo(elementJsonReaderWriter.ValueType))
        {
            throw new InvalidOperationException(
                $"When building an array mapping over '{typeof(TElement).Name}', the JsonValueReaderWriter for element mapping '{elementMapping.GetType().Name}' is incorrect ('{elementJsonReaderWriter.ValueType.GetType().Name}' instead of '{typeof(TElement).UnwrapNullableType()}', the JsonValueReaderWriter is '{elementJsonReaderWriter.GetType().Name}').");
        }

        var collectionJsonReaderWriter =
            elementJsonReaderWriter is null || typeof(TCollection).IsArray && typeof(TCollection).GetArrayRank() > 1
                ? null
                : factories is not null
                    ? factories.CreateJsonValueReaderWriter?.Invoke(elementJsonReaderWriter)
                : (JsonValueReaderWriter?)Activator.CreateInstance(
                    (elementType.IsNullableValueType()
                        ? typeof(JsonCollectionOfNullableStructsReaderWriter<,>)
                        : elementType.IsValueType
                            ? typeof(JsonCollectionOfStructsReaderWriter<,>)
                            : typeof(JsonCollectionOfReferencesReaderWriter<,>))
                    .MakeGenericType(typeof(TConcreteCollection), elementType.UnwrapNullableType()),
                    elementJsonReaderWriter);

        return new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(
                typeof(TCollection), converter, comparer, elementMapping: elementMapping,
                jsonValueReaderWriter: collectionJsonReaderWriter),
            storeType);
    }

    protected DuckDBArrayTypeMapping(RelationalTypeMappingParameters parameters) : base(parameters)
    {
        var clrType = parameters.CoreParameters.ClrType;

        if (clrType.TryGetElementType(typeof(IEnumerable<>)) == null && clrType.GetElementType() == null)
        {
            //throw new ArgumentException($"CLR type '{parameters.CoreParameters.ClrType}' isn't an IEnumerable");
        }

        DuckDBDbType = parameters.FixedLength ? DuckDBType.Array : DuckDBType.List;
    }

    private DuckDBArrayTypeMapping()
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(typeof(TCollection), elementMapping: NullMapping),
            storeType: "INTEGER[]"))
    {
    }

    /// <inheritdoc />
    public override DbParameter CreateParameter(
        DbCommand command,
        string name,
        object? value,
        bool? nullable = null,
        ParameterDirection direction = ParameterDirection.Input)
    {
        if (value is not null && Converter is null && !CanBindDirectly(value))
        {
            switch (value)
            {
                case IEnumerable<TElement> elements:
                    value = elements.ToList();
                    break;

                case IEnumerable elements:
                    value = elements.Cast<TElement>().ToList();
                    break;
            }
        }

        // The array element type is inferred by the DuckDB-compatible command from the bound list value; no
        // DuckDBParameter-specific type name is required here, so decorators can retain their own parameter type.
        return base.CreateParameter(command, name, value, nullable, direction);
    }

    private static bool CanBindDirectly(object value)
        => value is TElement[]
            or List<TElement>
            or ReadOnlyCollection<TElement>
            or ImmutableArray<TElement>;

#if NET11_0_OR_GREATER
    /// <inheritdoc />
    public override object GetDefaultProviderValue()
    {
        // EF11's default assumes collections are JSON strings. Native array defaults must
        // retain their element type so migrations render [] with the correct type mapping.
        var providerElementType = ElementTypeMapping.Converter?.ProviderClrType ?? typeof(TElement);
        return Array.CreateInstance(providerElementType, 0);
    }
#endif

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters)
    {
        Debug.Assert(
            parameters.CoreParameters.ClrType == typeof(TCollection), "DuckDBArrayTypeMapping.Clone attempting to change ClrType");
        Debug.Assert(
            parameters.CoreParameters.ElementTypeMapping is not null, "DuckDBArrayTypeMapping.Clone without an element type mapping");
        Debug.Assert(
            parameters.CoreParameters.ElementTypeMapping.ClrType == typeof(TElement).UnwrapNullableType(),
            "DuckDBArrayTypeMapping.Clone attempting to change element ClrType");

        return new DuckDBArrayTypeMapping<TCollection, TConcreteCollection, TElement>(parameters);
    }

    /// <inheritdoc />
    protected override string GenerateNonNullSqlLiteral(object value)
    {
        if (value is not IEnumerable enumerable)
        {
            throw new ArgumentException($"'{value}' is not an IEnumerable", nameof(value));
        }

        if (value is Array array && array.Rank != 1)
        {
            throw new NotSupportedException("Multidimensional arrays are not supported");
        }

        var sb = new StringBuilder("[");

        var isFirst = true;

        foreach (var element in enumerable)
        {
            if (isFirst)
            {
                isFirst = false;
            }
            else
            {
                sb.Append(", ");
            }

            sb.Append(ElementTypeMapping.GenerateProviderValueSqlLiteral(element));
        }

        sb.Append("]::").Append(ElementTypeMapping.StoreType).Append("[]");

        return sb.ToString();
    }

    /// <inheritdoc />
    protected override void ConfigureParameter(DbParameter parameter)
    {
        parameter.ConfigureNameAndMetadata(this);
        base.ConfigureParameter(parameter);
    }

    /// <inheritdoc />
    public override MethodInfo GetDataReaderMethod()
    {
        var elementMapping = ElementTypeMapping;
        var elementType = typeof(TCollection).TryGetElementType(typeof(IEnumerable<>))
            ?? typeof(TCollection).GetElementType()
            ?? throw new InvalidOperationException(
                $"Could not determine the element type for array/collection type '{typeof(TCollection)}'.");

        if (elementMapping.Converter is { } elementConverter)
        {
            var providerElementType = elementConverter.ProviderClrType;

            if (elementType.IsNullableValueType())
            {
                providerElementType = providerElementType.MakeNullable();
            }

            return GetDataReaderMethod(typeof(List<>).MakeGenericType(providerElementType));
        }

        // DuckDB.NET cannot materialize BLOB list elements as byte[]; it returns them as streams instead.
        if (elementType == typeof(byte[]))
        {
            return GetDataReaderMethod(typeof(List<Stream?>));
        }

        return GetDataReaderMethod(typeof(List<>).MakeGenericType(elementType));
    }

    /// <inheritdoc />
    public override Expression CustomizeDataReaderExpression(Expression expression)
    {
        return expression.Type == typeof(List<Stream?>)
            ? Expression.Call(ReadBlobListMethod, expression)
            : base.CustomizeDataReaderExpression(expression);
    }

    private static readonly MethodInfo ReadBlobListMethod =
        typeof(DuckDBArrayTypeMapping<TCollection, TConcreteCollection, TElement>)
            .GetMethod(nameof(ReadBlobList), BindingFlags.Static | BindingFlags.Public)!;

    /// <summary>
    ///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
    ///     the same compatibility standards as public APIs. It may be changed or removed without notice in
    ///     any release.
    /// </summary>
    /// <remarks>
    ///     Public because precompiled queries call it directly from generated shaper code.
    /// </remarks>
    public static List<byte[]?> ReadBlobList(List<Stream?> streams)
    {
        var blobs = new List<byte[]?>(streams.Count);
        foreach (var stream in streams)
        {
            blobs.Add(stream is null ? null : DuckDBBlobTypeMapping.ReadStream(stream));
        }

        return blobs;
    }
}