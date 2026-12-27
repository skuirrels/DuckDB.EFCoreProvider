using DuckDB.EFCoreProvider.Extensions;
using DuckDB.EFCoreProvider.Extensions.Internal;
using DuckDB.EFCoreProvider.Infrastructure.Internal;
using DuckDB.EFCoreProvider.Query.Internal;
using DuckDB.EFCoreProvider.Storage.Internal;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Globalization;
using Xunit;

namespace Microsoft.EntityFrameworkCore;

public sealed class QuackProfileTests : DuckDBTestBase
{
    [QuackIntegrationFact]
    public async Task Quack_profile_replays_bulk_writes_in_a_provider_owned_transaction()
    {
        var extensionPath = Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH")!;
        var port = Environment.GetEnvironmentVariable("DUCKDB_QUACK_TEST_PORT") ?? "19494";
        var endpoint = $"quack:localhost:{port}";
        var serverOptions = new DbContextOptionsBuilder<QuackContext>()
            .UseDuckDB(
                $"Data Source={DbPath};allow_unsigned_extensions=true",
                duckDb => duckDb.LoadExtension("httpfs"))
            .Options;

        await using var serverContext = new QuackContext(serverOptions);
        await using var server = await serverContext.Database.StartQuackServerAsync(new DuckDBQuackServerOptions
        {
            Uri = endpoint,
            Token = "integration-token",
            DisableSsl = true,
            ExtensionPath = extensionPath
        });

        var conflict = new FailFirstCommit();
        var clientOptions = new DbContextOptionsBuilder<SchemaQuackContext>()
            .UseDuckDB(
                "Data Source=:memory:;allow_unsigned_extensions=true",
                duckDb =>
                {
                    duckDb.UseQuack(
                        endpoint,
                        "integration-token",
                        quack => quack.DisableSsl().ExtensionPath(extensionPath));
                    duckDb.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10));
                })
            .AddInterceptors(conflict)
            .Options;
        await using var client = new SchemaQuackContext(clientOptions);
        Assert.True(await client.Database.EnsureCreatedAsync());

        // Each call's first commit fails with a write-write conflict; the rolled-back attempt must leave no rows,
        // so the replay neither duplicates a key nor applies a partial write.
        conflict.Reset();
        Assert.Equal(2, await client.BulkInsertAsync(
        [
            new SchemaQuackItem { Id = 1, Name = "bulk-one" },
            new SchemaQuackItem { Id = 2, Name = "bulk-two" }
        ]));
        conflict.Reset();
        Assert.Equal(2, await client.UpsertAsync(
        [
            new SchemaQuackItem { Id = 1, Name = "upserted" },
            new SchemaQuackItem { Id = 3, Name = "inserted" }
        ]));

        Assert.Equal(2, conflict.Failures);
        client.ChangeTracker.Clear();
        Assert.Equal(
            [(1, "upserted"), (2, "bulk-two"), (3, "inserted")],
            (await client.Items.AsNoTracking().OrderBy(item => item.Id).ToListAsync()).Select(item => (item.Id, item.Name)));
    }

    /// <summary>Fails the first commit after each <see cref="Reset" /> with a DuckDB write-write conflict.</summary>
    private sealed class FailFirstCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        private bool _failed = true;

        internal int Failures { get; private set; }

        internal void Reset()
            => _failed = false;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                Failures++;
                using var connection = new DuckDBConnection("Data Source=:memory:");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT error('TransactionContext Error: Conflict on update!')";
                throw Assert.Throws<DuckDBException>(() => command.ExecuteScalar());
            }

            return ValueTask.FromResult(result);
        }
    }

    [QuackIntegrationFact]
    public async Task Quack_profile_round_trips_ef_commands_transactions_bulk_and_upsert()
    {
        var extensionPath = Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH")!;
        var port = Environment.GetEnvironmentVariable("DUCKDB_QUACK_TEST_PORT") ?? "19494";
        var endpoint = $"quack:localhost:{port}";
        const string clientConnectionString = "Data Source=:memory:;allow_unsigned_extensions=true";
        var serverOptions = new DbContextOptionsBuilder<QuackContext>()
            .UseDuckDB(
                $"Data Source={DbPath};allow_unsigned_extensions=true",
                duckDb => duckDb.LoadExtension("httpfs"))
            .Options;

        await using var serverContext = new QuackContext(serverOptions);
        await using var server = await serverContext.Database.StartQuackServerAsync(new DuckDBQuackServerOptions
        {
            Uri = endpoint,
            Token = "integration-token",
            DisableSsl = true,
            ExtensionPath = extensionPath
        });

        var clientOptions = new DbContextOptionsBuilder<QuackContext>()
            .UseDuckDB(
                clientConnectionString,
                duckDb => duckDb.UseQuack(
                    endpoint,
                    "integration-token",
                    quack => quack.DisableSsl().ExtensionPath(extensionPath)))
            .Options;
        await using var client = new QuackContext(clientOptions);

        Assert.True(await client.Database.EnsureCreatedAsync());

        // Without a physical foreign key every published extension can attach the catalog. The enforced
        // relationship is covered by Quack_fresh_client_attaches_and_enforces_physical_foreign_keys.
        await serverContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE "Parents"("Id" INTEGER PRIMARY KEY, "Name" VARCHAR NOT NULL);
            CREATE TABLE "Children"("Id" INTEGER PRIMARY KEY, "ParentId" INTEGER NOT NULL, "Value" VARCHAR NOT NULL);
            """);

        client.Items.Add(new QuackItem { Id = 1, Name = "created" });
        Assert.Equal(1, await client.SaveChangesAsync());
        var tracked = await client.Items.SingleAsync(item => item.Id == 1);
        tracked.Name = "updated";
        Assert.Equal(1, await client.SaveChangesAsync());

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            client.Items.Add(new QuackItem { Id = 2, Name = "rolled-back" });
            Assert.Equal(1, await client.SaveChangesAsync());
            await transaction.RollbackAsync();
        }
        client.ChangeTracker.Clear();
        Assert.False(await client.Items.AnyAsync(item => item.Id == 2));

        Assert.Equal(2, await client.BulkInsertAsync(
        [
            new QuackItem { Id = 3, Name = "bulk-three" },
            new QuackItem { Id = 4, Name = "bulk-four" }
        ]));

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            Assert.Equal(1, await client.BulkInsertAsync(
            [
                new QuackItem { Id = 6, Name = "rolled-back-bulk" }
            ]));
            Assert.Equal(2, await client.UpsertAsync(
            [
                new QuackItem { Id = 1, Name = "rolled-back-upsert" },
                new QuackItem { Id = 7, Name = "rolled-back-upsert-insert" }
            ]));
            await transaction.RollbackAsync();
        }
        client.ChangeTracker.Clear();
        Assert.False(await client.Items.AnyAsync(item => item.Id == 6 || item.Id == 7));
        Assert.Equal("updated", await client.Items.Where(item => item.Id == 1).Select(item => item.Name).SingleAsync());

        client.Remove(await client.Items.SingleAsync(item => item.Id == 4));
        Assert.Equal(1, await client.SaveChangesAsync());
        Assert.Equal(2, await client.UpsertAsync(
        [
            new QuackItem { Id = 1, Name = "upserted" },
            new QuackItem { Id = 5, Name = "inserted" }
        ]));
        Assert.Equal(0, await client.UpsertAsync(Array.Empty<QuackItem>()));
        await Assert.ThrowsAnyAsync<Exception>(() => client.UpsertAsync(
        [
            new QuackItem { Id = 8, Name = null! }
        ]));
        Assert.Equal(
            0,
            await serverContext.Database.SqlQueryRaw<long>(
                    "SELECT count(*) AS Value FROM duckdb_tables() WHERE table_name LIKE '__duckdb_upsert_%'")
                .SingleAsync());

        var plan = client.Database.GetDuckDBCommandPlan(
            client.Items.Where(item => item.Id >= 3).OrderBy(item => item.Id));
        await using var replay = await client.Database.ReplayQuackCommandAsync(plan);
        var replayed = new List<int>();
        await foreach (var row in replay.ReadRowsAsync())
        {
            replayed.Add(Convert.ToInt32(row.Span[0], System.Globalization.CultureInfo.InvariantCulture));
        }
        Assert.Equal([3, 5], replayed);

        var rows = await client.Items.AsNoTracking().OrderBy(item => item.Id).ToListAsync();
        Assert.Equal([1, 3, 5], rows.Select(item => item.Id));
        Assert.Equal("upserted", rows[0].Name);

        var generated = new GeneratedQuackItem { Name = "generated" };
        client.GeneratedItems.Add(generated);
        Assert.Equal(1, await client.SaveChangesAsync());
        Assert.True(generated.Id > 0);
        Assert.Equal("literal-default", generated.LiteralDefault);
        Assert.NotEqual(default, generated.CreatedAt);
        Assert.NotEqual(Guid.Empty, generated.CorrelationId);
        Assert.Equal("GENERATED", generated.UpperName);

        generated.Name = "changed";
        Assert.Equal(1, await client.SaveChangesAsync());
        Assert.Equal("CHANGED", generated.UpperName);

        var schemaGenerated = new SchemaGeneratedQuackItem { Name = "schema-generated" };
        client.SchemaGeneratedItems.Add(schemaGenerated);
        Assert.Equal(1, await client.SaveChangesAsync());
        Assert.True(schemaGenerated.Id > 0);
        Assert.NotEqual(default, schemaGenerated.CreatedAt);

        var parent = new QuackParent
        {
            Id = 1,
            Name = "parent",
            Children =
            [
                new QuackChild { Id = 1, Value = "first" },
                new QuackChild { Id = 2, Value = "second" }
            ]
        };
        client.Parents.Add(parent);
        Assert.Equal(3, await client.SaveChangesAsync());
        client.ChangeTracker.Clear();
        var included = await client.Parents
            .AsNoTracking()
            .AsSplitQuery()
            .Include(value => value.Children)
            .SingleAsync(value => value.Id == 1);
        Assert.Equal(["first", "second"], included.Children.OrderBy(value => value.Id).Select(value => value.Value));

        var raw = await client.Items
            .FromSql($"SELECT * FROM \"Items\" WHERE \"Id\" = {3}")
            .AsNoTracking()
            .SingleAsync();
        Assert.Equal("bulk-three", raw.Name);
        Assert.Equal(1, await client.Items.Where(item => item.Id == 3)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Name, "set-based")));
        Assert.Equal("set-based", await client.Items.Where(item => item.Id == 3).Select(item => item.Name).SingleAsync());

        await using (var batchingClient = new QuackContext(
                         new DbContextOptionsBuilder<QuackContext>()
                             .UseDuckDB(
                                 clientConnectionString,
                                 duckDb => duckDb
                                     .EnableBulkInsertBatching()
                                     .EnableBulkUpdateBatching()
                                     .EnableBulkDeleteBatching()
                                     .UseQuack(
                                         endpoint,
                                         "integration-token",
                                         quack => quack.DisableSsl().ExtensionPath(extensionPath)))
                             .Options))
        {
            var first = new GeneratedQuackItem { Name = "batch-one" };
            var second = new GeneratedQuackItem { Name = "batch-two" };
            batchingClient.GeneratedItems.AddRange(first, second);
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            Assert.True(first.Id > generated.Id);
            Assert.True(second.Id > first.Id);
            Assert.Equal("BATCH-ONE", first.UpperName);
            Assert.Equal("BATCH-TWO", second.UpperName);

            first.Name = "batch-one-updated";
            second.Name = "batch-two-updated";
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            Assert.Equal("BATCH-ONE-UPDATED", first.UpperName);
            Assert.Equal("BATCH-TWO-UPDATED", second.UpperName);

            batchingClient.GeneratedItems.RemoveRange(first, second);
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            Assert.False(await batchingClient.GeneratedItems.AnyAsync(
                item => item.Id == first.Id || item.Id == second.Id));

            var secondParent = new QuackParent { Id = 2, Name = "batch-parent-two" };
            var thirdParent = new QuackParent { Id = 3, Name = "batch-parent-three" };
            batchingClient.Parents.AddRange(secondParent, thirdParent);
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            secondParent.Name = "batch-parent-two-updated";
            thirdParent.Name = "batch-parent-three-updated";
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            Assert.Equal(
                ["batch-parent-two-updated", "batch-parent-three-updated"],
                await batchingClient.Parents
                    .Where(item => item.Id == 2 || item.Id == 3)
                    .OrderBy(item => item.Id)
                    .Select(item => item.Name)
                    .ToListAsync());
            batchingClient.Parents.RemoveRange(secondParent, thirdParent);
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
        }

        await using (var concurrencyOne = new QuackContext(clientOptions))
        await using (var concurrencyTwo = new QuackContext(clientOptions))
        {
            var first = await concurrencyOne.Items.SingleAsync(item => item.Id == 1);
            var second = await concurrencyTwo.Items.SingleAsync(item => item.Id == 1);
            first.Name = "concurrency-winner";
            second.Name = "concurrency-loser";
            Assert.Equal(1, await concurrencyOne.SaveChangesAsync());
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrencyTwo.SaveChangesAsync());
        }

        Assert.Equal(1, await client.Children.Where(child => child.ParentId == 1 && child.Id == 2).ExecuteDeleteAsync());

        await serverContext.Database.ExecuteSqlRawAsync(
            "CREATE SCHEMA analytics; "
            + "CREATE TABLE analytics.schema_items (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL);");
        await using (var schemaClient = new SchemaQuackContext(
                         new DbContextOptionsBuilder<SchemaQuackContext>()
                             .UseDuckDB(
                                 clientConnectionString,
                                 duckDb => duckDb.UseQuack(
                                     endpoint,
                                     "integration-token",
                                     quack => quack.DisableSsl().ExtensionPath(extensionPath)))
                             .Options))
        {
            Assert.Equal(1, await schemaClient.BulkInsertAsync(
            [
                new SchemaQuackItem { Id = 1, Name = "bulk" }
            ]));
            Assert.Equal(2, await schemaClient.UpsertAsync(
            [
                new SchemaQuackItem { Id = 1, Name = "updated" },
                new SchemaQuackItem { Id = 2, Name = "inserted" }
            ]));
            Assert.Equal(
                ["updated", "inserted"],
                await schemaClient.Items.OrderBy(item => item.Id).Select(item => item.Name).ToListAsync());
        }

        var connection = client.Database.GetDbConnection();
        var stateChanges = new List<(ConnectionState Original, ConnectionState Current)>();
        connection.StateChange += (_, args) => stateChanges.Add((args.OriginalState, args.CurrentState));
        if (connection.State != ConnectionState.Closed)
        {
            await connection.CloseAsync();
        }

        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT 1;";
            var reader = await command.ExecuteReaderAsync(CommandBehavior.CloseConnection);
            Assert.True(await reader.ReadAsync());
            reader.Close();
            await reader.DisposeAsync();
        }

        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync();
        Assert.Equal(3, await client.Items.CountAsync());

        await using (var completedTransaction = await connection.BeginTransactionAsync())
        await using (var staleCommand = connection.CreateCommand())
        {
            staleCommand.Transaction = completedTransaction;
            await completedTransaction.CommitAsync();
            staleCommand.CommandText = "SELECT 1;";
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => staleCommand.ExecuteScalarAsync());
            Assert.Contains("no longer active", exception.Message);
        }

        await connection.CloseAsync();
        Assert.Contains((ConnectionState.Closed, ConnectionState.Open), stateChanges);
        Assert.Contains((ConnectionState.Open, ConnectionState.Closed), stateChanges);

        var serverDiagnostics = await serverContext.Database.GetQuackDiagnosticsAsync();
        Assert.NotEmpty(serverDiagnostics.Servers);
        var diagnostics = await client.Database.GetQuackDiagnosticsAsync();
        Assert.NotNull(diagnostics.Identity);
        Assert.True(diagnostics.RoundTripLatency >= TimeSpan.Zero);
    }

    [QuackForeignKeyFact]
    public async Task Quack_fresh_client_attaches_and_enforces_physical_foreign_keys()
    {
        await using var serverContext = new QuackForeignKeyContext(QuackServerOptions<QuackForeignKeyContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);
        var clientOptions = QuackClientOptions<QuackForeignKeyContext>();
        await using var client = new QuackForeignKeyContext(clientOptions);

        Assert.True(await client.Database.EnsureCreatedAsync());
        Assert.Equal(
            1,
            await serverContext.Database.SqlQueryRaw<long>(
                    "SELECT count(*) AS Value FROM duckdb_constraints() WHERE constraint_type = 'FOREIGN KEY'")
                .SingleAsync());

        client.Parents.Add(new QuackParent
        {
            Id = 1,
            Name = "parent",
            Children =
            [
                new QuackChild { Id = 1, Value = "first" },
                new QuackChild { Id = 2, Value = "second" }
            ]
        });
        Assert.Equal(3, await client.SaveChangesAsync());
        client.ChangeTracker.Clear();
        var included = await client.Parents
            .AsNoTracking()
            .AsSplitQuery()
            .Include(value => value.Children)
            .SingleAsync(value => value.Id == 1);
        Assert.Equal(["first", "second"], included.Children.OrderBy(value => value.Id).Select(value => value.Value));

        // Regression coverage for duckdb-quack#248: a fresh client must import the catalog without disabling its FK.
        await using (var constraintClient = new QuackForeignKeyContext(clientOptions))
        {
            constraintClient.Children.Add(new QuackChild { Id = 3, ParentId = 999, Value = "orphan" });
            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => constraintClient.SaveChangesAsync());
            Assert.Contains("foreign key", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.False(await client.Children.AnyAsync(child => child.Id == 3));

        await using (var batchingClient = new QuackForeignKeyContext(
                         new DbContextOptionsBuilder<QuackForeignKeyContext>(clientOptions)
                             .UseDuckDB(duckDb => duckDb
                                 .EnableBulkInsertBatching()
                                 .EnableBulkUpdateBatching()
                                 .EnableBulkDeleteBatching())
                             .Options))
        {
            var second = new QuackParent { Id = 2, Name = "batch-parent-two" };
            var third = new QuackParent { Id = 3, Name = "batch-parent-three" };
            batchingClient.Parents.AddRange(second, third);
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            second.Name = "batch-parent-two-updated";
            third.Name = "batch-parent-three-updated";
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
            batchingClient.Parents.RemoveRange(second, third);
            Assert.Equal(2, await batchingClient.SaveChangesAsync());
        }

        Assert.Equal(1, await client.Children.Where(child => child.ParentId == 1 && child.Id == 2).ExecuteDeleteAsync());
        Assert.Equal([1], await client.Parents.Select(parent => parent.Id).ToListAsync());
    }

    [QuackIntegrationFact]
    public async Task Quack_alternate_target_upsert_reads_generated_values_back()
    {
        var extensionPath = Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH")!;
        var port = Environment.GetEnvironmentVariable("DUCKDB_QUACK_TEST_PORT") ?? "19494";
        var endpoint = $"quack:localhost:{port}";
        var serverOptions = new DbContextOptionsBuilder<QuackDimensionContext>()
            .UseDuckDB(
                $"Data Source={DbPath};allow_unsigned_extensions=true",
                duckDb => duckDb.LoadExtension("httpfs"))
            .Options;

        await using var serverContext = new QuackDimensionContext(serverOptions);
        await using var server = await serverContext.Database.StartQuackServerAsync(new DuckDBQuackServerOptions
        {
            Uri = endpoint,
            Token = "integration-token",
            DisableSsl = true,
            ExtensionPath = extensionPath
        });

        await using var client = new QuackDimensionContext(
            new DbContextOptionsBuilder<QuackDimensionContext>()
                .UseDuckDB(
                    "Data Source=:memory:;allow_unsigned_extensions=true",
                    duckDb => duckDb.UseQuack(
                        endpoint,
                        "integration-token",
                        quack => quack.DisableSsl().ExtensionPath(extensionPath)))
                .Options);
        Assert.True(await client.Database.EnsureCreatedAsync());

        var first = new[]
        {
            new QuackDimension { Code = "A", Name = "alpha" },
            new QuackDimension { Code = "B", Name = "beta" }
        };
        Assert.Equal(2, await client.UpsertAsync(first, dimension => dimension.Code));
        Assert.All(first, dimension => Assert.True(dimension.Id > 0));
        Assert.All(first, dimension => Assert.NotEqual(Guid.Empty, dimension.CorrelationId));
        Assert.All(first, dimension => Assert.Equal("literal-default", dimension.LiteralDefault));

        // The existing row receives its stored key and generated values; the new row receives fresh ones.
        var second = new[]
        {
            new QuackDimension { Id = -1, Code = "B", Name = "beta updated" },
            new QuackDimension { Code = "C", Name = "gamma" }
        };
        Assert.Equal(2, await client.UpsertAsync(second, dimension => dimension.Code, batchSize: 1));
        Assert.Equal(first[1].Id, second[0].Id);
        Assert.Equal(first[1].CorrelationId, second[0].CorrelationId);
        Assert.True(second[1].Id > first[1].Id);

        var stored = await client.Dimensions.AsNoTracking().ToDictionaryAsync(dimension => dimension.Code);
        Assert.Equal(3, stored.Count);
        Assert.All(first.Concat(second), dimension => Assert.Equal(stored[dimension.Code].Id, dimension.Id));
        Assert.Equal("beta updated", stored["B"].Name);
        Assert.Equal(
            0,
            await serverContext.Database.SqlQueryRaw<long>(
                    "SELECT count(*) AS Value FROM duckdb_tables() WHERE table_name LIKE '__duckdb_upsert_%'")
                .SingleAsync());
    }

    [QuackIntegrationFact]
    public async Task Quack_bulk_insert_reserves_generated_keys_from_the_remote_sequence()
    {
        var extensionPath = Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH")!;
        var port = Environment.GetEnvironmentVariable("DUCKDB_QUACK_TEST_PORT") ?? "19494";
        var endpoint = $"quack:localhost:{port}";
        var serverOptions = new DbContextOptionsBuilder<QuackDimensionContext>()
            .UseDuckDB(
                $"Data Source={DbPath};allow_unsigned_extensions=true",
                duckDb => duckDb.LoadExtension("httpfs"))
            .Options;

        await using var serverContext = new QuackDimensionContext(serverOptions);
        await using var server = await serverContext.Database.StartQuackServerAsync(new DuckDBQuackServerOptions
        {
            Uri = endpoint,
            Token = "integration-token",
            DisableSsl = true,
            ExtensionPath = extensionPath
        });

        await using var client = new QuackDimensionContext(
            new DbContextOptionsBuilder<QuackDimensionContext>()
                .UseDuckDB(
                    "Data Source=:memory:;allow_unsigned_extensions=true",
                    duckDb => duckDb.UseQuack(
                        endpoint,
                        "integration-token",
                        quack => quack.DisableSsl().ExtensionPath(extensionPath)))
                .Options);
        Assert.True(await client.Database.EnsureCreatedAsync());

        var bulk = new[]
        {
            new QuackDimension { Code = "A", Name = "alpha", LiteralDefault = "x", CorrelationId = Guid.NewGuid() },
            new QuackDimension { Code = "B", Name = "beta", LiteralDefault = "x", CorrelationId = Guid.NewGuid() },
            new QuackDimension { Id = 1000, Code = "C", Name = "explicit", LiteralDefault = "x", CorrelationId = Guid.NewGuid() }
        };
        Assert.Equal(3, await client.BulkInsertAsync(bulk));
        Assert.True(bulk[0].Id > 0);
        Assert.Equal(bulk[0].Id + 1, bulk[1].Id);
        Assert.Equal(1000, bulk[2].Id);

        // SaveChanges draws from the same remote sequence, so it continues after the reserved keys.
        var tracked = new QuackDimension { Code = "D", Name = "delta" };
        client.Add(tracked);
        await client.SaveChangesAsync();
        Assert.Equal(bulk[1].Id + 1, tracked.Id);

        var stored = await client.Dimensions.AsNoTracking().ToDictionaryAsync(dimension => dimension.Code);
        Assert.All(bulk.Append(tracked), dimension => Assert.Equal(stored[dimension.Code].Id, dimension.Id));
    }

    [QuackIntegrationFact]
    public async Task Quack_bulk_insert_reaches_tables_created_after_the_client_attached()
    {
        await using var serverContext = new QuackContext(QuackServerOptions<QuackContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);
        await using var client = new SchemaQuackContext(QuackClientOptions<SchemaQuackContext>());

        // Holding the connection open keeps the catalog that was attached before the schema and table existed.
        await client.Database.OpenConnectionAsync();
        Assert.True(await client.Database.EnsureCreatedAsync());

        Assert.False(SendsTypedChunks(client, "analytics", "schema_items"));
        Assert.Equal(1, client.BulkInsert([new SchemaQuackItem { Id = 1, Name = "it's one" }]));
        Assert.Equal(2_500, await client.BulkInsertAsync(SchemaItems(2, 2_500)));
        Assert.Equal(2_501, await client.Items.CountAsync());
        Assert.Equal("it's one", await client.Items.Where(item => item.Id == 1).Select(item => item.Name).SingleAsync());

        // The duplicate is in the last statement, so the statements before it have to be undone as well.
        await Assert.ThrowsAsync<DuckDBException>(() => client.BulkInsertAsync(
            SchemaItems(10_000, 2_500).Append(new SchemaQuackItem { Id = 1, Name = "duplicate" })));
        Assert.Equal(2_501, await client.Items.CountAsync());

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            Assert.Equal(2_500, await client.BulkInsertAsync(SchemaItems(20_000, 2_500)));
            Assert.Equal(5_001, await client.Items.CountAsync());
            await transaction.RollbackAsync();
        }

        Assert.Equal(2_501, await client.Items.CountAsync());

        // Cancelled while the third statement's rows are read, after two statements have run.
        using var cancellation = new CancellationTokenSource();
        var cancelled = SchemaItems(30_000, 5_000).Select(item =>
        {
            if (item.Id == 32_500)
            {
                cancellation.Cancel();
            }

            return item;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.BulkInsertAsync(cancelled, cancellation.Token));
        Assert.Equal(2_501, await client.Items.CountAsync());
    }

    [QuackIntegrationFact]
    public async Task Quack_bulk_insert_sends_typed_chunks_only_while_the_attached_columns_are_current()
    {
        await using var serverContext = new QuackContext(QuackServerOptions<QuackContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);
        await serverContext.Database.ExecuteSqlRawAsync(
            """
            CREATE SEQUENCE sequenced_id;
            CREATE TABLE current_columns(id INTEGER, first DOUBLE, second DOUBLE DEFAULT 7);
            CREATE TABLE reordered(id INTEGER, first DOUBLE, second DOUBLE);
            CREATE TABLE dropped(id INTEGER, extra INTEGER, first DOUBLE, second DOUBLE);
            CREATE TABLE added(id INTEGER, first DOUBLE);
            CREATE TABLE sequenced(id INTEGER DEFAULT nextval('sequenced_id'), first DOUBLE, second DOUBLE);
            """);

        foreach (var (table, change, typedChunks) in new[]
                 {
                     ("current_columns", "SELECT 1;", true),
                     ("reordered", "DROP TABLE reordered; CREATE TABLE reordered(second DOUBLE, id INTEGER, first DOUBLE);", false),
                     ("dropped", "ALTER TABLE dropped DROP COLUMN extra;", false),
                     ("added", "ALTER TABLE added ADD COLUMN second DOUBLE;", false),
                     ("sequenced", "SELECT 1;", false),
                 })
        {
            var options = new DbContextOptionsBuilder<QuackMeasureContext>(QuackClientOptions<QuackMeasureContext>())
                .ReplaceService<IModelCacheKeyFactory, QuackMeasureModelCacheKeyFactory>()
                .Options;
            await using var client = new QuackMeasureContext(options, table);
            await client.Database.OpenConnectionAsync();
            await serverContext.Database.ExecuteSqlRawAsync(change);

            Assert.Equal(typedChunks, SendsTypedChunks(client, "main", table));
            Assert.Equal(3, await client.BulkInsertAsync(
            [
                new QuackMeasure { Id = 1, First = 0.5, Second = -2 },
                new QuackMeasure { Id = 2, First = double.NaN, Second = double.PositiveInfinity },
                new QuackMeasure { Id = 3, First = double.NegativeInfinity, Second = double.MaxValue }
            ]));

            var stored = await client.Measures.AsNoTracking().OrderBy(measure => measure.Id).ToListAsync();
            Assert.Equal([1, 2, 3], stored.Select(measure => measure.Id));
            Assert.Equal([0.5, double.NaN, double.NegativeInfinity], stored.Select(measure => measure.First));
            Assert.Equal([-2, double.PositiveInfinity, double.MaxValue], stored.Select(measure => measure.Second));
        }
    }

    [QuackIntegrationFact]
    public async Task Quack_bulk_insert_with_a_sequence_default_joins_the_callers_transaction()
    {
        await using var serverContext = new QuackContext(QuackServerOptions<QuackContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);
        await using var client = new QuackDimensionContext(QuackClientOptions<QuackDimensionContext>());
        Assert.True(await client.Database.EnsureCreatedAsync());

        static QuackDimension Dimension(string code)
            => new() { Code = code, Name = code, LiteralDefault = "x", CorrelationId = Guid.NewGuid() };

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            Assert.Equal(1, await client.BulkInsertAsync([Dimension("rolled-back")]));
            await transaction.RollbackAsync();
        }

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            Assert.Equal(1, await client.BulkInsertAsync([Dimension("committed")]));
            await transaction.CommitAsync();
        }

        Assert.Equal(["committed"], await client.Dimensions.Select(dimension => dimension.Code).ToListAsync());
    }

    [QuackIntegrationFact]
    public async Task Quack_bulk_insert_is_atomic_with_the_rest_of_the_callers_transaction()
    {
        await using var serverContext = new QuackContext(QuackServerOptions<QuackContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);

        // The table exists before the client attaches, so typed chunks are available outside a transaction.
        await serverContext.Database.ExecuteSqlRawAsync(
            "CREATE SCHEMA analytics; CREATE TABLE analytics.schema_items(\"Id\" INTEGER PRIMARY KEY, \"Name\" VARCHAR NOT NULL);");
        await using var client = new SchemaQuackContext(QuackClientOptions<SchemaQuackContext>());
        await client.Database.OpenConnectionAsync();
        Assert.True(SendsTypedChunks(client, "analytics", "schema_items"));

        await WriteAsync(firstId: 1, commit: false);
        Assert.Empty(await StoredIdsAsync());

        await WriteAsync(firstId: 1, commit: true);
        Assert.Equal(Enumerable.Range(1, 1503), await StoredIdsAsync());

        // The connection returns to typed chunks once the transaction has ended.
        Assert.True(SendsTypedChunks(client, "analytics", "schema_items"));
        Assert.Equal(1, await client.BulkInsertAsync(SchemaItems(2000, 1)));
        Assert.Equal(1504, (await StoredIdsAsync()).Count);

        // Writes one row through SaveChanges on each side of the bulk insert, and one through an upsert.
        async Task WriteAsync(int firstId, bool commit)
        {
            await using var transaction = await client.Database.BeginTransactionAsync();
            Assert.Equal(
                client.GetService<IDuckDBEngineCapabilities>().SupportsRemoteBulkInsertInTransaction,
                SendsTypedChunks(client, "analytics", "schema_items"));
            client.Items.AddRange(SchemaItems(firstId, 1));
            await client.SaveChangesAsync();
            Assert.Equal(1500, await client.BulkInsertAsync(SchemaItems(firstId + 1, 1500)));
            Assert.Equal(1501, await client.Items.CountAsync());
            Assert.Equal(1, await client.UpsertAsync(SchemaItems(firstId + 1501, 1).ToArray()));
            client.Items.AddRange(SchemaItems(firstId + 1502, 1));
            await client.SaveChangesAsync();
            client.ChangeTracker.Clear();
            await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());
        }

        Task<List<int>> StoredIdsAsync()
            => serverContext.Database
                .SqlQueryRaw<int>("SELECT \"Id\" AS \"Value\" FROM analytics.schema_items ORDER BY \"Id\"")
                .ToListAsync();
    }

    [QuackIntegrationFact]
    public async Task Quack_transaction_disposal_keeps_the_error_that_ended_the_remote_transaction()
    {
        await using var serverContext = new QuackContext(QuackServerOptions<QuackContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);
        await using var client = new SchemaQuackContext(QuackClientOptions<SchemaQuackContext>());
        await client.Database.OpenConnectionAsync();

        async Task EndRemoteTransactionAsync()
        {
            await using var command = client.Database.GetDbConnection().CreateCommand();
            command.CommandText = "ROLLBACK;";
            await command.ExecuteNonQueryAsync();
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var transaction = await client.Database.BeginTransactionAsync();
            await EndRemoteTransactionAsync();
            throw new InvalidOperationException("original");
        });
        Assert.Equal("original", exception.Message);

        using (client.Database.BeginTransaction())
        {
            await EndRemoteTransactionAsync();
        }

        // An explicit rollback or commit still reports that the transaction was lost.
        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            await EndRemoteTransactionAsync();
            await Assert.ThrowsAsync<DuckDBException>(() => transaction.RollbackAsync());
            await Assert.ThrowsAsync<DuckDBException>(() => transaction.CommitAsync());
        }
    }

    [QuackIntegrationFact]
    public async Task Quack_commit_after_an_error_never_reports_success_for_rows_that_were_not_saved()
    {
        await using var serverContext = new QuackContext(QuackServerOptions<QuackContext>());
        await using var server = await StartIntegrationServerAsync(serverContext);
        await serverContext.Database.ExecuteSqlRawAsync("CREATE TABLE commit_probe (id INTEGER)");
        await using var client = new SchemaQuackContext(QuackClientOptions<SchemaQuackContext>());
        await client.Database.OpenConnectionAsync();

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            await ExecuteAsync("INSERT INTO commit_probe VALUES (1)");
            await Assert.ThrowsAsync<DuckDBException>(() => ExecuteAsync("SELECT CAST('x' AS INTEGER)"));
            await Assert.ThrowsAsync<DuckDBException>(() => transaction.CommitAsync());
        }

        Assert.Equal(0, await StoredRowsAsync());

        await using (var transaction = await client.Database.BeginTransactionAsync())
        {
            await ExecuteAsync("INSERT INTO commit_probe VALUES (1)");
            await transaction.CommitAsync();
        }

        Assert.Equal(1, await StoredRowsAsync());

        async Task ExecuteAsync(string sql)
        {
            await using var command = client.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        Task<int> StoredRowsAsync()
            => serverContext.Database
                .SqlQueryRaw<int>("SELECT count(*)::INTEGER AS \"Value\" FROM commit_probe")
                .SingleAsync();
    }

    [ConditionalTheory]
    [InlineData("nextval('dimensions_id_seq')", true)]
    [InlineData("(main.NEXTVAL('s') + 1)", true)]
    [InlineData("currval('s')", true)]
    [InlineData("uuid()", false)]
    [InlineData("'literal-default'", false)]
    public void Quack_bulk_insert_planner_recognises_sequence_defaults(string columnDefault, bool expected)
        => Assert.Equal(expected, QuackBulkInsertPlanner.ReadsSequence(columnDefault));

    [ConditionalFact]
    public void Quack_bulk_insert_planner_requires_matching_columns_for_typed_chunks()
    {
        (string, string?)[] server = [("id", null), ("name", "'none'")];

        Assert.True(QuackBulkInsertPlanner.CanSendTypedChunks(server, ["id", "name"]));
        Assert.False(QuackBulkInsertPlanner.CanSendTypedChunks(server, null));
        Assert.False(QuackBulkInsertPlanner.CanSendTypedChunks(server, []));
        Assert.False(QuackBulkInsertPlanner.CanSendTypedChunks(server, ["name", "id"]));
        Assert.False(QuackBulkInsertPlanner.CanSendTypedChunks(server, ["id", "name", "dropped"]));
        Assert.False(QuackBulkInsertPlanner.CanSendTypedChunks(server, ["id"]));
        Assert.False(QuackBulkInsertPlanner.CanSendTypedChunks([("id", "nextval('ids')")], ["id"]));
    }

    [ConditionalTheory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0.1)]
    public void Floating_point_literals_round_trip(double value)
    {
        using var context = new QuackContext(FileOptions<QuackContext>());
        var mappings = context.GetService<IRelationalTypeMappingSource>();
        using var connection = new DuckDBConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT CAST({mappings.FindMapping(typeof(double))!.GenerateSqlLiteral(value)} AS DOUBLE), "
            + $"CAST({mappings.FindMapping(typeof(float))!.GenerateSqlLiteral((float)value)} AS FLOAT)";

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(value, reader.GetDouble(0));
        Assert.Equal((float)value, reader.GetFloat(1));
    }

    private static bool SendsTypedChunks(DbContext context, string schema, string table)
    {
        var connection = Assert.IsType<QuackDbConnection>(context.Database.GetDbConnection());
        return QuackBulkInsertPlanner.CanSendTypedChunks(
            connection,
            context.GetService<ISqlGenerationHelper>(),
            schema,
            table,
            DuckDBBulkInsertPlanner<object>.GetColumns(connection, table, schema, database: null));
    }

    private static IEnumerable<SchemaQuackItem> SchemaItems(int firstId, int count)
        => Enumerable.Range(firstId, count).Select(id => new SchemaQuackItem { Id = id, Name = $"item-{id}" });

    private static string QuackIntegrationEndpoint
        => $"quack:localhost:{Environment.GetEnvironmentVariable("DUCKDB_QUACK_TEST_PORT") ?? "19494"}";

    private DbContextOptions<TContext> QuackServerOptions<TContext>()
        where TContext : DbContext
        => new DbContextOptionsBuilder<TContext>()
            .UseDuckDB(
                $"Data Source={DbPath};allow_unsigned_extensions=true",
                duckDb => duckDb.LoadExtension("httpfs"))
            .Options;

    private static DbContextOptions<TContext> QuackClientOptions<TContext>()
        where TContext : DbContext
        => new DbContextOptionsBuilder<TContext>()
            .UseDuckDB(
                "Data Source=:memory:;allow_unsigned_extensions=true",
                duckDb => duckDb.UseQuack(
                    QuackIntegrationEndpoint,
                    "integration-token",
                    quack => quack
                        .DisableSsl()
                        .ExtensionPath(Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH")!)))
            .Options;

    private static Task<DuckDBQuackServer> StartIntegrationServerAsync(DbContext serverContext)
        => serverContext.Database.StartQuackServerAsync(new DuckDBQuackServerOptions
        {
            Uri = QuackIntegrationEndpoint,
            Token = "integration-token",
            DisableSsl = true,
            ExtensionPath = Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH")!
        });

    [ConditionalFact]
    public void UseQuack_is_opt_in_and_does_not_change_native_connection_path()
    {
        using var native = new QuackContext(FileOptions<QuackContext>());
        using var remote = new QuackContext(
            new DbContextOptionsBuilder<QuackContext>()
                .UseQuack("quack:localhost:9494", "secret-token")
                .Options);

        Assert.IsType<DuckDBConnection>(native.Database.GetDbConnection());
        Assert.IsType<QuackDbConnection>(remote.Database.GetDbConnection());
        Assert.False(native.GetService<IDuckDBEngineCapabilities>().SupportsRemoteCommandExecution);
        Assert.False(native.GetService<IDuckDBEngineCapabilities>().SupportsRemoteBulkInsert);
        var remoteCapabilities = remote.GetService<IDuckDBEngineCapabilities>();
        Assert.True(remoteCapabilities.SupportsRemoteCommandExecution);
        Assert.True(remoteCapabilities.SupportsRemoteBulkInsert);
        Assert.True(remoteCapabilities.SupportsBulkInsertKeyReservation);
        Assert.False(remoteCapabilities.SupportsHiLoKeyGeneration);
        Assert.True(remoteCapabilities.SupportsSequences);
        Assert.True(remoteCapabilities.SupportsGeneratedColumns);
        Assert.True(remoteCapabilities.SupportsSqlDefaultExpressions);
        Assert.True(remoteCapabilities.SupportsStoreGeneratedValues);
        Assert.True(remoteCapabilities.SupportsSaveChangesBatching);
        Assert.False(remoteCapabilities.SupportsMultipleStatementsPerCommand);
        Assert.False(remoteCapabilities.SupportsTieredStorage);
        Assert.False(remoteCapabilities.SupportsEfMigrations);
        Assert.True(remoteCapabilities.SupportsSchemaManagement);
        Assert.False(remoteCapabilities.SupportsDatabaseDeletion);

        var nativeUpsertPlan = DuckDBUpsertPlanner.GetOrCreate(native, typeof(QuackItem));
        var remoteUpsertPlan = DuckDBUpsertPlanner.GetOrCreate(remote, typeof(QuackItem));
        Assert.Empty(nativeUpsertPlan.ValueAccessors);
        Assert.NotNull(nativeUpsertPlan.WriteRow);
        Assert.Equal(remoteUpsertPlan.InsertColumns.Length, remoteUpsertPlan.ValueAccessors.Length);
        Assert.Null(remoteUpsertPlan.WriteRow);
    }

    [ConditionalFact]
    public void Quack_secret_is_excluded_from_log_fragment_and_debug_information()
    {
        const string token = "do-not-log-this-token";
        var options = new DbContextOptionsBuilder<QuackContext>()
            .UseQuack("quack:localhost:9494", token)
            .Options;
        var extension = options.FindExtension<DuckDBOptionsExtension>()!;
        var debug = new Dictionary<string, string>();

        extension.Info.PopulateDebugInfo(debug);

        Assert.Contains("Quack", extension.Info.LogFragment);
        Assert.DoesNotContain(token, extension.Info.LogFragment);
        Assert.DoesNotContain(token, string.Join(";", debug.Select(pair => $"{pair.Key}={pair.Value}")));
    }

    [ConditionalFact]
    public void Quack_profile_validates_endpoint_token_and_incompatible_profiles_before_opening()
    {
        var endpointOptions = new DbContextOptionsBuilder<QuackContext>()
            .UseQuack("https://localhost:9494", "valid-token")
            .Options;
        var endpointException = Assert.Throws<InvalidOperationException>(
            () => endpointOptions.FindExtension<DuckDBOptionsExtension>()!.Validate(endpointOptions));
        Assert.Contains("quack:", endpointException.Message);

        Assert.Throws<ArgumentException>(() =>
            new DbContextOptionsBuilder<QuackContext>().UseQuack("quack:localhost", "abc"));

        var combined = new DbContextOptionsBuilder<QuackContext>()
            .UseDuckDB("Data Source=:memory:", duckDb =>
            {
                duckDb.UseDuckLake("lake.ducklake");
                duckDb.UseQuack("quack:localhost", "valid-token");
            })
            .Options;
        var combinedException = Assert.Throws<InvalidOperationException>(
            () => combined.FindExtension<DuckDBOptionsExtension>()!.Validate(combined));
        Assert.Contains("cannot be combined", combinedException.Message);

        using var suppliedConnection = new DuckDBConnection("Data Source=:memory:");
        var supplied = new DbContextOptionsBuilder<QuackContext>()
            .UseDuckDB(
                suppliedConnection,
                contextOwnsConnection: false,
                duckDb => duckDb.UseQuack("quack:localhost", "valid-token"))
            .Options;
        var suppliedException = Assert.Throws<InvalidOperationException>(
            () => supplied.FindExtension<DuckDBOptionsExtension>()!.Validate(supplied));
        Assert.Contains("caller-supplied DbConnection", suppliedException.Message);
    }

    [ConditionalFact]
    public void Quack_parameter_expansion_preserves_quoted_text_and_renders_typed_values()
    {
        using var command = new DuckDBCommand();
        command.Parameters.Add(new DuckDBParameter("name", "O'Brien"));
        command.Parameters.Add(new DuckDBParameter("id", 42));
        command.Parameters.Add(new DuckDBParameter("bytes", new byte[] { 0x01, 0xAF }));
        command.Parameters.Add(new DuckDBParameter("ids", new[] { 1, 2, 3 }));

        var sql = QuackSqlTextBuilder.ExpandParameters(
            "SELECT '$name' AS literal, \"$id\" AS identifier -- $bytes\n"
            + "FROM events WHERE name = $name AND id = $id AND payload = $bytes AND id = ANY($ids)",
            command.Parameters);

        Assert.Contains("'$name' AS literal", sql);
        Assert.Contains("\"$id\" AS identifier", sql);
        Assert.Contains("-- $bytes", sql);
        Assert.Contains("name = 'O''Brien'", sql);
        Assert.Contains("id = 42", sql);
        Assert.Contains("payload = from_hex('01AF')", sql);
        Assert.Contains("ANY([1, 2, 3])", sql);
    }

    [ConditionalFact]
    public void Quack_parameter_expansion_preserves_casts_and_dollar_quoted_text()
    {
        using var command = new DuckDBCommand();
        command.Parameters.Add(new DuckDBParameter("value", "{\"ok\":true}"));
        command.Parameters.Add(new DuckDBParameter("JSON", "must-not-replace-cast"));

        var sql = QuackSqlTextBuilder.ExpandParameters(
            "SELECT $value::JSON, $$ $value::JSON $$, $body$ $value::JSON $body$, "
            + "/* outer /* $value */ $value */ $value",
            command.Parameters);

        Assert.Equal(
            "SELECT '{\"ok\":true}'::JSON, $$ $value::JSON $$, $body$ $value::JSON $body$, "
            + "/* outer /* $value */ $value */ '{\"ok\":true}'",
            sql);

        using var enumCommand = new DuckDBCommand();
        enumCommand.Parameters.Add(new DuckDBParameter("value", TestStatus.Enabled));
        Assert.Equal("SELECT 2", QuackSqlTextBuilder.ExpandParameters("SELECT $value", enumCommand.Parameters));
    }

    [ConditionalFact]
    public void Quack_parameter_expansion_preserves_escape_string_literals()
    {
        using var command = new DuckDBCommand();
        command.Parameters.Add(new DuckDBParameter("value", 42));

        var sql = QuackSqlTextBuilder.ExpandParameters(
            """SELECT E'it\'s $value', $value""",
            command.Parameters);

        Assert.Equal("""SELECT E'it\'s $value', 42""", sql);
    }

    [ConditionalFact]
    public void Quack_temporal_literals_are_invariant()
    {
        var customCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        customCulture.DateTimeFormat.TimeSeparator = ".";
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = customCulture;

            Assert.Equal(
                "TIMESTAMP '2026-08-15 13:14:15.1234567'",
                QuackSqlTextBuilder.GenerateLiteral(new DateTime(2026, 8, 15, 13, 14, 15, 123).AddTicks(4567)));
            Assert.Equal(
                "TIMESTAMPTZ '2026-08-15 13:14:15.0000000+02:30'",
                QuackSqlTextBuilder.GenerateLiteral(
                    new DateTimeOffset(2026, 8, 15, 13, 14, 15, TimeSpan.FromMinutes(150))));
            Assert.Equal(
                "TIME '13:14:15.0000000'",
                QuackSqlTextBuilder.GenerateLiteral(new TimeOnly(13, 14, 15)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [ConditionalFact]
    public void Quack_command_rejects_non_text_command_types_before_connecting()
    {
        using var context = new QuackContext(
            new DbContextOptionsBuilder<QuackContext>()
                .UseQuack("quack:localhost:1", "valid-token")
                .Options);
        using var command = context.Database.GetDbConnection().CreateCommand();

        var exception = Assert.Throws<NotSupportedException>(() => command.CommandType = CommandType.StoredProcedure);

        Assert.Contains("CommandType.Text", exception.Message);
    }

    [ConditionalFact]
    public void Quack_parameter_expansion_rejects_output_parameters()
    {
        using var command = new DuckDBCommand();
        command.Parameters.Add(new DuckDBParameter("value", 42)
        {
            Direction = ParameterDirection.Output
        });

        var exception = Assert.Throws<NotSupportedException>(
            () => QuackSqlTextBuilder.ExpandParameters("SELECT $value", command.Parameters));

        Assert.Contains("input parameters only", exception.Message);
    }

    [ConditionalFact]
    public void Quack_accepts_save_changes_batching_without_changing_the_connection_lifecycle()
    {
        using var context = new QuackContext(
            new DbContextOptionsBuilder<QuackContext>()
                .UseQuack(
                    "quack:localhost:1",
                    "valid-token",
                    duckDBOptionsAction: duckDb => duckDb.EnableBulkInsertBatching())
                .Options);
        Assert.True(context.GetService<IDuckDBEngineCapabilities>().SupportsSaveChangesBatching);
        _ = context.Model;
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    [ConditionalFact]
    public void Explicit_remote_replay_rejects_an_in_process_context()
    {
        using var context = new QuackContext(FileOptions<QuackContext>());
        var plan = new DuckDBCommandPlan("SELECT 1", []);

        var exception = Assert.Throws<InvalidOperationException>(
            () => { _ = context.Database.ReplayQuackCommandAsync(plan); });

        Assert.Contains("UseQuack", exception.Message);
    }

    [ConditionalFact]
    public async Task Quack_database_deletion_fails_before_connecting()
    {
        await using var context = new QuackContext(
            new DbContextOptionsBuilder<QuackContext>()
                .UseQuack("quack:localhost:1", "valid-token")
                .Options);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(
            () => context.Database.EnsureDeletedAsync());

        Assert.Contains("owned by the server", exception.Message);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    [ConditionalFact]
    public void Quack_database_deletion_fails_before_connecting_synchronously()
    {
        using var context = new QuackContext(
            new DbContextOptionsBuilder<QuackContext>()
                .UseQuack("quack:localhost:1", "valid-token")
                .Options);

        var exception = Assert.Throws<NotSupportedException>(
            () => context.Database.EnsureDeleted());

        Assert.Contains("owned by the server", exception.Message);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    [ConditionalFact]
    public void Quack_sequence_generated_model_is_accepted_during_model_validation()
    {
        using var context = new GeneratedQuackContext(
            new DbContextOptionsBuilder<GeneratedQuackContext>()
                .UseQuack("quack:localhost:1", "valid-token")
                .Options);

        Assert.NotNull(context.Model.FindEntityType(typeof(GeneratedQuackItem)));
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    private sealed class QuackContext(DbContextOptions<QuackContext> options) : DbContext(options)
    {
        public DbSet<QuackItem> Items => Set<QuackItem>();
        public DbSet<GeneratedQuackItem> GeneratedItems => Set<GeneratedQuackItem>();
        public DbSet<SchemaGeneratedQuackItem> SchemaGeneratedItems => Set<SchemaGeneratedQuackItem>();
        public DbSet<QuackParent> Parents => Set<QuackParent>();
        public DbSet<QuackChild> Children => Set<QuackChild>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<QuackItem>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.Property(item => item.Name).IsRequired().IsConcurrencyToken();
            });

            modelBuilder.Entity<GeneratedQuackItem>(entity =>
            {
                entity.ToTable("generated_items");
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Id).HasColumnName("id").UseAutoIncrement();
                entity.Property(item => item.Name).HasColumnName("name").IsRequired();
                entity.Property(item => item.LiteralDefault)
                    .HasColumnName("literal_default")
                    .HasDefaultValue("literal-default");
                entity.Property(item => item.CreatedAt)
                    .HasColumnName("created_at")
                    .HasDefaultValueSql("current_timestamp");
                entity.Property(item => item.CorrelationId)
                    .HasColumnName("correlation_id")
                    .HasDefaultValueSql("uuid()");
                entity.Property(item => item.UpperName)
                    .HasColumnName("upper_name")
                    .HasComputedColumnSql("upper(\"name\")");
            });

            modelBuilder.Entity<SchemaGeneratedQuackItem>(entity =>
            {
                entity.ToTable("generated_schema_items", "generated_schema");
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Id).HasColumnName("id").UseAutoIncrement();
                entity.Property(item => item.Name).HasColumnName("name").IsRequired();
                entity.Property(item => item.CreatedAt)
                    .HasColumnName("created_at")
                    .HasDefaultValueSql("current_timestamp");
            });

            // EnsureCreated would add a physical foreign key, so the test that uses these tables creates them itself.
            ConfigureRelationship(modelBuilder);
            modelBuilder.Entity<QuackParent>().ToTable("Parents", table => table.ExcludeFromMigrations());
            modelBuilder.Entity<QuackChild>().ToTable("Children", table => table.ExcludeFromMigrations());
        }
    }

    private sealed class QuackForeignKeyContext(DbContextOptions<QuackForeignKeyContext> options) : DbContext(options)
    {
        public DbSet<QuackParent> Parents => Set<QuackParent>();
        public DbSet<QuackChild> Children => Set<QuackChild>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => ConfigureRelationship(modelBuilder);
    }

    private static void ConfigureRelationship(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<QuackParent>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Id).ValueGeneratedNever();
            entity.Property(value => value.Name).IsRequired();
            entity.HasMany(value => value.Children)
                .WithOne()
                .HasForeignKey(value => value.ParentId);
        });

        modelBuilder.Entity<QuackChild>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Id).ValueGeneratedNever();
            entity.Property(value => value.Value).IsRequired();
        });
    }

    private sealed class QuackDimensionContext(DbContextOptions<QuackDimensionContext> options) : DbContext(options)
    {
        public DbSet<QuackDimension> Dimensions => Set<QuackDimension>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<QuackDimension>(entity =>
            {
                entity.ToTable("dimensions");
                entity.Property(dimension => dimension.Id).HasColumnName("id").UseAutoIncrement();
                entity.Property(dimension => dimension.Code).HasColumnName("code");
                entity.HasIndex(dimension => dimension.Code).IsUnique();
                entity.Property(dimension => dimension.Name).HasColumnName("name").IsRequired();
                entity.Property(dimension => dimension.LiteralDefault)
                    .HasColumnName("literal_default")
                    .HasDefaultValue("literal-default");
                entity.Property(dimension => dimension.CorrelationId)
                    .HasColumnName("correlation_id")
                    .HasDefaultValueSql("uuid()");
            });
    }

    private sealed class QuackDimension
    {
        public long Id { get; set; }
        public string Code { get; set; } = null!;
        public string Name { get; set; } = null!;
        public string LiteralDefault { get; set; } = null!;
        public Guid CorrelationId { get; set; }
    }

    private sealed class QuackItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = null!;
    }

    private sealed class GeneratedQuackContext(DbContextOptions<GeneratedQuackContext> options) : DbContext(options)
    {
        public DbSet<GeneratedQuackItem> Items => Set<GeneratedQuackItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<GeneratedQuackItem>(entity =>
            {
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Id).UseAutoIncrement();
            });
        }
    }

    private sealed class GeneratedQuackItem
    {
        public long Id { get; set; }
        public string Name { get; set; } = null!;
        public string LiteralDefault { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
        public Guid CorrelationId { get; set; }
        public string UpperName { get; set; } = null!;
    }

    private sealed class QuackMeasureContext(DbContextOptions<QuackMeasureContext> options, string table) : DbContext(options)
    {
        internal string Table { get; } = table;

        public DbSet<QuackMeasure> Measures => Set<QuackMeasure>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<QuackMeasure>(entity =>
            {
                entity.ToTable(Table);
                entity.HasKey(measure => measure.Id);
                entity.Property(measure => measure.Id).HasColumnName("id").ValueGeneratedNever();
                entity.Property(measure => measure.First).HasColumnName("first");
                entity.Property(measure => measure.Second).HasColumnName("second");
            });
    }

    private sealed class QuackMeasureModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
            => (context.GetType(), ((QuackMeasureContext)context).Table, designTime);
    }

    private sealed class QuackMeasure
    {
        public int Id { get; set; }
        public double First { get; set; }
        public double Second { get; set; }
    }

    private sealed class QuackParent
    {
        public int Id { get; set; }
        public string Name { get; set; } = null!;
        public List<QuackChild> Children { get; set; } = [];
    }

    private sealed class SchemaGeneratedQuackItem
    {
        public long Id { get; set; }
        public string Name { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
    }

    private sealed class QuackChild
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
        public string Value { get; set; } = null!;
    }

    private sealed class SchemaQuackContext(DbContextOptions<SchemaQuackContext> options) : DbContext(options)
    {
        public DbSet<SchemaQuackItem> Items => Set<SchemaQuackItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SchemaQuackItem>(entity =>
            {
                entity.ToTable("schema_items", "analytics");
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Id).ValueGeneratedNever();
                entity.Property(item => item.Name).IsRequired();
            });
        }
    }

    private sealed class SchemaQuackItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = null!;
    }

    private enum TestStatus
    {
        Enabled = 2
    }

}

/// <summary>
///     Runs only when <c>DUCKDB_QUACK_EXTENSION_PATH</c> is set. A path that does not exist fails the tests instead of
///     skipping them, so a broken CI setup cannot pass.
/// </summary>
public class QuackIntegrationFactAttribute : FactAttribute
{
    public QuackIntegrationFactAttribute()
    {
        if (string.IsNullOrEmpty(ExtensionPath))
        {
            Skip = "Set DUCKDB_QUACK_EXTENSION_PATH to a Quack extension built for the pinned DuckDB runtime.";
        }
    }

    protected static string? ExtensionPath
        => Environment.GetEnvironmentVariable("DUCKDB_QUACK_EXTENSION_PATH");
}

/// <summary>
///     Skips on published Quack builds that cannot attach a catalog containing physical foreign keys, which
///     duckdb-quack PR #248 fixes. Builds are listed by exact version, so the test runs on every other build, and
///     fails there if the fix is missing.
/// </summary>
public sealed class QuackForeignKeyFactAttribute : QuackIntegrationFactAttribute
{
    // The build published for DuckDB 1.5.6 on 27 September 2026.
    private static readonly string[] BuildsWithoutForeignKeyAttach = ["7e80f7f"];

    private static readonly Lazy<string?> ExtensionVersion = new(ReadExtensionVersion);

    public QuackForeignKeyFactAttribute()
    {
        if (Skip is null && BuildsWithoutForeignKeyAttach.Contains(ExtensionVersion.Value))
        {
            Skip = $"Quack build {ExtensionVersion.Value} cannot attach a catalog with physical foreign keys. "
                + "duckdb-quack PR #248 fixes this and is not in that build.";
        }
    }

    private static string? ReadExtensionVersion()
    {
        try
        {
            using var connection = new DuckDBConnection("Data Source=:memory:;allow_unsigned_extensions=true");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"LOAD '{ExtensionPath!.Replace("'", "''")}'; "
                + "SELECT extension_version FROM duckdb_extensions() WHERE extension_name = 'quack'";
            return command.ExecuteScalar() as string;
        }
        catch (DuckDBException)
        {
            // Let the test run and report why the extension does not load.
            return null;
        }
    }
}