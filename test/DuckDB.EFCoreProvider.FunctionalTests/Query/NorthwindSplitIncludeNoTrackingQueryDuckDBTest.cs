using Microsoft.EntityFrameworkCore.TestUtilities;

namespace Microsoft.EntityFrameworkCore.Query;

public class NorthwindSplitIncludeNoTrackingQueryDuckDBTest : NorthwindSplitIncludeNoTrackingQueryTestBase<NorthwindQueryDuckDBFixture<NoopModelCustomizer>>
{
    public NorthwindSplitIncludeNoTrackingQueryDuckDBTest(
        NorthwindQueryDuckDBFixture<NoopModelCustomizer> fixture,
        ITestOutputHelper testOutputHelper)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(testOutputHelper);
    }

    public override async Task Include_collection_with_cross_apply_with_filter(bool async)
    {
        await base.Include_collection_with_cross_apply_with_filter(async);

        // Both commands order the lateral page by the order key, so they choose the same five orders (dotnet/efcore#39206).
        AssertSql(
            """
SELECT c."CustomerID", c."Address", c."City", c."CompanyName", c."ContactName", c."ContactTitle", c."Country", c."Fax", c."Phone", c."PostalCode", c."Region", o0."OrderID"
FROM "Customers" AS c
CROSS JOIN LATERAL (
    SELECT o."OrderID"
    FROM "Orders" AS o
    WHERE o."CustomerID" = c."CustomerID"
    ORDER BY c."CustomerID" NULLS FIRST, o."OrderID" NULLS FIRST
    LIMIT 5
) AS o0
WHERE starts_with(c."CustomerID", 'F')
ORDER BY c."CustomerID" NULLS FIRST, o0."OrderID" NULLS FIRST
""",
            //
            """
SELECT o1."OrderID", o1."CustomerID", o1."EmployeeID", o1."OrderDate", c."CustomerID", o0."OrderID"
FROM "Customers" AS c
CROSS JOIN LATERAL (
    SELECT o."OrderID"
    FROM "Orders" AS o
    WHERE o."CustomerID" = c."CustomerID"
    ORDER BY c."CustomerID" NULLS FIRST, o."OrderID" NULLS FIRST
    LIMIT 5
) AS o0
INNER JOIN "Orders" AS o1 ON c."CustomerID" = o1."CustomerID"
WHERE starts_with(c."CustomerID", 'F')
ORDER BY c."CustomerID" NULLS FIRST, o0."OrderID" NULLS FIRST
""");
    }

    private void AssertSql(params string[] expected)
        => Fixture.TestSqlLoggerFactory.AssertBaseline(expected);
}