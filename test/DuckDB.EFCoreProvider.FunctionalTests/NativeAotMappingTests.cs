using DuckDB.EFCoreProvider.Storage.Internal;
using DuckDB.EFCoreProvider.Storage.ValueConverters;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using System.Collections;
using System.Collections.ObjectModel;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     In-process coverage for the code paths the provider takes only when dynamic code is unavailable. The published
///     NativeAOT consumer in <see cref="NativeAotWorkflowTests" /> covers them end to end.
/// </summary>
public sealed class NativeAotMappingTests : DuckDBTestBase
{
    [Fact]
    public void Untyped_list_mapping_binds_typed_provider_arrays()
    {
        using var context = new MappingContext(FileOptions<MappingContext>());
        var mappings = context.GetService<IRelationalTypeMappingSource>();
        var mapping = new DuckDBUntypedArrayTypeMapping("INTEGER[]", typeof(List<int>), mappings.FindMapping(typeof(int))!);
        var levels = new DuckDBUntypedArrayTypeMapping("INTEGER[]", typeof(List<Level>), mappings.FindMapping(typeof(Level))!);

        context.Database.OpenConnection();
        using var command = context.Database.GetDbConnection().CreateCommand();

        Assert.Equal([1, 2], Assert.IsType<int[]>(mapping.CreateParameter(command, "p", new List<int> { 1, 2 }).Value));
        Assert.Equal([3], Assert.IsType<int[]>(mapping.CreateParameter(command, "p", new HashSet<int> { 3 }).Value));

        int[] array = [4, 5];
        Assert.Same(array, mapping.CreateParameter(command, "p", array).Value);
        Assert.Equal(DBNull.Value, mapping.CreateParameter(command, "p", null).Value);

        // The element converter is applied to each element.
        Assert.Equal([2, 1], Assert.IsType<int[]>(levels.CreateParameter(command, "p", new List<Level> { Level.High, Level.Low }).Value));

        command.CommandText = "SELECT CAST(list_sum($p) AS BIGINT)";
        command.Parameters.Add(levels.CreateParameter(command, "p", new List<Level> { Level.High, Level.High }));
        Assert.Equal(4L, Convert.ToInt64(command.ExecuteScalar()));
    }

    [Fact]
    public void Untyped_list_mapping_renders_typed_literals()
    {
        using var context = new MappingContext(FileOptions<MappingContext>());
        var mappings = context.GetService<IRelationalTypeMappingSource>();
        var mapping = new DuckDBUntypedArrayTypeMapping("VARCHAR[]", typeof(List<string>), mappings.FindMapping(typeof(string))!);
        var levels = new DuckDBUntypedArrayTypeMapping("INTEGER[]", typeof(List<Level>), mappings.FindMapping(typeof(Level))!);

        Assert.Equal("['a', 'it''s']::VARCHAR[]", mapping.GenerateSqlLiteral(new List<string> { "a", "it's" }));
        Assert.Equal("[]::VARCHAR[]", mapping.GenerateSqlLiteral(new List<string>()));
        Assert.Equal("[2]::INTEGER[]", levels.GenerateSqlLiteral(new List<Level> { Level.High }));
        Assert.IsType<DuckDBUntypedArrayTypeMapping>(mapping.WithStoreTypeAndSize("VARCHAR[]", null));
    }

    [Fact]
    public void Collection_copy_materialises_arrays_and_lists()
    {
        Assert.Equal(
            [1, 2],
            DuckDBArrayConverter<int[], int[], List<int>>.CopyCollection<int[], List<int>, List<int>>([1, 2], null));
        Assert.Equal(
            [10, 20],
            DuckDBArrayConverter<int[], int[], List<int>>.CopyCollection<List<int>, IList<int>, int[]>(
                [1, 2],
                value => (int)value! * 10));
        Assert.Equal(
            [1, null],
            DuckDBArrayConverter<int[], int[], List<int>>.CopyCollection<List<int?>, int?[], int?[]>([1, null], null));
        Assert.Null(DuckDBArrayConverter<int[], int[], List<int>>.CopyCollection<int[]?, List<int>?, List<int>>(null, null));

        // HashSet<T> is not a non-generic ICollection, so its elements are buffered before the array is sized.
        Assert.Equal(
            [3],
            DuckDBArrayConverter<int[], int[], List<int>>.CopyCollection<HashSet<int>, int[], int[]>(
                [1],
                value => (int)value! * 3));
    }

    [Fact]
    public void Collection_copy_rejects_types_it_cannot_fill()
    {
        var exception = Assert.Throws<NotSupportedException>(
            () => DuckDBArrayConverter<int[], int[], List<int>>
                .CopyCollection<int[], IReadOnlyList<int>, ReadOnlyCollection<int>>([1], null));
        Assert.Contains(nameof(ReadOnlyCollection<int>), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Map_parameters_without_dynamic_code_use_an_ordered_non_generic_dictionary()
    {
        using var context = new MappingContext(FileOptions<MappingContext>());
        var mappings = context.GetService<IRelationalTypeMappingSource>();
        var mapping = new DuckDBMapTypeMapping<Dictionary<Level, string?>, Level, string?>(
            mappings.FindMapping(typeof(Level))!,
            mappings.FindMapping(typeof(string))!);

        var provider = mapping.ToNonGenericDictionary(new Dictionary<Level, string?> { [Level.High] = "h", [Level.Low] = null });

        Assert.Equal(
            [new DictionaryEntry(2, "h"), new DictionaryEntry(1, null)],
            provider.Cast<DictionaryEntry>());
    }

    public enum Level
    {
        Low = 1,
        High = 2
    }

    private sealed class MappingContext(DbContextOptions<MappingContext> options) : DbContext(options);
}