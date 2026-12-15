using DuckDB.EFCoreProvider.Storage.Internal;
using DuckDB.EFCoreProvider.Storage.ValueConverters;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Xunit;

namespace Microsoft.EntityFrameworkCore.Scaffolding;

// Compiled models rebuild every type mapping from its type's static Default, so each provider mapping that can
// appear in a model needs one that reproduces the store type, CLR type and DuckDB type of the original.
public partial class CompiledModelDuckDBTest
{
    private static readonly DateTime Clock = new(2024, 3, 9, 22, 15, 30, 123);
    private static readonly DateTimeOffset Instant = new(2024, 3, 9, 19, 15, 30, 456, TimeSpan.Zero);

    [ConditionalFact]
    public virtual Task Timestamp_and_time_mappings()
        => Test(
            modelBuilder => modelBuilder.Entity<TemporalRow>(
                entity =>
                {
                    entity.Property(row => row.Id).ValueGeneratedNever();
                    entity.Property(row => row.StampMs).HasColumnType("TIMESTAMP_MS");
                    entity.Property(row => row.StampNs).HasColumnType("TIMESTAMP_NS");
                    entity.Property(row => row.StampS).HasColumnType("TIMESTAMP_S");
                    entity.Property(row => row.ClockTz).HasColumnType("TIMETZ");
                }),
            model =>
            {
                var entityType = model.FindEntityType(typeof(TemporalRow))!;
                RelationalTypeMapping Mapping(string name)
                    => (RelationalTypeMapping)entityType.FindProperty(name)!.GetTypeMapping();

                Assert.StartsWith("TIMESTAMP_MS '", Mapping(nameof(TemporalRow.StampMs)).GenerateSqlLiteral(Clock));
                Assert.StartsWith("TIMESTAMP_NS '", Mapping(nameof(TemporalRow.StampNs)).GenerateSqlLiteral(Clock));
                Assert.StartsWith("TIMESTAMP_S '", Mapping(nameof(TemporalRow.StampS)).GenerateSqlLiteral(Clock));
                Assert.IsType<DuckDBTimestampTzTypeMapping>(Mapping(nameof(TemporalRow.Instant)));
                Assert.Equal(typeof(DateTimeOffset), Mapping(nameof(TemporalRow.Instant)).ClrType);
                Assert.Equal("TIME '10:05:00'::TIMETZ", Mapping(nameof(TemporalRow.ClockTz)).GenerateSqlLiteral(new TimeOnly(10, 5)));
                Assert.Equal(typeof(TimeSpan), Mapping(nameof(TemporalRow.Duration)).ClrType);
                // Precompiled queries cast the converter to the provider's type, so the compiled model must keep it.
                Assert.IsType<DuckDBTimeSpanToTimeOnlyValueConverter>(Mapping(nameof(TemporalRow.Duration)).Converter);
                Assert.IsType<CharToStringConverter>(Mapping(nameof(TemporalRow.Grade)).Converter);
            },
            async context =>
            {
                var row = new TemporalRow
                {
                    Id = 1,
                    Stamp = Clock,
                    StampMs = Clock,
                    StampNs = Clock,
                    StampS = Clock.AddMilliseconds(-123),
                    Instant = Instant,
                    Time = TimeOnly.FromDateTime(Clock),
                    ClockTz = new TimeOnly(10, 5),
                    Duration = TimeSpan.FromMinutes(95),
                    Grade = 'B'
                };
                context.Add(row);
                await context.SaveChangesAsync();
                context.ChangeTracker.Clear();

                // Constants are inlined as literals, so the query exercises each mapping's literal format too.
                var read = await context.Set<TemporalRow>()
                    .Where(r => r.StampMs == new DateTime(2024, 3, 9, 22, 15, 30, 123)
                        && r.StampS == new DateTime(2024, 3, 9, 22, 15, 30)
                        && r.Instant == new DateTimeOffset(2024, 3, 9, 19, 15, 30, 456, TimeSpan.Zero)
                        && r.Time == new TimeOnly(22, 15, 30, 123))
                    .SingleAsync();

                Assert.Equal(Clock, read.Stamp);
                Assert.Equal(Clock, read.StampMs);
                Assert.Equal(Clock, read.StampNs);
                Assert.Equal(Clock.AddMilliseconds(-123), read.StampS);
                Assert.Equal(Instant, read.Instant);
                Assert.Equal(TimeOnly.FromDateTime(Clock), read.Time);
                Assert.Equal(new TimeOnly(10, 5), read.ClockTz);
                Assert.Equal(TimeSpan.FromMinutes(95), read.Duration);
                Assert.Equal('B', read.Grade);
            });

    [ConditionalFact]
    public virtual Task Struct_mapping()
        => Test(
            modelBuilder => modelBuilder.Entity<StructRow>(
                entity =>
                {
                    entity.Property(row => row.Id).ValueGeneratedNever();
                    entity.ComplexProperty(row => row.Place);
                }),
            useContext: async context =>
            {
                context.Add(new StructRow { Id = 1, Place = new StructPlace { City = "Oslo", Since = Clock } });
                await context.SaveChangesAsync();
                context.ChangeTracker.Clear();

                var read = await context.Set<StructRow>().SingleAsync(r => r.Place.City == "Oslo");
                Assert.Equal(Clock, read.Place.Since);
            });

    [ConditionalFact]
    public virtual Task Json_mapping()
        => Test(
            modelBuilder => modelBuilder.Entity<JsonRow>(
                entity =>
                {
                    entity.Property(row => row.Id).ValueGeneratedNever();
                    entity.ComplexProperty(row => row.Detail, detail => detail.ToJson());
                }),
            useContext: async context =>
            {
                context.Add(new JsonRow { Id = 1, Detail = new JsonDetail { Name = "first", Count = 3 } });
                await context.SaveChangesAsync();
                context.ChangeTracker.Clear();

                var read = await context.Set<JsonRow>().SingleAsync(r => r.Detail.Count == 3);
                Assert.Equal("first", read.Detail.Name);
            });

    [ConditionalFact]
    public virtual Task Map_and_nested_list_mappings()
        => Test(
            modelBuilder => modelBuilder.Entity<CollectionRow>(
                entity =>
                {
                    entity.Property(row => row.Id).ValueGeneratedNever();
                    entity.PrimitiveCollection(row => row.Ids).Metadata.SetValueComparer(new GuidListComparer());
                }),
            model =>
            {
                var entityType = model.FindEntityType(typeof(CollectionRow))!;
                // The custom comparer hashes by count, which the default list comparer does not.
                var idsComparer = entityType.FindProperty(nameof(CollectionRow.Ids))!.GetValueComparer();
                Assert.Equal(2, idsComparer.GetHashCode(new List<Guid> { Guid.NewGuid(), Guid.NewGuid() }));
                Assert.Equal("MAP(VARCHAR, INTEGER)", entityType.FindProperty(nameof(CollectionRow.Tags))!.GetColumnType());
                Assert.Equal("INTEGER[][]", entityType.FindProperty(nameof(CollectionRow.Matrix))!.GetColumnType());
            },
            async context =>
            {
                context.Add(new CollectionRow
                {
                    Id = 1,
                    Tags = new() { ["a"] = 1, ["b"] = null },
                    Matrix = [[1, 2], [3]],
                    Grid = [["x"]],
                    Flat = [5, 6],
                    Ids = [Guid.Empty]
                });
                await context.SaveChangesAsync();
                context.ChangeTracker.Clear();

                var read = await context.Set<CollectionRow>().SingleAsync(r => r.Tags!["a"] == 1);
                Assert.Equal(new Dictionary<string, int?> { ["a"] = 1, ["b"] = null }, read.Tags);
                Assert.Equal([[1, 2], [3]], read.Matrix);
                Assert.Equal([["x"]], read.Grid);
                Assert.Equal([5, 6], read.Flat!);
                Assert.Equal([Guid.Empty], read.Ids);

                read.Tags!["c"] = 3;
                read.Matrix![1][0] = 4;
                Assert.Equal(1, await context.SaveChangesAsync());
            });

    // Compiled LIST mappings pass their converter, comparer and JSON reader/writer as factories, so NativeAOT never
    // instantiates them through reflection. The nullable-element case wraps the element comparer itself.
    [ConditionalFact]
    public virtual Task Decimal_and_list_factory_mappings()
        => Test(
            modelBuilder => modelBuilder.Entity<ScalarListRow>(
                entity =>
                {
                    entity.Property(row => row.Id).ValueGeneratedNever();
                    entity.Property(row => row.Price).HasPrecision(10, 2);
                }),
            model =>
            {
                var entityType = model.FindEntityType(typeof(ScalarListRow))!;
                var amount = entityType.FindProperty(nameof(ScalarListRow.Amount))!.GetTypeMapping();
                Assert.IsType<DuckDBDecimalTypeMapping>(amount);
                Assert.Equal("DECIMAL(18,3)", ((RelationalTypeMapping)amount).StoreType);
                Assert.Equal("DECIMAL(10,2)", entityType.FindProperty(nameof(ScalarListRow.Price))!.GetColumnType());

                var scores = entityType.FindProperty(nameof(ScalarListRow.Scores))!;
                Assert.Equal("INTEGER[]", scores.GetColumnType());
                var comparer = scores.GetValueComparer();
                var original = new List<int?> { 1, null };
                var snapshot = (List<int?>)comparer.Snapshot(original)!;
                Assert.NotSame(original, snapshot);
                Assert.True(comparer.Equals(original, snapshot));
                snapshot[1] = 2;
                Assert.False(comparer.Equals(original, snapshot));
                Assert.NotNull(scores.GetTypeMapping().JsonValueReaderWriter);
            },
            async context =>
            {
                context.Add(new ScalarListRow
                {
                    Id = 1,
                    Amount = 12.345m,
                    Price = 9.99m,
                    Scores = [1, null],
                    Labels = ["a"],
                    Blobs = [[1, 2]]
                });
                await context.SaveChangesAsync();
                context.ChangeTracker.Clear();

                var read = await context.Set<ScalarListRow>().SingleAsync(r => r.Scores.Contains(null) && r.Amount > 12m);
                Assert.Equal(12.345m, read.Amount);
                Assert.Equal(9.99m, read.Price);
                Assert.Equal([1, null], read.Scores);
                Assert.Equal(["a"], read.Labels);
                Assert.Equal([1, 2], Assert.Single(read.Blobs));

                read.Scores[1] = 3;
                read.Labels.Add("b");
                Assert.Equal(1, await context.SaveChangesAsync());
                context.ChangeTracker.Clear();

                var updated = await context.Set<ScalarListRow>().SingleAsync();
                Assert.Equal([1, 3], updated.Scores);
                Assert.Equal(["a", "b"], updated.Labels);
            });

    public class ScalarListRow
    {
        public int Id { get; set; }
        public decimal Amount { get; set; }
        public decimal Price { get; set; }
        public List<int?> Scores { get; set; } = [];
        public List<string> Labels { get; set; } = [];
        public List<byte[]> Blobs { get; set; } = [];
    }

    public class GuidListComparer() : ValueComparer<List<Guid>>(
        (left, right) => left == null ? right == null : right != null && left.SequenceEqual(right),
        list => list.Count,
        list => list.ToList());

    public class CollectionRow
    {
        public int Id { get; set; }
        public Dictionary<string, int?>? Tags { get; set; }
        public int[][]? Matrix { get; set; }
        public List<List<string>>? Grid { get; set; }

        public int[]? Flat { get; set; }

        public List<Guid>? Ids { get; set; }
    }

    public class TemporalRow
    {
        public int Id { get; set; }
        public DateTime Stamp { get; set; }
        public DateTime StampMs { get; set; }
        public DateTime StampNs { get; set; }
        public DateTime StampS { get; set; }
        public DateTimeOffset Instant { get; set; }
        public TimeOnly Time { get; set; }
        public TimeOnly ClockTz { get; set; }
        public TimeSpan Duration { get; set; }
        public char Grade { get; set; }
    }

    public class StructRow
    {
        public int Id { get; set; }
        public StructPlace Place { get; set; } = null!;
    }

    public class StructPlace
    {
        public string City { get; set; } = "";
        public DateTime Since { get; set; }
    }

    public class JsonRow
    {
        public int Id { get; set; }
        public JsonDetail Detail { get; set; } = null!;
    }

    public class JsonDetail
    {
        public string Name { get; set; } = "";
        public int Count { get; set; }
    }
}