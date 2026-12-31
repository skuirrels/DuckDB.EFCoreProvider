using DuckDB.EFCoreProvider.Extensions;
using Microsoft.EntityFrameworkCore;

namespace DuckDB.EFCoreProvider.ProviderComparison;

internal sealed class ComparisonContext(string dbPath, bool batching) : DbContext
{
    public DbSet<Row> Rows => Set<Row>();

    public DbSet<Fact> Facts => Set<Fact>();

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseDuckDB($"DataSource={dbPath}", duckDb =>
        {
            duckDb.Threads(1);
            if (batching)
            {
                duckDb.EnableBulkInsertBatching();
                duckDb.EnableBulkUpdateBatching();
                duckDb.MaxBatchSize(100);
            }
        });

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Explicit keys, so that neither provider asks the database to generate values.
        modelBuilder.Entity<Row>().ToTable("rows").Property(e => e.Id).ValueGeneratedNever();
        modelBuilder.Entity<Fact>().ToTable("facts").Property(e => e.Id).ValueGeneratedNever();
    }
}

internal sealed class Row
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public double Value { get; set; }
    public bool Active { get; set; }
}

internal sealed class Fact
{
    public int Id { get; set; }
    public int Grp { get; set; }
    public double Amount { get; set; }
}