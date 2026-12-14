using System.Diagnostics;
using Polar.DB.Typed;

namespace GetStarted.TypedDbSet;

internal static partial class Program
{
    private sealed record SparseRow(int Id, int Value);

    private static void RunSparseDelta()
    {
        const int n = 1_000_000;
        const int k = 40;
        string path = Path.Combine(Path.GetTempPath(), "PolarSparseExample", Guid.NewGuid().ToString("N"));
        try
        {
            using var db = new DbSet<SparseRow>(path, o => o.UseKey(x => x.Id).UseIndex("value", x => x.Value));
            var watch = Stopwatch.StartNew();
            for (int start = 0; start < n; start += 10_000)
                db.AddRange(Enumerable.Range(start, 10_000).Select(i => new SparseRow(i, i * 2)));
            Console.WriteLine($"base append: {watch.Elapsed.TotalMilliseconds:F1} ms");
            var index = db.Index("value");
            watch.Restart();
            Require(index.Diagnostics().StaticRows == n, "static rows");
            Console.WriteLine($"cold index build: {watch.Elapsed.TotalMilliseconds:F1} ms");
            _ = index.All().Page(0, k);
            int additions = 0;
            foreach (int batch in new[] { 1, 9, 90, 900 })
            {
                db.AddRange(Enumerable.Range(additions, batch).Select(i => new SparseRow(n + i, i * 2 + 1)));
                additions += batch;
                long alloc = GC.GetAllocatedBytesForCurrentThread();
                watch.Restart();
                var first = index.All().PageWithTotal(n / 2, k);
                double firstMs = watch.Elapsed.TotalMilliseconds;
                long firstBytes = GC.GetAllocatedBytesForCurrentThread() - alloc;
                Require(first.Total == n + additions, "total");
                Check(first.Items, n / 2, additions);
                Require(firstBytes < 1_000_000, "post-write allocation budget");
                var state = index.Diagnostics();
                Require(state.StaticRows == n && state.DynamicRows == additions && state.StaticBuilds == 1, "sparse state");
                foreach (int offset in new[] { 0, 10_000, 500_000, n + additions - k })
                {
                    var times = new double[20];
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    for (int j = 0; j < times.Length; j++)
                    {
                        long started = Stopwatch.GetTimestamp();
                        var page = index.All().Page(offset, k);
                        times[j] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        Check(page, offset, additions);
                    }
                    Array.Sort(times);
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Console.WriteLine($"D={additions}, offset={offset}, first_ms={firstMs:F3}, first_bytes={firstBytes}, warm_p50_ms={times[9]:F3}, warm_p95_ms={times[18]:F3}, warm_avg_bytes={allocated / times.Length}");
                }
                Require(index.Diagnostics() == state, "warm snapshot reuse");
            }
            Console.WriteLine("PASS: one million static rows, sparse delta pages and counts");
        }
        finally { Directory.Delete(path, true); }

        void Check(IReadOnlyList<SparseRow> page, int offset, int delta)
        {
            Require(page.Count == k, "page length");
            for (int i = 0; i < k; i++)
            {
                int rank = offset + i;
                int expected = rank < 2 * delta
                    ? (rank % 2 == 0 ? rank / 2 : n + rank / 2)
                    : rank - delta;
                Require(page[i].Id == expected, $"rank {rank}");
            }
        }
        static void Require(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }
    }
}
