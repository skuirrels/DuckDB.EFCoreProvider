using DuckDB.EFCoreProvider.Extensions.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace DuckDB.EFCoreProvider.Storage.Internal;

/// <summary>
///     A LIST mapping that needs no generic instantiation, for collection mappings resolved at run time when dynamic
///     code is unavailable (NativeAOT), such as the mapping of a <c>Contains</c> parameter. Property mappings come from
///     the compiled model and use <see cref="DuckDBArrayTypeMapping{TCollection,TConcreteCollection,TElement}" />.
/// </summary>
/// <remarks>
///     The mapping has no value converter: it binds a parameter as an array of the element's provider type, applying
///     the element converter itself, and renders literals the same way.
/// </remarks>
internal sealed class DuckDBUntypedArrayTypeMapping : DuckDBArrayTypeMapping
{
    public DuckDBUntypedArrayTypeMapping(string storeType, Type clrType, RelationalTypeMapping elementTypeMapping)
        : base(
            new RelationalTypeMappingParameters(
                new CoreTypeMappingParameters(clrType, elementMapping: elementTypeMapping),
                storeType))
    {
    }

    private DuckDBUntypedArrayTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters)
        => new DuckDBUntypedArrayTypeMapping(parameters);

    /// <inheritdoc />
    public override DbParameter CreateParameter(
        DbCommand command,
        string name,
        object? value,
        bool? nullable = null,
        ParameterDirection direction = ParameterDirection.Input)
        => base.CreateParameter(command, name, value is null ? null : ToProviderArray((IEnumerable)value), nullable, direction);

    /// <inheritdoc />
    protected override void ConfigureParameter(DbParameter parameter)
    {
        parameter.ConfigureNameAndMetadata(this);
        base.ConfigureParameter(parameter);
    }

    /// <inheritdoc />
    protected override string GenerateNonNullSqlLiteral(object value)
    {
        var builder = new StringBuilder("[");
        var isFirst = true;
        foreach (var element in ToProviderArray((IEnumerable)value))
        {
            if (!isFirst)
            {
                builder.Append(", ");
            }

            isFirst = false;
            builder.Append(ElementTypeMapping.GenerateProviderValueSqlLiteral(element));
        }

        return builder.Append("]::").Append(ElementTypeMapping.StoreType).Append("[]").ToString();
    }

    // DuckDB.NET infers the LIST element type from a typed array. The array's element type is the provider type of
    // the element mapping; array types of primitive and other supported element types exist in NativeAOT images.
    [UnconditionalSuppressMessage(
        "AotAnalysis",
        "IL3050",
        Justification = "Arrays of the supported LIST element types are always available.")]
    private Array ToProviderArray(IEnumerable value)
    {
        var converter = ElementTypeMapping.Converter;
        var modelElementType = ClrType.TryGetElementType(typeof(IEnumerable<>)) ?? ClrType.GetElementType() ?? typeof(object);
        var providerElementType = converter is null
            ? modelElementType
            : modelElementType.IsNullableValueType()
                ? converter.ProviderClrType.MakeNullable()
                : converter.ProviderClrType;

        if (converter is null && value is Array { Rank: 1 } array && array.GetType().GetElementType() == providerElementType)
        {
            return array;
        }

        var elements = new List<object?>();
        foreach (var element in value)
        {
            elements.Add(element is null || converter is null ? element : converter.ConvertToProvider(element));
        }

        var providerArray = Array.CreateInstance(providerElementType, elements.Count);
        for (var i = 0; i < elements.Count; i++)
        {
            providerArray.SetValue(elements[i], i);
        }

        return providerArray;
    }
}