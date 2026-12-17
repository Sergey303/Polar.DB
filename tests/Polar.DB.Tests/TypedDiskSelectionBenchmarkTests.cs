using System.Diagnostics;
using Polar.DB.Typed;
using Polar.DB.Typed.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedDiskSelectionBenchmarkTests
{
    private readonly ITestOutputHelper output;
    public TypedDiskSelectionBenchmarkTests(ITestOutputHelper output) => this.output = output;
    private sealed record Row(int Id, int Score);

    [Fact]
    public void CompareOrderStrategies()
    {
        if (Environment.GetEnvironmentVariable("POLAR_DISK_SELECTION_BENCH") != "1") return;
        const int n = 50000;
        foreach (bool disk in new[] { false, true })
        {
            string root = Path.Combine(Path.GetTempPath(), "PolarDiskOrderBench", Guid.NewGuid().ToString("N"));
            string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
            try
            {
                using var db = new DbSet<Row>(Path.Combine(root, "db"), o =>
                {
                    if (disk) o.UseDiskBackedQueryIndexes();
                    o.UseKey(x => x.Id).UseIndex("id", x => x.Id)
                        .UseCompoundIndex("score", i => i.By(x => x.Score).ThenBy(x => x.Id));
                });
                db.AddRange(Enumerable.Range(0, n).Select(i => new Row(i, (int)(i * 7919L % n))));
                db.Index("score").Checkpoint();
                db.Index("id").Checkpoint();
                db.ExecuteQuery(() =>
                {
                    var order = db.QueryIndexByName("score").Snapshot();
                    foreach (int count in new[] { 100, 6250, 25000, 45000 })
                    {
                        var selection = db.Index("id").Between(0, count - 1);
                        long? checksum = null;
                        for (int round = -1; round < 3; round++)
                        {
                            foreach (bool scan in new[] { round % 2 == 0, round % 2 != 0 })
                            {
                                using var scope = new OffsetSpillScope(scratch, default);
                                var source = selection.Evaluate();
                                long alloc = GC.GetAllocatedBytesForCurrentThread();
                                var clock = Stopwatch.StartNew();
                                var result = scope.Order(source, order, scan);
                                double ms = clock.Elapsed.TotalMilliseconds;
                                long allocated = GC.GetAllocatedBytesForCurrentThread() - alloc;
                                long sum = 0;
                                foreach (long offset in result.Offsets()) sum = unchecked(sum * 31 + offset);
                                Assert.Equal(count, result.Count);
                                if (checksum == null) checksum = sum;
                                else Assert.Equal(checksum.Value, sum);
                                if (round >= 0)
                                    output.WriteLine(FormattableString.Invariant(
                                        $"disk={disk} rows={count} scan={scan} round={round} ms={ms:F2} allocated_mib={allocated/1048576.0:F2} peak_offset_bytes={scope.PeakOffsetBytes} checksum={sum}"));
                            }
                        }
                    }
                    return true;
                });
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
