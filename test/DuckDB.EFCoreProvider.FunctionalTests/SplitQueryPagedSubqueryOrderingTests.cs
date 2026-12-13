using DuckDB.EFCoreProvider.Extensions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     Split queries whose page sits in a joined subquery must choose the same rows in every command they run
///     (dotnet/efcore#39206). Every parent has the same name, so only the key ordering the provider adds to the paged
///     subquery makes the page deterministic. Runs on native DuckDB and DuckLake.
/// </summary>
public sealed class SplitQueryPagedSubqueryOrderingTests : DuckDBTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paging_before_a_reference_projection_keeps_each_page_s_children(bool duckLake)
    {
        await using var store = await Store.CreateSeededAsync(duckLake, DbPath);
        await using var context = store.Create();

        var results = await context.Parents
            .AsSplitQuery()
            .Select(p => new { p.Id, p.Name, LocationName = p.Location.Name, ChildIds = p.Children.Select(c => c.Id).ToList() })
            .OrderBy(x => x.Name)
            .Skip(1)
            .Take(2)
            .ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.Equal(ExpectedChildIds(result.Id), result.ChildIds.Order()));
        AssertEveryCommandOrdersThePageByKey(store.Commands, "ORDER BY p.\"Name\", p.\"Id\"");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paging_with_reference_and_collection_includes_keeps_each_page_s_children(bool duckLake)
    {
        await using var store = await Store.CreateSeededAsync(duckLake, DbPath);
        await using var context = store.Create();

        var results = await context.Parents
            .AsSplitQuery()
            .Include(p => p.Location)
            .Include(p => p.Children)
            .OrderBy(p => p.Name)
            .Skip(1)
            .Take(2)
            .ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.All(
            results,
            result =>
            {
                Assert.NotNull(result.Location);
                Assert.Equal(ExpectedChildIds(result.Id), result.Children.Select(c => c.Id).Order());
            });
        AssertEveryCommandOrdersThePageByKey(store.Commands, "ORDER BY p.\"Name\", p.\"Id\"");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Distinct_page_with_includes_keeps_each_page_s_children(bool duckLake)
    {
        await using var store = await Store.CreateSeededAsync(duckLake, DbPath);
        await using var context = store.Create();

        var results = await context.Parents
            .AsSplitQuery()
            .OrderBy(p => p.Name)
            .Skip(1)
            .Take(2)
            .Distinct()
            .Include(p => p.Location)
            .Include(p => p.Children)
            .ToListAsync();

        Assert.Equal(2, results.Count);
        Assert.All(
            results,
            result =>
            {
                Assert.NotNull(result.Location);
                Assert.Equal(ExpectedChildIds(result.Id), result.Children.Select(c => c.Id).Order());
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lateral_take_ordered_by_an_outer_column_keeps_the_included_children(bool duckLake)
    {
        await using var store = await Store.CreateSeededAsync(duckLake, DbPath);
        await using var context = store.Create();

        var query = from p in context.Parents.AsSplitQuery().Include(p => p.Children)
                    from c in context.Children.Where(c => c.ParentId == p.Id).OrderBy(c => p.Name).Take(1)
                    select p;
        var results = await query.AsNoTracking().ToListAsync();

        Assert.Equal(4, results.Count);
        Assert.All(results, result => Assert.Equal(ExpectedChildIds(result.Id), result.Children.Select(c => c.Id).Order()));
        Assert.Equal(2, store.Commands.Count);
        Assert.All(store.Commands, sql => Assert.Contains("ORDER BY p.\"Name\", c.\"Id\"\nLIMIT", sql));
    }

    [Fact]
    public async Task Single_query_lateral_take_is_left_unchanged()
    {
        await using var store = await Store.CreateSeededAsync(duckLake: false, DbPath);
        await using var context = store.Create();

        var query = from p in context.Parents.AsSingleQuery().Include(p => p.Children)
                    from c in context.Children.Where(c => c.ParentId == p.Id).OrderBy(c => p.Name).Take(1)
                    select p;
        var results = await query.AsNoTracking().ToListAsync();

        Assert.Equal(4, results.Count);
        var sql = Assert.Single(store.Commands);
        Assert.Contains("ORDER BY p.\"Name\"\nLIMIT", sql);
    }

    private static IEnumerable<int> ExpectedChildIds(int parentId)
        => [parentId * 10 + 1, parentId * 10 + 2];

    private static void AssertEveryCommandOrdersThePageByKey(IReadOnlyList<string> commands, string pageOrdering)
    {
        Assert.Equal(2, commands.Count);
        Assert.All(commands, sql => Assert.Contains(pageOrdering + "\nLIMIT", sql));
    }

    private sealed class Store(bool duckLake, string databasePath) : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"ducklake-split-paging-{Guid.NewGuid():N}");
        private readonly List<string> _commands = [];

        public IReadOnlyList<string> Commands
            => _commands;

        public static async Task<Store> CreateSeededAsync(bool duckLake, string databasePath)
        {
            var store = new Store(duckLake, databasePath);
            await using (var context = store.Create())
            {
                await context.Database.EnsureCreatedAsync();
                for (var i = 1; i <= 4; i++)
                {
                    context.Parents.Add(
                        new Parent
                        {
                            Id = i,
                            Name = "Same",
                            Location = new Location { Id = i, Name = $"Location {i}" },
                            Children = [new Child { Id = i * 10 + 1 }, new Child { Id = i * 10 + 2 }]
                        });
                }

                await context.SaveChangesAsync();
            }

            store._commands.Clear();
            return store;
        }

        public SplitPagingContext Create()
        {
            var builder = new DbContextOptionsBuilder<SplitPagingContext>()
                .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .LogTo(
                    message =>
                    {
                        var start = message.IndexOf("SELECT", StringComparison.Ordinal);
                        if (start >= 0)
                        {
                            _commands.Add(Regex.Replace(message[start..], @"\r?\n\s*", "\n"));
                        }
                    },
                    (eventId, _) => eventId == RelationalEventId.CommandExecuted);
            if (duckLake)
            {
                var dataPath = Path.Combine(_root, "data");
                Directory.CreateDirectory(dataPath);
                builder.UseDuckLake(Path.Combine(_root, "catalog.ducklake"), lake => lake.DataPath(dataPath));
            }
            else
            {
                builder.UseDuckDB($"DataSource={databasePath}");
            }

            return new SplitPagingContext(builder.Options);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class SplitPagingContext(DbContextOptions<SplitPagingContext> options) : DbContext(options)
    {
        public DbSet<Parent> Parents
            => Set<Parent>();

        public DbSet<Child> Children
            => Set<Child>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Parent>().Property(p => p.Id).ValueGeneratedNever();
            modelBuilder.Entity<Child>().Property(c => c.Id).ValueGeneratedNever();
            modelBuilder.Entity<Location>().Property(l => l.Id).ValueGeneratedNever();
        }
    }

    private sealed class Parent
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int LocationId { get; set; }
        public Location Location { get; set; } = null!;
        public List<Child> Children { get; set; } = [];
    }

    private sealed class Location
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class Child
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
    }
}