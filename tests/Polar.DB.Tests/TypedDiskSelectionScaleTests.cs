using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedDiskSelectionScaleTests
{
    private readonly ITestOutputHelper output;
    public TypedDiskSelectionScaleTests(ITestOutputHelper output) => this.output = output;
    private sealed record Row(int Id, int Score);

    [Fact]
    public void MillionRowPreparedSelection()
    {
        if (Environment.GetEnvironmentVariable("POLAR_DISK_SELECTION_SCALE") != "1") return;
        const int n = 1000000, multiplier = 7919, inverse = 17679;
        string root = Path.Combine(Environment.GetEnvironmentVariable("POLAR_FIXED_DB_ROOT") ?? Path.GetTempPath(),
            "PolarSelectionScale-" + Guid.NewGuid().ToString("N"));
        string scratch = Directory.CreateDirectory(Path.Combine(
            Environment.GetEnvironmentVariable("POLAR_FIXED_SCRATCH_ROOT") ?? root,
            "PolarSelectionScratch-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var clock = Stopwatch.StartNew();
            using var db = new DbSet<Row>(Path.Combine(root, "db"), o => o.UseDiskBackedQueryIndexes()
                .UseKey(x => x.Id).UseIndex("id", x => x.Id).UseIndex("score", x => x.Score));
            for (int start = 0; start < n; start += 50000)
                db.AddRange(Enumerable.Range(start, 50000).Select(i => new Row(i, (int)(i * (long)multiplier % n))));
            db.Index("id").Checkpoint();
            db.Index("score").Checkpoint();
            Assert.True(db.Index("id").Diagnostics().FileBacked);
            Assert.True(db.Index("score").Diagnostics().FileBacked);
            double setupMs = clock.Elapsed.TotalMilliseconds;
            var query = db.Index("id").Between(0, 749999)
                .Except(db.Index("id").Between(250000, 499999)).OrderByIndex("score");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            long rss = process.WorkingSet64, peakRss = rss;
            using var stop = new CancellationTokenSource();
            var sampler = new Thread(() =>
            {
                using var sampled = Process.GetCurrentProcess();
                while (!stop.IsCancellationRequested)
                {
                    sampled.Refresh();
                    peakRss = Math.Max(peakRss, sampled.WorkingSet64);
                    Thread.Sleep(10);
                }
            }) { IsBackground = true };
            sampler.Start();
            long startAlloc = GC.GetAllocatedBytesForCurrentThread();
            clock.Restart();
            DiskPreparedSelection<Row> prepared;
            try { prepared = query.PrepareDiskBacked(scratch); }
            finally { stop.Cancel(); sampler.Join(); }
            double prepareMs = clock.Elapsed.TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - startAlloc;
            using (prepared)
            {
                Assert.Equal(500000, prepared.Count());
                var diag = prepared.Diagnostics();
                Assert.Equal("index-scan-merge", diag.OrderStrategy);
                Assert.Equal(4000000, diag.OffsetBytes);
                foreach (int start in new[] { 0, 250000, 499950 })
                {
                    var expected = Enumerable.Range(0, n).Select(score => new Row((int)(score * (long)inverse % n), score))
                        .Where(row => row.Id < 250000 || row.Id >= 500000 && row.Id < 750000).Skip(start).Take(50).ToArray();
                    clock.Restart();
                    var actual = prepared.Page(start, 50);
                    double pageMs = clock.Elapsed.TotalMilliseconds;
                    Assert.Equal(expected, actual);
                    output.WriteLine(FormattableString.Invariant($"page_start={start} page_ms={pageMs:F2}"));
                }
                output.WriteLine(FormattableString.Invariant(
                    $"rows={n} selected={prepared.Count()} setup_ms={setupMs:F2} prepare_ms={prepareMs:F2} allocated_mib={allocated/1048576.0:F2} sampled_rss_before_mib={rss/1048576.0:F2} sampled_rss_peak_mib={peakRss/1048576.0:F2} offset_bytes={diag.OffsetBytes} peak_offset_bytes={diag.PeakOffsetBytes}"));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, true); Directory.Delete(root, true); }
    }
}
