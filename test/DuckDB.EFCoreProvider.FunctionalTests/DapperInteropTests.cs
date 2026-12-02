using Dapper;
using DuckDB.EFCoreProvider.Extensions;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using System.Data;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     Characterises running Dapper over the context's connection, as documented in the README. The provider runs
///     connection set-up (extensions, catalogue attachment, <c>ConfigureConnection</c>) only when EF opens the
///     connection, so these tests pin both the supported pattern and what happens when Dapper opens it instead.
/// </summary>
public sealed class DapperInteropTests : DuckDBTestBase
{
    // EF caps the internal service providers it builds per process. The encrypted test brings its own, as
    // EncryptedDatabaseTests does, so it does not take a cached slot that later tests need.
    private static readonly IServiceProvider EncryptedServiceProvider = new ServiceCollection()
        .AddEntityFrameworkDuckDB()
        .BuildServiceProvider();

    [ConditionalFact]
    public async Task Native_profile_runs_Dapper_queries_and_commands_on_an_EF_opened_connection()
    {
        // A temporary macro lives only on the connection that created it, so it shows whether this connection ran
        // ConfigureConnection without depending on engine-wide settings.
        await using var context = new DapperContext(FileOptions<DapperContext>(options => options.ConfigureConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TEMP MACRO configured_marker() AS 42";
            command.ExecuteNonQuery();
        })));
        await context.Database.EnsureCreatedAsync();

        // Dapper opening the closed connection itself bypasses EF, so ConfigureConnection does not run.
        await Assert.ThrowsAsync<DuckDBException>(
            () => context.Database.GetDbConnection().ExecuteScalarAsync<int>("SELECT configured_marker()"));
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);

        context.Items.AddRange(
            new DapperItem { Id = 1, Name = "alpha", Quantity = 3, Price = 1.25m },
            new DapperItem { Id = 2, Name = "beta", Quantity = 7, Price = 2.50m });
        await context.SaveChangesAsync();

        await context.Database.OpenConnectionAsync();
        try
        {
            var connection = context.Database.GetDbConnection();

            Assert.Equal(42, await connection.ExecuteScalarAsync<int>("SELECT configured_marker()"));

            var rows = (await connection.QueryAsync<DapperItemRow>(
                    "SELECT id AS Id, name AS Name, quantity AS Quantity, price AS Price FROM items WHERE quantity >= $minimum ORDER BY id",
                    new { minimum = 5 }))
                .ToList();

            var row = Assert.Single(rows);
            Assert.Equal(2, row.Id);
            Assert.Equal("beta", row.Name);
            Assert.Equal(7, row.Quantity);
            Assert.Equal(2.50m, row.Price);

            Assert.Equal(
                1,
                await connection.ExecuteAsync(
                    "UPDATE items SET quantity = quantity + $delta WHERE id = $id",
                    new { delta = 10, id = 1 }));
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }

        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
        context.ChangeTracker.Clear();
        Assert.Equal(13, (await context.Items.SingleAsync(item => item.Id == 1)).Quantity);
    }

    [ConditionalFact]
    public async Task Native_profile_Dapper_commands_join_the_EF_transaction()
    {
        await using var context = new DapperContext(FileOptions<DapperContext>());
        await context.Database.EnsureCreatedAsync();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await InsertWithDapperAsync(context, transaction, id: 10, name: "rolled back");
            Assert.Equal(1, await context.Items.CountAsync());
            await transaction.RollbackAsync();
        }

        Assert.Equal(0, await context.Items.CountAsync());

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await InsertWithDapperAsync(context, transaction, id: 11, name: "committed");
            context.Items.Add(new DapperItem { Id = 12, Name = "from EF", Quantity = 1, Price = 1m });
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        context.ChangeTracker.Clear();
        Assert.Equal(["committed", "from EF"], await context.Items.OrderBy(item => item.Id).Select(item => item.Name).ToListAsync());
    }

    [ConditionalFact]
    public async Task DuckLake_profile_runs_Dapper_against_the_attached_catalog_on_an_EF_opened_connection()
    {
        var root = CreateDuckLakeDirectories(out var metadataPath, out var dataPath);
        try
        {
            var options = DuckLakeOptions(metadataPath, dataPath);
            await using (var context = new DapperContext(options))
            {
                await context.Database.EnsureCreatedAsync();
                context.Items.Add(new DapperItem { Id = 1, Name = "lake", Quantity = 4, Price = 9.99m });
                await context.SaveChangesAsync();
            }

            await using (var context = new DapperContext(options))
            {
                await context.Database.OpenConnectionAsync();
                try
                {
                    var connection = context.Database.GetDbConnection();

                    Assert.Equal("analytics", await connection.ExecuteScalarAsync<string>("SELECT current_database()"));

                    var row = Assert.Single(await connection.QueryAsync<DapperItemRow>(
                        "SELECT id AS Id, name AS Name, quantity AS Quantity, price AS Price FROM items WHERE id = $id",
                        new { id = 1 }));
                    Assert.Equal("lake", row.Name);
                    Assert.Equal(9.99m, row.Price);

                    await using var transaction = await context.Database.BeginTransactionAsync();
                    await InsertWithDapperAsync(context, transaction, id: 2, name: "lake via Dapper");
                    await transaction.CommitAsync();
                }
                finally
                {
                    await context.Database.CloseConnectionAsync();
                }
            }

            await using (var context = new DapperContext(options))
            {
                Assert.Equal(
                    ["lake", "lake via Dapper"],
                    await context.Items.OrderBy(item => item.Id).Select(item => item.Name).ToListAsync());
            }
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [ConditionalFact]
    public async Task DuckLake_profile_Dapper_opening_the_connection_itself_skips_catalog_attachment()
    {
        var root = CreateDuckLakeDirectories(out var metadataPath, out var dataPath);
        try
        {
            var options = DuckLakeOptions(metadataPath, dataPath);
            await using (var context = new DapperContext(options))
            {
                await context.Database.EnsureCreatedAsync();
            }

            await using (var context = new DapperContext(options))
            {
                Assert.Equal("analytics", await AssertDapperOpenSkipsAttachedCatalogAsync(context));
            }
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [ConditionalFact]
    public async Task Encrypted_profile_Dapper_opening_the_connection_itself_skips_catalog_attachment()
    {
        var options = new DbContextOptionsBuilder<DapperContext>()
            .UseInternalServiceProvider(EncryptedServiceProvider)
            .UseEncryptedDuckDB(DbPath, () => "dapper interop test key")
            .Options;

        await using (var context = new DapperContext(options))
        {
            await context.Database.EnsureCreatedAsync();
        }

        await using (var context = new DapperContext(options))
        {
            await AssertDapperOpenSkipsAttachedCatalogAsync(context);
        }
    }

    /// <summary>
    ///     Shows that Dapper opening the closed connection itself reaches the in-memory host database rather than the
    ///     attached catalogue, and that an EF-opened connection reaches the catalogue. Returns the catalogue name.
    /// </summary>
    private static async Task<string> AssertDapperOpenSkipsAttachedCatalogAsync(DapperContext context)
    {
        const string query = "SELECT id AS Id, name AS Name, quantity AS Quantity, price AS Price FROM items";
        var connection = context.Database.GetDbConnection();
        Assert.Equal(ConnectionState.Closed, connection.State);

        // Dapper opens and closes a closed connection itself, bypassing EF, so the catalogue is never attached.
        var hostDatabase = await connection.ExecuteScalarAsync<string>("SELECT current_database()");
        Assert.Equal(ConnectionState.Closed, connection.State);
        await Assert.ThrowsAsync<DuckDBException>(() => connection.QueryAsync<DapperItemRow>(query));
        Assert.Equal(ConnectionState.Closed, connection.State);

        await context.Database.OpenConnectionAsync();
        try
        {
            var attachedDatabase = await connection.ExecuteScalarAsync<string>("SELECT current_database()");
            Assert.NotNull(attachedDatabase);
            Assert.NotEqual(hostDatabase, attachedDatabase);
            Assert.Empty(await connection.QueryAsync<DapperItemRow>(query));
            return attachedDatabase;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static Task<int> InsertWithDapperAsync(DbContext context, IDbContextTransaction transaction, long id, string name)
        => context.Database.GetDbConnection().ExecuteAsync(
            "INSERT INTO items (id, name, quantity, price) VALUES ($id, $name, $quantity, $price)",
            new { id, name, quantity = 1, price = 1m },
            transaction.GetDbTransaction());

    private static DbContextOptions<DapperContext> DuckLakeOptions(string metadataPath, string dataPath)
        => new DbContextOptionsBuilder<DapperContext>()
            .UseDuckLake(metadataPath, duckLake => duckLake
                .CatalogName("analytics")
                .DataPath(dataPath))
            .Options;

    private static string CreateDuckLakeDirectories(out string metadataPath, out string dataPath)
    {
        var root = Path.Combine(Path.GetTempPath(), $"ducklake-dapper-{Guid.NewGuid():N}");
        var metadataDirectory = Path.Combine(root, "metadata");
        dataPath = Path.Combine(root, "data");
        Directory.CreateDirectory(metadataDirectory);
        Directory.CreateDirectory(dataPath);
        metadataPath = Path.Combine(metadataDirectory, "catalog.ducklake");
        return root;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class DapperContext(DbContextOptions<DapperContext> options) : DbContext(options)
    {
        public DbSet<DapperItem> Items => Set<DapperItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<DapperItem>(entity =>
            {
                entity.ToTable("items");
                entity.Property(item => item.Id).HasColumnName("id").ValueGeneratedNever();
                entity.Property(item => item.Name).HasColumnName("name");
                entity.Property(item => item.Quantity).HasColumnName("quantity");
                entity.Property(item => item.Price).HasColumnName("price").HasPrecision(18, 2);
            });
    }

    private sealed class DapperItem
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public int Quantity { get; set; }
        public decimal Price { get; set; }
    }

    private sealed class DapperItemRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public int Quantity { get; set; }
        public decimal Price { get; set; }
    }
}