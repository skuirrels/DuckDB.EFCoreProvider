using DuckDB.EFCoreProvider.Extensions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     Contexts in one process that use the same local DuckLake metadata file share one DuckDB host instance, so the
///     single-client file has one attachment and DuckLake sees, and arbitrates, every transaction on it.
/// </summary>
public sealed class DuckLakeLocalCatalogHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ducklake-host-{Guid.NewGuid():N}");

    public DuckLakeLocalCatalogHostTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Contexts_on_the_same_local_catalog_share_one_host_instance()
    {
        using var first = new HostContext(Options("shared.ducklake"));
        using var second = new HostContext(Options("shared.ducklake"));
        using var other = new HostContext(Options("other.ducklake"));
        first.Database.OpenConnection();
        second.Database.OpenConnection();
        other.Database.OpenConnection();

        first.Database.ExecuteSqlRaw("CREATE TABLE memory.main.host_marker (x INTEGER)");

        Assert.Equal(1, HostMarkers(second));
        Assert.Equal(0, HostMarkers(other));
    }

    [Fact]
    public void Host_is_released_when_its_last_context_is_disposed()
    {
        using (var first = new HostContext(Options("released.ducklake")))
        using (var second = new HostContext(Options("released.ducklake")))
        {
            first.Database.OpenConnection();
            second.Database.OpenConnection();
            first.Database.ExecuteSqlRaw("CREATE TABLE memory.main.host_marker (x INTEGER)");
            first.Database.CloseConnection();

            // A context whose connection is closed but not disposed still holds the host.
            first.Database.OpenConnection();
            Assert.Equal(1, HostMarkers(first));
        }

        using var next = new HostContext(Options("released.ducklake"));
        Assert.Equal(0, HostMarkers(next));
    }

    [Fact]
    public void Concurrent_writers_in_one_process_conflict_instead_of_both_committing()
    {
        using (var setup = new HostContext(Options("conflict.ducklake")))
        {
            setup.Database.EnsureCreated();
            setup.Counters.Add(new Counter { Id = 1, Value = 0 });
            setup.SaveChanges();
        }

        using var first = new HostContext(Options("conflict.ducklake"));
        using var second = new HostContext(Options("conflict.ducklake"));
        using var firstTransaction = first.Database.BeginTransaction();
        using var secondTransaction = second.Database.BeginTransaction();
        first.Database.ExecuteSqlRaw("UPDATE \"Counters\" SET \"Value\" = 1 WHERE \"Id\" = 1");

        Assert.ThrowsAny<Exception>(() =>
        {
            second.Database.ExecuteSqlRaw("UPDATE \"Counters\" SET \"Value\" = 2 WHERE \"Id\" = 1");
            firstTransaction.Commit();
            secondTransaction.Commit();
        });

        using var reader = new HostContext(Options("conflict.ducklake"));
        Assert.Equal(1, reader.Counters.Single().Value);
    }

    [Fact]
    public async Task Concurrent_first_attach_of_a_new_catalog_succeeds_in_one_process()
    {
        var contexts = Enumerable.Range(0, 6).Select(_ => new HostContext(Options("first-attach.ducklake"))).ToArray();
        try
        {
            using var start = new Barrier(contexts.Length);
            await Task.WhenAll(contexts.Select((context, index) => Task.Run(async () =>
            {
                start.SignalAndWait();
                if (index % 2 == 0)
                {
                    context.Database.OpenConnection();
                }
                else
                {
                    await context.Database.OpenConnectionAsync();
                }

                Assert.Equal(1, context.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").Single());
            })));
        }
        finally
        {
            foreach (var context in contexts)
            {
                await context.DisposeAsync();
            }
        }

        Assert.True(File.Exists(Path.Combine(_root, "first-attach.ducklake")));
    }

    [Fact]
    public async Task Exists_reports_a_local_catalog_from_its_file_without_creating_it()
    {
        var metadataPath = Path.Combine(_root, "exists.ducklake");
        using var context = new HostContext(Options("exists.ducklake"));
        var creator = context.GetService<IRelationalDatabaseCreator>();

        Assert.False(creator.Exists());
        Assert.False(await creator.ExistsAsync());
        Assert.False(File.Exists(metadataPath));

        context.Database.EnsureCreated();

        Assert.True(creator.Exists());
        Assert.True(await creator.ExistsAsync());
    }

    [Fact]
    public void Read_only_context_reads_beside_a_writable_context_on_its_own_host()
    {
        using (var setup = new HostContext(Options("read-only.ducklake")))
        {
            setup.Database.EnsureCreated();
            setup.Counters.Add(new Counter { Id = 1, Value = 7 });
            setup.SaveChanges();
        }

        using var writer = new HostContext(Options("read-only.ducklake"));
        writer.Database.OpenConnection();
        writer.Database.ExecuteSqlRaw("CREATE TABLE memory.main.host_marker (x INTEGER)");

        using var reader = new HostContext(Options("read-only.ducklake", readOnly: true));

        Assert.Equal(7, reader.Counters.Single().Value);
        Assert.Equal(0, HostMarkers(reader));
    }

    private DbContextOptions<HostContext> Options(string metadataFile, bool readOnly = false)
        => new DbContextOptionsBuilder<HostContext>()
            .UseDuckLake(
                Path.Combine(_root, metadataFile),
                duckLake =>
                {
                    duckLake.DataPath(Path.Combine(_root, "data"));
                    if (readOnly)
                    {
                        duckLake.ReadOnly();
                    }
                })
            .Options;

    private static int HostMarkers(DbContext context)
        => context.Database.SqlQueryRaw<int>(
                "SELECT count(*)::INTEGER AS \"Value\" FROM duckdb_tables() WHERE database_name = 'memory' AND table_name = 'host_marker'")
            .Single();

    private sealed class HostContext(DbContextOptions<HostContext> options) : DbContext(options)
    {
        public DbSet<Counter> Counters => Set<Counter>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Counter>().Property(counter => counter.Id).ValueGeneratedNever();
    }

    private sealed class Counter
    {
        public int Id { get; set; }

        public int Value { get; set; }
    }
}