using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit;

namespace Microsoft.EntityFrameworkCore.Query;

public class MappingQueryDuckDBTest : MappingQueryTestBase<MappingQueryDuckDBTest.MappingQueryDuckDBFixture>
{
    public MappingQueryDuckDBTest(MappingQueryDuckDBFixture fixture, ITestOutputHelper testOutputHelper) : base(fixture)
    {
        fixture.TestSqlLoggerFactory.Clear();
        fixture.TestSqlLoggerFactory.SetTestOutputHelper(testOutputHelper);
    }

    [ConditionalFact(Skip = DuckDBSkipReasons.Tbd)]
    public override void All_customers()
    {
        base.All_customers();
    }

    [ConditionalFact(Skip = DuckDBSkipReasons.Tbd)]
    public override void All_employees()
    {
        base.All_employees();
    }

    [ConditionalFact(Skip = DuckDBSkipReasons.Tbd)]
    public override void All_orders()
    {
        base.All_orders();
    }

    [ConditionalFact(Skip = DuckDBSkipReasons.Tbd)]
    public override void Project_nullable_enum()
    {
        base.Project_nullable_enum();
    }

    public class MappingQueryDuckDBFixture : MappingQueryFixtureBase
    {
        protected override ITestStoreFactory TestStoreFactory
            => DuckDBNorthwindTestStoreFactory.Instance;

#if NET11_0_OR_GREATER
        protected override string DatabaseSchema { get; } = null!;
#else
        protected override string? DatabaseSchema { get; } = null;
#endif

        // This fixture shares the "northwind" store with the Northwind query fixtures, and a shared store is set up
        // only once per test run. Set it up with the real Northwind schema and data first; otherwise, when this
        // fixture runs first, its partial mapped schema becomes the store and every Northwind query test fails.
#if NET11_0_OR_GREATER
        public override async ValueTask InitializeAsync()
#else
        public override async Task InitializeAsync()
#endif
        {
            var northwind = new NorthwindQueryDuckDBFixture<NoopModelCustomizer>();
            try
            {
                await northwind.InitializeAsync();
            }
            finally
            {
                await northwind.DisposeAsync();
            }

            await base.InitializeAsync();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder, DbContext context)
        {
            base.OnModelCreating(modelBuilder, context);

            modelBuilder.Entity<MappedCustomer>(e =>
            {
                e.Property(c => c.CompanyName2).Metadata.SetColumnName("CompanyName");
                e.Metadata.SetTableName("Customers");
            });
        }
    }
}