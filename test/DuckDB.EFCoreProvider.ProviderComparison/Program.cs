using DuckDB.EFCoreProvider.Extensions;
using DuckDB.EFCoreProvider.ProviderComparison;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;

// Usage: <directory> <workload | idle | check | seed | cold> [warm-up seconds]
//
// Keep the workloads, table shape and timing loop identical to blood/src/main.blood. Output lines:
//   engine,<version>,<threads>
//   sample,<workload>,<nanoseconds per operation>,<result>,<managed bytes allocated per operation>
//   check,<name>,<row count and data checksum>
const int RowCount = 100_000;
const int SaveCount = 1_000;
const int UpsertCount = 10_000;
const int SampleCount = 10;
const int LookupsPerSample = 200;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: <directory> <workload | idle | check | seed | cold> [warm-up seconds]");
    return 2;
}

var workload = args[1];
var warmupSeconds = args.Length > 2 ? int.Parse(args[2]) : 1;

if (workload == "cold")
{
    using var cold = new ComparisonContext(Path.Combine(args[0], "cold.db"), batching: false);
    var coldId = 4242;
    Console.WriteLine("cold," + cold.Rows.AsNoTracking().Where(r => r.Id == coldId).ToList()[0].Name);
    return 0;
}

var dbPath = Path.Combine(args[0], workload == "seed" ? "cold.db" : "ef.db");
using var context = new ComparisonContext(dbPath, batching: false);
context.Database.OpenConnection();
if (workload == "seed")
{
    Reset(RowCount);
    return 0;
}

using var batchingContext = new ComparisonContext(dbPath, batching: true);
batchingContext.Database.OpenConnection();
Console.WriteLine($"engine,{Scalar("SELECT version() AS \"Value\"")},{Scalar("SELECT current_setting('threads')::VARCHAR AS \"Value\"")}");

// Only the data that the selected workload needs is built, so that peak memory belongs to that workload.
List<Row> tracked = [];
var next = 0;
var increment = 0.0;
switch (workload)
{
    case "idle":
        break;

    case "check":
        Check();
        break;

    case "bulk_insert":
        var bulkRows = Build(1, RowCount);
        Measure(1, () => Reset(0), () => context.BulkInsert(bulkRows));
        break;

    case "bulk_insert_with_build":
        Measure(1, () => Reset(0), () => context.BulkInsert(Build(1, RowCount)));
        break;

    case "save_insert":
        MeasureSaveInsert(context);
        break;

    case "save_insert_batched":
        MeasureSaveInsert(batchingContext);
        break;

    case "save_update":
        MeasureSaveUpdate(context);
        break;

    case "save_update_batched":
        MeasureSaveUpdate(batchingContext);
        break;

    case "read":
        Reset(RowCount);
        Measure(1, null, () => context.Rows.AsNoTracking().ToList().Count);
        break;

    case "filtered_read":
        Reset(RowCount);
        var minimum = 75_000.0;
        Measure(1, null, () => context.Rows.AsNoTracking().Where(r => r.Active && r.Value > minimum).ToList().Count);
        break;

    case "point_lookup":
        Reset(RowCount);
        Measure(LookupsPerSample, null, () =>
        {
            var found = 0;
            for (var i = 0; i < LookupsPerSample; i++)
            {
                var id = (int)(next++ * 7919L % RowCount) + 1;
                found += context.Rows.AsNoTracking().Where(r => r.Id == id).ToList().Count;
            }

            return found;
        });
        break;

    case "upsert":
        var upsertRows = UpsertRows();
        Measure(1, () => Reset(RowCount), () => context.Upsert(upsertRows));
        break;

    case "group_by":
        Execute("""
            CREATE TABLE facts AS
            SELECT i::INTEGER AS "Id", (i % 100)::INTEGER AS "Grp", (i % 1000) * 0.25::DOUBLE AS "Amount"
            FROM range(2000000) t(i)
            """);
        Measure(1, null, () => context.Facts
            .GroupBy(f => f.Grp)
            .Select(g => new { g.Key, Count = g.LongCount(), Sum = g.Sum(f => f.Amount), Average = g.Average(f => f.Amount) })
            .OrderBy(g => g.Key)
            .ToList().Count);
        break;

    default:
        Console.Error.WriteLine($"Unknown workload '{workload}'.");
        return 2;
}

return 0;

void MeasureSaveInsert(ComparisonContext target)
{
    var rows = Build(1, SaveCount);
    Measure(
        1,
        () =>
        {
            Reset(0);
            target.ChangeTracker.Clear();
        },
        () =>
        {
            target.AddRange(rows);
            return target.SaveChanges();
        });
}

void MeasureSaveUpdate(ComparisonContext target)
    => Measure(
        1,
        () =>
        {
            Reset(SaveCount);
            target.ChangeTracker.Clear();
            tracked = target.Rows.OrderBy(r => r.Id).ToList();
            increment++;
        },
        () =>
        {
            foreach (var row in tracked)
            {
                row.Value += increment;
            }

            return target.SaveChanges();
        });

// The warm-up must outlast tiered JIT compilation. Preparation, checkpoints and counters are not timed.
void Measure(int operations, Action? prepare, Func<int> operation)
{
    var spent = TimeSpan.Zero;
    for (var i = 0; i < 3 || spent.TotalSeconds < warmupSeconds; i++)
    {
        prepare?.Invoke();
        var started = Stopwatch.GetTimestamp();
        operation();
        spent += Stopwatch.GetElapsedTime(started);
    }

    for (var i = 0; i < SampleCount; i++)
    {
        prepare?.Invoke();
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        var result = operation();
        var elapsed = Stopwatch.GetElapsedTime(started);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        Console.WriteLine($"sample,{workload},{(long)elapsed.TotalNanoseconds / operations},{result},{allocated / operations}");
    }
}

void Check()
{
    Reset(RowCount);
    context.Upsert(UpsertRows());
    CheckTable("upsert");

    Reset(0);
    context.BulkInsert(Build(1, RowCount));
    CheckTable("bulk_insert");

    foreach (var (name, target) in new[] { ("save", context), ("save_batched", batchingContext) })
    {
        Reset(0);
        target.AddRange(Build(1, SaveCount));
        target.SaveChanges();
        CheckTable(name + "_insert");

        foreach (var row in target.Rows.Local)
        {
            row.Value += 1;
        }

        target.SaveChanges();
        CheckTable(name + "_update");
    }

    Reset(RowCount);
    var rows = context.Rows.AsNoTracking().ToList();
    Console.WriteLine(
        $"check,read,{rows.Count}/{rows.Sum(r => (long)r.Id)}/{rows.Sum(r => r.Name.Length)}/{rows.Sum(r => (long)(r.Value * 2))}/{rows.Count(r => r.Active)}");
}

void CheckTable(string name)
    => Console.WriteLine($"check,{name},{Scalar("""
        SELECT count(*) || '/' || sum(hash("Id", "Name", "Value", "Active")) AS "Value" FROM rows
        """)}");

void Reset(int count)
{
    Execute("DROP TABLE IF EXISTS rows");
    Execute("""
        CREATE TABLE rows (
            "Id" INTEGER PRIMARY KEY, "Name" VARCHAR NOT NULL, "Value" DOUBLE NOT NULL, "Active" BOOLEAN NOT NULL)
        """);
    if (count > 0)
    {
        Execute($"INSERT INTO rows SELECT i::INTEGER, 'row-' || i, i * 1.5, i % 2 = 0 FROM range(1, {count + 1}) t(i)");
    }

    Execute("CHECKPOINT");
}

void Execute(string sql) => context.Database.ExecuteSqlRaw(sql);

string Scalar(string sql) => context.Database.SqlQueryRaw<string>(sql).Single();

// Half of these rows exist in the target table and half are new.
static List<Row> UpsertRows()
{
    var rows = Build(RowCount - (UpsertCount / 2) + 1, UpsertCount);
    rows.ForEach(r => r.Value += 1);
    return rows;
}

static List<Row> Build(int from, int count)
{
    var rows = new List<Row>(count);
    for (var i = from; i < from + count; i++)
    {
        rows.Add(new Row { Id = i, Name = "row-" + i, Value = i * 1.5, Active = i % 2 == 0 });
    }

    return rows;
}