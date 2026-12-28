using DuckDB.EFCoreProvider.Extensions;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     A process that ends without closing its database leaves committed changes in the write-ahead log, and DuckDB
///     replays them the next time the file is opened.
/// </summary>
/// <remarks>
///     DuckDB 2.0.0 and 2.0.1 fail this test: they drop the update without an error
///     (https://github.com/duckdb/duckdb/issues/30811). Do not skip it for an affected engine, because a provider that
///     bundles one can lose committed data.
/// </remarks>
public sealed class WalRecoveryTests : DuckDBTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Committed_update_of_a_null_value_survives_a_restart_without_a_checkpoint(bool executeUpdate)
    {
        byte[] data = [1, 2, 3];

        await using (var context = new JobContext(FileOptions<JobContext>()))
        {
            await context.Database.EnsureCreatedAsync();

            // The pragma belongs to the open database, so one connection stays open until the simulated end of the process.
            await context.Database.OpenConnectionAsync();
            await context.Database.ExecuteSqlRawAsync("PRAGMA disable_checkpoint_on_shutdown");

            // Losing the update takes all of this: an index, NULLs next to values in the last checkpoint, and an insert
            // between that checkpoint and the update.
            context.AddRange(
                new Job { Id = 1, Queue = 1, Status = "done", Note = "ok", Data = [9] },
                new Job { Id = 2, Queue = 1, Status = "open" },
                new Job { Id = 3, Queue = 1, Status = "open" });
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlRawAsync("CHECKPOINT");

            context.Add(new Job { Id = 4, Queue = 1, Status = "open" });
            await context.SaveChangesAsync();

            if (executeUpdate)
            {
                await context.Jobs.Where(job => job.Id == 2).ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(job => job.Status, "done")
                        .SetProperty(job => job.Note, "shipped")
                        .SetProperty(job => job.Data, data));
            }
            else
            {
                var job = await context.Jobs.SingleAsync(job => job.Id == 2);
                (job.Status, job.Note, job.Data) = ("done", "shipped", data);
                await context.SaveChangesAsync();
            }
        }

        // Without a log to replay, the rest of this test would pass on every engine.
        Assert.True(new FileInfo(DbPath + ".wal") is { Exists: true, Length: > 0 });

        await using (var context = new JobContext(FileOptions<JobContext>()))
        {
            var jobs = await context.Jobs.AsNoTracking().OrderBy(job => job.Id).ToListAsync();

            Assert.Equal(["done", "done", "open", "open"], jobs.Select(job => job.Status));
            Assert.Equal(["ok", "shipped", null, null], jobs.Select(job => job.Note));
            Assert.Equal([[9], data, null, null], jobs.Select(job => job.Data));
        }
    }

    private sealed class JobContext(DbContextOptions<JobContext> options) : DbContext(options)
    {
        public DbSet<Job> Jobs => Set<Job>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Job>(
                job =>
                {
                    job.Property(entity => entity.Id).ValueGeneratedNever();
                    job.HasIndex(entity => entity.Queue);
                });
    }

    private sealed class Job
    {
        public int Id { get; set; }

        public int Queue { get; set; }

        public string Status { get; set; } = "";

        public string? Note { get; set; }

        public byte[]? Data { get; set; }
    }
}