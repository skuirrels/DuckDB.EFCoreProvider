using DuckDB.EFCoreProvider.Metadata;
using DuckDB.EFCoreProvider.Metadata.Internal;
using DuckDB.EFCoreProvider.Storage.Internal;
using DuckDB.EFCoreProvider.Storage.ValueConverters;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Json;

namespace DuckDB.EFCoreProvider.Design.Internal;

/// <summary>
///     This is an internal API that supports the Entity Framework Core infrastructure and not subject to
///     the same compatibility standards as public APIs. It may be changed or removed without notice in
///     any release. You should only use it directly in your code with extreme caution and knowing that
///     doing so can result in application failures when updating to a new Entity Framework Core release.
/// </summary>
public class DuckDBCSharpRuntimeAnnotationCodeGenerator : RelationalCSharpRuntimeAnnotationCodeGenerator
{
    public DuckDBCSharpRuntimeAnnotationCodeGenerator(
        CSharpRuntimeAnnotationCodeGeneratorDependencies dependencies,
        RelationalCSharpRuntimeAnnotationCodeGeneratorDependencies relationalDependencies)
        : base(dependencies, relationalDependencies)
    {
    }

    /// <inheritdoc />
    /// <remarks>
    ///     MAP and LIST mappings are rebuilt from their constructors and child mappings. <c>Default.Clone(...)</c>
    ///     cannot carry a MAP's key and value mappings, and EF cannot render a LIST converter's looping expression
    ///     tree as C#, so the constructor recreates the converter and comparer instead. A LIST mapping also receives
    ///     factories that name its converter, comparer and JSON reader/writer types, so the generated code needs no
    ///     runtime generic instantiation and can run under NativeAOT.
    /// </remarks>
#if NET11_0_OR_GREATER
    public override bool Create(CoreTypeMapping typeMapping, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
        => TryGetChildMappings(typeMapping, out var childMappings)
            ? CreateFromConstructor((RelationalTypeMapping)typeMapping, childMappings, parameters)
            : base.Create(typeMapping, parameters);
#else
    // A comparer configured on the property is emitted with the property itself, so the rebuilt mapping can keep
    // the comparers its constructor creates.
    public override bool Create(
        CoreTypeMapping typeMapping,
        CSharpRuntimeAnnotationCodeGeneratorParameters parameters,
        ValueComparer? valueComparer = null,
        ValueComparer? keyValueComparer = null,
        ValueComparer? providerValueComparer = null)
        => TryGetChildMappings(typeMapping, out var childMappings)
            ? CreateFromConstructor((RelationalTypeMapping)typeMapping, childMappings, parameters)
            : base.Create(typeMapping, parameters, valueComparer, keyValueComparer, providerValueComparer);
#endif

    /// <inheritdoc />
    /// <remarks>
    ///     EF re-creates a converter that differs from the default mapping's as a plain
    ///     <c>ValueConverter&lt;TModel, TProvider&gt;</c>, but precompiled queries cast it to its original type. The
    ///     <see cref="TimeSpan" /> mapping is therefore cloned from <see cref="DuckDBTimeTypeMapping.TimeSpanDefault" />,
    ///     which already holds the provider's converter.
    /// </remarks>
    protected override CoreTypeMapping? CreateDefaultTypeMapping(
        CoreTypeMapping typeMapping,
        CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        var timeSpanDefault = DuckDBTimeTypeMapping.TimeSpanDefault;
        if (typeMapping is not DuckDBTimeTypeMapping || typeMapping.Converter != timeSpanDefault.Converter)
        {
            return base.CreateDefaultTypeMapping(typeMapping, parameters);
        }

        AddNamespace(typeof(DuckDBTimeTypeMapping), parameters.Namespaces);
        parameters.MainBuilder
            .Append(Dependencies.CSharpHelper.Reference(typeof(DuckDBTimeTypeMapping)))
            .Append(".")
            .Append(nameof(DuckDBTimeTypeMapping.TimeSpanDefault));
        return typeMapping == timeSpanDefault ? null : timeSpanDefault;
    }

    private static bool TryGetChildMappings(
        CoreTypeMapping typeMapping,
        out IReadOnlyList<RelationalTypeMapping> childMappings)
    {
        childMappings = typeMapping switch
        {
            DuckDBMapTypeMapping mapMapping => [mapMapping.KeyTypeMapping, mapMapping.ValueTypeMapping],
            DuckDBArrayTypeMapping listMapping => [listMapping.ElementTypeMapping],
            _ => []
        };
        return childMappings.Count > 0;
    }

    private bool CreateFromConstructor(
        RelationalTypeMapping typeMapping,
        IReadOnlyList<RelationalTypeMapping> childMappings,
        CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        var code = Dependencies.CSharpHelper;
        AddNamespace(typeMapping.GetType(), parameters.Namespaces);
        parameters.MainBuilder
            .Append("new ")
            .Append(code.Reference(typeMapping.GetType()))
            .AppendLine("(")
            .IncrementIndent()
            .Append(code.Literal(typeMapping.StoreType));

        var created = true;
        foreach (var childMapping in childMappings)
        {
            parameters.MainBuilder.AppendLine(",");
            created &= Create(childMapping, parameters);
        }

        if (typeMapping is DuckDBArrayTypeMapping listMapping
            && TryGetListFactories(listMapping, parameters.Namespaces) is { } factories)
        {
            foreach (var factory in factories)
            {
                parameters.MainBuilder.AppendLine(",").Append(factory);
            }
        }

        parameters.MainBuilder
            .Append(")")
            .DecrementIndent();
        return created;
    }

    // Returns the converter, comparer and JSON reader/writer factory arguments of the LIST mapping constructor, or
    // null when a component is not one the mapping creates itself, in which case the plain constructor is used.
    private IReadOnlyList<string>? TryGetListFactories(DuckDBArrayTypeMapping mapping, ISet<string> namespaces)
    {
        var mappingType = mapping.GetType();
        if (!mappingType.IsGenericType
            || mappingType.GetGenericTypeDefinition() != typeof(DuckDBArrayTypeMapping<,,>))
        {
            return null;
        }

        var collectionType = mappingType.GetGenericArguments()[0];
        var elementType = mappingType.GetGenericArguments()[2];
        var code = Dependencies.CSharpHelper;

        string converter;
        switch (mapping.Converter)
        {
            case null:
                converter = "null";
                break;
            case var listConverter when IsGeneric(listConverter.GetType(), typeof(DuckDBArrayConverter<,,>)):
                AddNamespace(listConverter.GetType(), namespaces);
                converter = $"static elementConverter => new {code.Reference(listConverter.GetType())}(elementConverter)";
                break;
            default:
                return null;
        }

        string comparer;
        var comparerType = mapping.Comparer.GetType();
        if (collectionType.IsArray && collectionType.GetArrayRank() > 1)
        {
            comparer = "null";
        }
        else if (IsGeneric(comparerType, typeof(ListOfValueTypesComparer<,>))
                 || IsGeneric(comparerType, typeof(ListOfReferenceTypesComparer<,>)))
        {
            AddNamespace(comparerType, namespaces);
            comparer = $"static elementComparer => new {code.Reference(comparerType)}(elementComparer)";
        }
        else if (IsGeneric(comparerType, typeof(ListOfNullableValueTypesComparer<,>)))
        {
            AddNamespace(comparerType, namespaces);
            var argument = "elementComparer";

            // The mapping hands the factory the element comparer before EF's nullable wrapper, which it would
            // otherwise create with MakeGenericType.
            if (elementType.IsNullableValueType() && !mapping.ElementTypeMapping.Comparer.Type.IsNullableValueType())
            {
                var nullableComparerType = typeof(NullableValueComparer<>).MakeGenericType(comparerType.GetGenericArguments()[1]);
                AddNamespace(nullableComparerType, namespaces);
                argument = $"new {code.Reference(nullableComparerType)}(elementComparer)";
            }

            comparer = $"static elementComparer => new {code.Reference(comparerType)}({argument})";
        }
        else
        {
            return null;
        }

        string jsonReaderWriter;
        var readerWriterType = mapping.JsonValueReaderWriter?.GetType();
        if (readerWriterType is null)
        {
            jsonReaderWriter = "null";
        }
        else if (IsGeneric(readerWriterType, typeof(JsonCollectionOfStructsReaderWriter<,>))
                 || IsGeneric(readerWriterType, typeof(JsonCollectionOfNullableStructsReaderWriter<,>)))
        {
            var elementReaderWriterType = typeof(JsonValueReaderWriter<>).MakeGenericType(readerWriterType.GetGenericArguments()[1]);
            AddNamespace(readerWriterType, namespaces);
            AddNamespace(elementReaderWriterType, namespaces);
            jsonReaderWriter = $"static elementReaderWriter => new {code.Reference(readerWriterType)}"
                + $"(({code.Reference(elementReaderWriterType)})elementReaderWriter)";
        }
        else if (IsGeneric(readerWriterType, typeof(JsonCollectionOfReferencesReaderWriter<,>)))
        {
            AddNamespace(readerWriterType, namespaces);
            jsonReaderWriter = $"static elementReaderWriter => new {code.Reference(readerWriterType)}(elementReaderWriter)";
        }
        else
        {
            return null;
        }

        return [converter, comparer, jsonReaderWriter];

        static bool IsGeneric(Type type, Type definition)
            => type.IsGenericType && type.GetGenericTypeDefinition() == definition;
    }

    public override void Generate(IModel model, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        RemoveOpaqueAnnotations(parameters);
        base.Generate(model, parameters);
    }

    public override void Generate(IEntityType entityType, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        RemoveOpaqueAnnotations(parameters);
        base.Generate(entityType, parameters);
    }

    public override void Generate(IComplexProperty complexProperty, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        RemoveOpaqueAnnotations(parameters);
        base.Generate(complexProperty, parameters);
    }

    public override void Generate(IComplexType complexType, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        RemoveOpaqueAnnotations(parameters);
        base.Generate(complexType, parameters);
    }

    public override void Generate(IProperty property, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        RemoveOpaqueAnnotations(parameters);

        // The base generator drops the design-time collation; keep it under the provider annotation the runtime model
        // convention sets, so UseCaseInsensitiveStringComparisons() leaves collated columns alone in compiled models.
        if (!parameters.IsRuntime
            && parameters.Annotations.TryGetValue(RelationalAnnotationNames.Collation, out var collation)
            && collation is string)
        {
            parameters.Annotations[DuckDBAnnotationNames.RuntimeCollation] = collation;
        }

        base.Generate(property, parameters);
    }

    public override void Generate(IColumn column, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        // The value generation strategy is a design-time column annotation for migrations; the runtime
        // relational model does not carry it.
        if (!parameters.IsRuntime)
        {
            parameters.Annotations.Remove(DuckDBAnnotationNames.ValueGenerationStrategy);
        }

        base.Generate(column, parameters);
    }

    public override void Generate(IForeignKeyConstraint foreignKey, CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        // Marks a struct-field foreign key for migrations only; the runtime relational model does not carry it.
        if (!parameters.IsRuntime)
        {
            parameters.Annotations.Remove(DuckDBAnnotationNames.LogicalStructForeignKey);
        }

        base.Generate(foreignKey, parameters);
    }

    protected override void GenerateSimpleAnnotations(CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        foreach (var (name, value) in parameters.Annotations.OrderBy(annotation => annotation.Key))
        {
            if (value is DuckDBStructFieldInfo field)
            {
                AddNamespace(typeof(DuckDBStructFieldInfo), parameters.Namespaces);
                GenerateSimpleAnnotation(name, GenerateFieldLiteral(field), parameters);
            }
            else if (value is DuckDBStructMapping mapping)
            {
                AddNamespace(typeof(DuckDBStructMapping), parameters.Namespaces);
                AddNamespace(typeof(DuckDBStructChildMapping), parameters.Namespaces);
                GenerateSimpleAnnotation(name, GenerateMappingLiteral(mapping), parameters);
            }
            else if (value is IReadOnlyDictionary<string, DuckDBStructFieldInfo> columnMap)
            {
                AddNamespace(typeof(DuckDBStructFieldInfo), parameters.Namespaces);
                GenerateSimpleAnnotation(name, GenerateColumnMapLiteral(columnMap), parameters);
            }
            else
            {
                base.GenerateSimpleAnnotations(
                    parameters with
                    {
                        Annotations = new Dictionary<string, object?> { [name] = value }
                    });
            }
        }
    }

    private static void RemoveOpaqueAnnotations(CSharpRuntimeAnnotationCodeGeneratorParameters parameters)
    {
        if (parameters.Annotations.TryGetValue(
                DuckDBAnnotationNames.StructMetadata,
                out var metadataValue)
            && metadataValue is DuckDBStructEntityMetadata metadata)
        {
            parameters.Annotations[DuckDBAnnotationNames.StructColumnMap] = metadata.Columns;
        }

        parameters.Annotations.Remove(DuckDBAnnotationNames.StructMetadata);
    }

    private string GenerateFieldLiteral(DuckDBStructFieldInfo field)
    {
        var code = Dependencies.CSharpHelper;
        var fieldType = code.Reference(typeof(DuckDBStructFieldInfo));
        var nestedFields = code.Literal(field.NestedFieldNames.ToArray());
        var leaf = field.LeafFieldName is null ? null : code.Literal(field.LeafFieldName);
        var leafArgument = leaf is null ? null : $", {leaf}";
        var rootNullability = field.IsRootNullable is null
            ? null
            : $", {code.Literal(field.IsRootNullable.Value)}";

        return $"new {fieldType}({code.Literal(field.StructColumnName)}, {nestedFields}{leafArgument}{rootNullability})";
    }

    private string GenerateMappingLiteral(DuckDBStructMapping mapping)
    {
        var code = Dependencies.CSharpHelper;
        var children = string.Join(
            ", ",
            mapping.Children
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair =>
                    $"[{code.Literal(pair.Key)}] = {GenerateChildLiteral(pair.Value)}"));

        return $"new {code.Reference(typeof(DuckDBStructMapping))}("
            + $"{code.Literal(mapping.StructColumnName)}, {code.Literal(mapping.FieldName)}, "
            + $"new Dictionary<string, {code.Reference(typeof(DuckDBStructChildMapping))}> {{ {children} }})";
    }

    private string GenerateColumnMapLiteral(
        IReadOnlyDictionary<string, DuckDBStructFieldInfo> columnMap)
    {
        var code = Dependencies.CSharpHelper;
        var entries = string.Join(
            ", ",
            columnMap
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair =>
                    $"[{code.Literal(pair.Key)}] = {GenerateFieldLiteral(pair.Value)}"));

        return $"new Dictionary<string, {code.Reference(typeof(DuckDBStructFieldInfo))}> {{ {entries} }}";
    }

    private string GenerateChildLiteral(DuckDBStructChildMapping child)
    {
        var code = Dependencies.CSharpHelper;
        var nested = child.Nested is null ? "null" : GenerateMappingLiteral(child.Nested);
        return $"new {code.Reference(typeof(DuckDBStructChildMapping))}({code.Literal(child.FieldName)}, {nested})";
    }
}