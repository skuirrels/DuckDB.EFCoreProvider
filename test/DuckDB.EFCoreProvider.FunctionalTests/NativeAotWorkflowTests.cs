using Xunit;
using static Microsoft.EntityFrameworkCore.DesignTimeWorkflow;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
///     Publishes a consumer with a compiled model and precompiled queries as a NativeAOT executable and runs it against
///     native DuckDB and DuckLake. Type mappings, converters and comparers that rely on runtime generic instantiation or
///     on non-public members only fail in this setting, so in-process compiled-model tests cannot catch them.
/// </summary>
public sealed class NativeAotWorkflowTests
{
    [Theory]
    [InlineData("NativeContext", "native")]
    [InlineData("LakeContext", "lake")]
    public void Published_NativeAOT_consumer_runs_compiled_model_and_precompiled_queries(string context, string profile)
    {
        // Roslyn resolves source paths through symbolic links (/var is /private/var on macOS), and the generated
        // interceptors must name the path the compiler sees.
        var root = ResolveRealPath(Path.Combine(Path.GetTempPath(), $"duckdb-native-aot-{profile}-{Guid.NewGuid():N}"));

        try
        {
            File.WriteAllText(
                Path.Combine(root, "Consumer.csproj"),
                CreateProjectFile(
                    FindProviderProject(),
                    """

                        <PublishAot>true</PublishAot>
                        <InterceptorsNamespaces>$(InterceptorsNamespaces);Microsoft.EntityFrameworkCore.GeneratedInterceptors</InterceptorsNamespaces>
                    """));

            // One context per project: EF's query precompiler cannot evaluate queries of a second context type in
            // the same project.
            File.WriteAllText(Path.Combine(root, "Program.cs"), ConsumerHeader + ScenarioTemplate.Replace("__CONTEXT__", context));

            var repositoryRoot = FindRepositoryRoot();
            // PublishAot also turns dynamic code off in the build output's runtime configuration, which the EF tools
            // load to build the design-time model, so the design-time build leaves it off.
            RunDotnet(root, "build", "-p:PublishAot=false");
            VerifyToolVersion(repositoryRoot);

            var designRoot = ("AOT_CONSUMER_DESIGN_ROOT", Path.Combine(root, "design"));

            // A NativeAOT application cannot build the design-time model EnsureCreated needs, so it creates its schema
            // from a script generated at design time, as it would apply migrations.
            RunEf(
                repositoryRoot,
                root,
                ["dbcontext", "script", "--no-build", "--context", context, "--output", Path.Combine(root, "schema.sql")],
                designRoot);
            RunEf(
                repositoryRoot,
                root,
                [
                    "dbcontext",
                    "optimize",
                    "--no-build",
                    "--context",
                    context,
                    "--output-dir",
                    "Generated",
                    "--namespace",
                    "Consumer.Generated",
                    "--precompile-queries",
                    "--nativeaot"
                ],
                designRoot);

            var publishDirectory = Path.Combine(root, "publish");
            RunDotnet(root, "publish", "--configuration", "Release", "--output", publishDirectory);

            var executable = Path.Combine(publishDirectory, OperatingSystem.IsWindows() ? "Consumer.exe" : "Consumer");
            var output = Run(executable, root, [Path.Combine(root, "data")]);
            Assert.Contains($"NativeAOT scenario passed: {context}", output, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static string ResolveRealPath(string path)
    {
        Directory.CreateDirectory(path);
        var fullPath = Path.GetFullPath(path);
        var resolved = Path.GetPathRoot(fullPath)!;
        foreach (var segment in fullPath[resolved.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, segment);
            if (new DirectoryInfo(resolved).ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                resolved = target.FullName;
            }
        }

        return resolved;
    }

    // The consumer stays inside what EF Core's NativeAOT support handles independently of the provider: entities in the
    // global namespace and not sealed, property access mode, no enum properties, no SqlQuery<T>, raw string literals
    // for FromSql, and no captured variables inside a terminal operator's predicate.
    private const string ConsumerHeader = """"
        using System.Runtime.CompilerServices;
        using DuckDB.EFCoreProvider.Extensions;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Design;

        public class Blog
        {
            public int Id { get; set; }
            public string Name { get; set; } = "";
            public decimal Rating { get; set; }
            public DateTime CreatedAt { get; set; }
            public DateTimeOffset UpdatedAt { get; set; }
            public DateOnly Founded { get; set; }
            public TimeOnly Opens { get; set; }
            public TimeSpan Duration { get; set; }
            public char Grade { get; set; }
            public Guid ExternalId { get; set; }
            public byte[] Logo { get; set; } = [];
            public List<byte[]> Attachments { get; set; } = [];
            public List<string> Labels { get; set; } = [];
            public List<Post> Posts { get; set; } = [];
        }

        public class Post
        {
            public int Id { get; set; }
            public int BlogId { get; set; }
            public string Title { get; set; } = "";
            public int Views { get; set; }
        }

        // Written but never read through EF: DuckDB.NET reads value-type LIST and MAP values through runtime generic
        // instantiation, so the scenario checks the stored values with plain ADO.NET instead.
        public class Metric
        {
            public int Id { get; set; }
            public int[] Values { get; set; } = [];
            public Dictionary<string, int> Tags { get; set; } = [];
        }

        public abstract class ConsumerContext(DbContextOptions options) : DbContext(options)
        {
            public DbSet<Blog> Blogs => Set<Blog>();
            public DbSet<Post> Posts => Set<Post>();
            public DbSet<Metric> Metrics => Set<Metric>();

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                // Precompiled queries otherwise read primitive collections through backing-field accessors that EF
                // generates without 'ref', which NativeAOT rejects with BadImageFormatException.
                modelBuilder.UsePropertyAccessMode(PropertyAccessMode.Property);
                modelBuilder.Entity<Blog>(entity =>
                {
                    entity.Property(blog => blog.Id).ValueGeneratedNever();
                    entity.Property(blog => blog.Rating).HasPrecision(10, 2);
                    entity.Property(blog => blog.Opens).HasColumnType("TIMETZ");
                });
                modelBuilder.Entity<Post>().Property(post => post.Id).ValueGeneratedNever();
                modelBuilder.Entity<Metric>().Property(metric => metric.Id).ValueGeneratedNever();
            }
        }

        public sealed class NativeContext(DbContextOptions<NativeContext> options) : ConsumerContext(options)
        {
            public static NativeContext Create(string root)
                => new(new DbContextOptionsBuilder<NativeContext>()
                    .UseDuckDB($"Data Source={Path.Combine(root, "native.duckdb")}")
                    .Options);
        }

        public sealed class LakeContext(DbContextOptions<LakeContext> options) : ConsumerContext(options)
        {
            public static LakeContext Create(string root)
                => new(new DbContextOptionsBuilder<LakeContext>()
                    .UseDuckLake(
                        Path.Combine(root, "catalog.ducklake"),
                        lake => lake.CatalogName("lake").DataPath(Path.Combine(root, "lake-data")))
                    .Options);
        }

        public sealed class NativeContextFactory : IDesignTimeDbContextFactory<NativeContext>
        {
            public NativeContext CreateDbContext(string[] args)
                => NativeContext.Create(Helpers.DesignRoot("native"));
        }

        public sealed class LakeContextFactory : IDesignTimeDbContextFactory<LakeContext>
        {
            public LakeContext CreateDbContext(string[] args)
                => LakeContext.Create(Helpers.DesignRoot("lake"));
        }

        public static class Helpers
        {
            public static string DesignRoot(string profile)
            {
                var root = Path.Combine(
                    Environment.GetEnvironmentVariable("AOT_CONSUMER_DESIGN_ROOT") ?? Path.GetTempPath(),
                    profile);
                Directory.CreateDirectory(Path.Combine(root, "lake-data"));
                return root;
            }

            public static Blog NewBlog(int id, string name, params Post[] posts)
                => new()
                {
                    Id = id,
                    Name = name,
                    Rating = 4.25m,
                    CreatedAt = new DateTime(2024, 1, 2, 3, 4, 5),
                    UpdatedAt = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)),
                    Founded = new DateOnly(2020, 5, 6),
                    Opens = new TimeOnly(9, 30),
                    Duration = TimeSpan.FromMinutes(95),
                    Grade = 'A',
                    ExternalId = Guid.NewGuid(),
                    Logo = [1, 2],
                    Attachments = [[3], [4, 5]],
                    Labels = ["x", "y"],
                    Posts = [.. posts]
                };

            public static void Require(bool condition, string message)
            {
                if (!condition)
                {
                    throw new InvalidOperationException(message);
                }
            }
        }

        """";

    private const string ScenarioTemplate = """"
        public static class Program
        {
            public static int Main(string[] args)
            {
                Helpers.Require(!RuntimeFeature.IsDynamicCodeSupported, "The consumer must run as a NativeAOT executable.");
                var root = args[0];
                Directory.CreateDirectory(Path.Combine(root, "lake-data"));

                using (var context = __CONTEXT__.Create(root))
                {
                    var script = File.ReadAllText(Path.Combine(Environment.CurrentDirectory, "schema.sql"));
                    foreach (var statement in script.Split(';').Select(part => part.Trim().Trim('\uFEFF')).Where(part => part.Length > 0))
                    {
                        context.Database.ExecuteSqlRaw(statement);
                    }

                    context.Blogs.Add(Helpers.NewBlog(1, "alpha", new Post { Id = 10, Title = "a1", Views = 5 }, new Post { Id = 11, Title = "a2", Views = 15 }));
                    context.Blogs.Add(Helpers.NewBlog(2, "beta", new Post { Id = 20, Title = "b1", Views = 50 }));
                    context.Blogs.Add(Helpers.NewBlog(3, "gamma"));
                    context.Metrics.Add(new Metric { Id = 1, Values = [1, 2, 3], Tags = new() { ["a"] = 1, ["b"] = 2 } });
                    context.Metrics.Add(new Metric { Id = 2, Values = [4], Tags = new() { ["c"] = 3 } });
                    Helpers.Require(context.SaveChanges() == 8, "SaveChanges did not insert the graph.");
                }

                using (var context = __CONTEXT__.Create(root))
                {
                    context.BulkInsert([new Post { Id = 30, BlogId = 2, Title = "b2", Views = 7 }]);
                    var connection = context.Database.GetDbConnection();
                    context.Database.OpenConnection();
                    using var command = connection.CreateCommand();
                    command.CommandText = """SELECT CAST(sum(len("Values") * 10 + cardinality("Tags")) AS BIGINT) FROM "Metrics" """;
                    Helpers.Require(Convert.ToInt64(command.ExecuteScalar()) == 43, "LIST and MAP values were not written.");
                }

                using (var context = __CONTEXT__.Create(root))
                {
                    var blog = context.Blogs.Include(b => b.Posts).AsNoTracking().Single(b => b.Name == "alpha");
                    Helpers.Require(blog.Posts.Count == 2, "Include did not load the posts.");
                    Helpers.Require(blog.Rating == 4.25m, "DECIMAL did not round-trip.");
                    Helpers.Require(blog.CreatedAt == new DateTime(2024, 1, 2, 3, 4, 5), "TIMESTAMP did not round-trip.");
                    Helpers.Require(
                        blog.UpdatedAt.UtcDateTime == new DateTime(2024, 1, 2, 1, 4, 5, DateTimeKind.Utc),
                        "TIMESTAMPTZ did not round-trip.");
                    Helpers.Require(blog.Founded == new DateOnly(2020, 5, 6), "DATE did not round-trip.");
                    Helpers.Require(blog.Opens == new TimeOnly(9, 30), "TIMETZ did not round-trip.");
                    Helpers.Require(blog.Duration == TimeSpan.FromMinutes(95), "TimeSpan did not round-trip.");
                    Helpers.Require(blog.Grade == 'A', "char did not round-trip.");
                    Helpers.Require(blog.Logo.SequenceEqual(new byte[] { 1, 2 }), "BLOB did not round-trip.");
                    Helpers.Require(
                        blog.Attachments.Count == 2 && blog.Attachments[1].SequenceEqual(new byte[] { 4, 5 }),
                        "BLOB[] did not round-trip.");
                    Helpers.Require(string.Concat(blog.Labels) == "xy", "VARCHAR[] did not round-trip.");

                    var ids = new List<int> { 10, 20 };
                    var titles = context.Posts.Where(p => ids.Contains(p.Id)).OrderBy(p => p.Id).Select(p => p.Title).ToList();
                    Helpers.Require(string.Join(",", titles) == "a1,b1", "Contains over a local list failed.");

                    var labelled = context.Blogs.Where(b => b.Labels.Contains("y")).OrderBy(b => b.Id).Select(b => b.Id).ToList();
                    Helpers.Require(labelled.Count == 3, "A LIST predicate failed.");

                    var totals = context.Posts.GroupBy(p => p.BlogId).Select(g => new { g.Key, Views = g.Sum(p => p.Views) })
                        .OrderBy(row => row.Key).ToList();
                    Helpers.Require(totals.Count == 2 && totals[0].Views == 20 && totals[1].Views == 57, "GroupBy failed.");
                }

                using (var context = __CONTEXT__.Create(root))
                {
                    var gamma = context.Blogs.Single(b => b.Id == 3);
                    gamma.Labels.Add("z");
                    gamma.Rating = 1.5m;
                    gamma.UpdatedAt = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero);
                    Helpers.Require(context.SaveChanges() == 1, "The tracked update was not saved.");
                }

                using (var context = __CONTEXT__.Create(root))
                {
                    var gamma = context.Blogs.AsNoTracking().Single(b => b.Id == 3);
                    Helpers.Require(
                        string.Concat(gamma.Labels) == "xyz" && gamma.Rating == 1.5m && gamma.UpdatedAt.Year == 2025,
                        "The tracked update did not round-trip.");

                    var updated = context.Posts.Where(p => p.BlogId == 1)
                        .ExecuteUpdate(setters => setters.SetProperty(p => p.Views, p => p.Views + 1));
                    Helpers.Require(updated == 2, "ExecuteUpdate failed.");

                    var name = "beta";
                    var beta = context.Blogs.FromSql($"""SELECT * FROM "Blogs" WHERE "Name" = {name}""").AsNoTracking().Single();
                    Helpers.Require(beta.Id == 2, "FromSql failed.");

                    context.Upsert([new Post { Id = 11, BlogId = 1, Title = "a2-upserted", Views = 1 }, new Post { Id = 12, BlogId = 1, Title = "a3", Views = 1 }]);
                    var upserted = context.Posts.Where(p => p.BlogId == 1).OrderBy(p => p.Id).Select(p => p.Title).ToList();
                    Helpers.Require(string.Join(",", upserted) == "a1,a2-upserted,a3", "Upsert failed.");
                }

                Console.WriteLine("NativeAOT scenario passed: __CONTEXT__");
                return 0;
            }
        }

        """";
}