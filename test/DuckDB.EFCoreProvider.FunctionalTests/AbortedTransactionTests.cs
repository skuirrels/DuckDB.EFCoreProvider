using DuckDB.EFCoreProvider.Extensions;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     An error aborts a DuckDB transaction. DuckDB then accepts <c>COMMIT</c>, reports success and rolls back, so the
///     provider has to report that nothing was saved.
/// </summary>
public class AbortedTransactionTests : DuckDBTestBase
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Commit_after_a_failed_SaveChanges_throws_and_the_context_can_start_again(bool duckLake, bool async)
    {
        using var database = new TestDatabase(DbPath, duckLake);
        await using var context = await database.CreateAsync();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Add(new Item { Id = 2, Name = "lost" });
            await context.SaveChangesAsync();
            await FailSaveChangesAsync(context);

            await AssertAbortedAsync(() => CommitAsync(transaction, async));
        }

        Assert.Equal([1], await StoredIdsAsync(context));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Add(new Item { Id = 2, Name = "kept" });
            await context.SaveChangesAsync();
            await CommitAsync(transaction, async);
        }

        Assert.Equal([1, 2], await StoredIdsAsync(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_still_works_after_the_commit_was_refused(bool async)
    {
        using var database = new TestDatabase(DbPath, duckLake: false);
        await using var context = await database.CreateAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await FailSaveChangesAsync(context);

        await AssertAbortedAsync(() => CommitAsync(transaction, async));
        await (async ? transaction.RollbackAsync() : Task.Run(transaction.Rollback));

        Assert.Null(context.Database.CurrentTransaction);
        Assert.Equal([1], await StoredIdsAsync(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_throws_when_a_command_outside_EF_Core_failed(bool async)
    {
        using var database = new TestDatabase(DbPath, duckLake: false);
        await using var context = await database.CreateAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.Add(new Item { Id = 2, Name = "lost" });
        await context.SaveChangesAsync();

        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = "SELECT CAST('x' AS INTEGER)";
            await Assert.ThrowsAsync<DuckDBException>(() => command.ExecuteScalarAsync());
        }

        // The ADO.NET transaction that is shared with Dapper and other libraries.
        var dbTransaction = transaction.GetDbTransaction();
        await AssertAbortedAsync(() => async ? dbTransaction.CommitAsync() : Task.Run(dbTransaction.Commit));
        await transaction.DisposeAsync();

        Assert.Equal([1], await StoredIdsAsync(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_throws_for_a_transaction_passed_to_UseTransaction(bool async)
    {
        using var database = new TestDatabase(DbPath, duckLake: false);
        await (await database.CreateAsync()).DisposeAsync();

        await using var connection = new DuckDBConnection($"DataSource={DbPath}");
        await connection.OpenAsync();
        await using var context = new ItemContext(
            CreateOptionsBuilder().UseDuckDB(connection).Options);

        await using (var dbTransaction = await connection.BeginTransactionAsync())
        {
            await context.Database.UseTransactionAsync(dbTransaction);
            context.Add(new Item { Id = 2, Name = "lost" });
            await context.SaveChangesAsync();
            await FailSaveChangesAsync(context);

            await AssertAbortedAsync(() => async
                ? context.Database.CommitTransactionAsync()
                : Task.Run(context.Database.CommitTransaction));
            await context.Database.UseTransactionAsync(null);
        }

        Assert.Equal([1], await StoredIdsAsync(context));

        await using (var dbTransaction = await connection.BeginTransactionAsync())
        {
            await context.Database.UseTransactionAsync(dbTransaction);
            context.Add(new Item { Id = 2, Name = "kept" });
            await context.SaveChangesAsync();
            await (async ? context.Database.CommitTransactionAsync() : Task.Run(context.Database.CommitTransaction));
        }

        Assert.Equal([1, 2], await StoredIdsAsync(context));
    }

    // A missing table aborts the transaction in DuckDB 2.0 but not in 1.5. Either way, a commit that succeeds must
    // have saved the rows.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_succeeds_only_when_the_rows_were_saved(bool duckLake)
    {
        using var database = new TestDatabase(DbPath, duckLake);
        await using var context = await database.CreateAsync();
        var committed = true;

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.Add(new Item { Id = 2, Name = "second" });
            await context.SaveChangesAsync();
            await Assert.ThrowsAsync<DuckDBException>(
                () => context.Database.ExecuteSqlRawAsync("DELETE FROM missing_table"));

            try
            {
                await transaction.CommitAsync();
            }
            catch (DuckDBException)
            {
                committed = false;
            }
        }

        Assert.Equal(committed ? [1, 2] : [1], await StoredIdsAsync(context));
    }

    [Fact]
    public async Task A_refused_commit_is_reported_to_interceptors_as_a_failure()
    {
        using var database = new TestDatabase(DbPath, duckLake: false);
        var interceptor = new CommitRecorder();
        await using var context = await database.CreateAsync(interceptor);
        await using var transaction = await context.Database.BeginTransactionAsync();
        await FailSaveChangesAsync(context);
        interceptor.Events.Clear();

        await AssertAbortedAsync(() => transaction.CommitAsync());

        Assert.Equal(["committing", "failed"], interceptor.Events);
    }

    private static DbContextOptionsBuilder<ItemContext> CreateOptionsBuilder()
        => new DbContextOptionsBuilder<ItemContext>()
            .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

    private static Task CommitAsync(IDbContextTransaction transaction, bool async)
        => async ? transaction.CommitAsync() : Task.Run(transaction.Commit);

    private static async Task AssertAbortedAsync(Func<Task> commit)
        => Assert.Contains("aborted", (await Assert.ThrowsAsync<DuckDBException>(commit)).Message);

    private static async Task FailSaveChangesAsync(ItemContext context)
    {
        // NOT NULL is the constraint that native tables and DuckLake both enforce.
        context.Add(new Item { Id = 3, Name = null! });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();
    }

    private static Task<List<int>> StoredIdsAsync(ItemContext context)
        => context.Items.AsNoTracking().OrderBy(i => i.Id).Select(i => i.Id).ToListAsync();

    private sealed class TestDatabase(string path, bool duckLake) : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"aborted-transaction-{Guid.NewGuid():N}");

        public async Task<ItemContext> CreateAsync(params IInterceptor[] interceptors)
        {
            var builder = CreateOptionsBuilder().AddInterceptors(interceptors);
            if (duckLake)
            {
                Directory.CreateDirectory(Path.Combine(_root, "data"));
                builder.UseDuckLake(
                    Path.Combine(_root, "catalog.ducklake"),
                    lake => lake.DataPath(Path.Combine(_root, "data")));
            }
            else
            {
                builder.UseDuckDB($"DataSource={path}");
            }

            var context = new ItemContext(builder.Options);
            await context.Database.EnsureCreatedAsync();
            context.Add(new Item { Id = 1, Name = "first" });
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            return context;
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private sealed class CommitRecorder : DbTransactionInterceptor
    {
        public List<string> Events { get; } = [];

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Events.Add("committing");
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Events.Add("committed");
            return Task.CompletedTask;
        }

        public override Task TransactionFailedAsync(
            DbTransaction transaction,
            TransactionErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Events.Add("failed");
            return Task.CompletedTask;
        }
    }

    private sealed class ItemContext(DbContextOptions<ItemContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(item =>
            {
                item.Property(i => i.Id).ValueGeneratedNever();
                item.Property(i => i.Name).IsRequired();
            });
    }

    private sealed class Item
    {
        public int Id { get; set; }
        public required string Name { get; set; }
    }
}