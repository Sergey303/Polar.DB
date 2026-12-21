using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedDiskGroupTests
{
    private readonly ITestOutputHelper output;
    public TypedDiskGroupTests(ITestOutputHelper output) => this.output = output;
    private sealed record Row(int Id, string Category, int Score, long Value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScalarGroupsMatchMemoryAndReleaseFiles(bool disk)
    {
        string root = Path.Combine(Path.GetTempPath(), "PolarDiskGroup-" + Guid.NewGuid().ToString("N"));
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var db = new DbSet<Row>(Path.Combine(root, "db"), o =>
            {
                if (disk) o.UseDiskBackedQueryIndexes();
                o.EnableDeletion().UseKey(x => x.Id).UseIndex("score", x => x.Score)
                    .UseCompoundIndex("cover", i => i.By(x => x.Category).ThenBy(x => x.Score)
                        .ThenBy(x => x.Value).ThenBy(x => x.Id));
            });
            db.AddRange(Enumerable.Range(0, 20000).Reverse().Select(i =>
                new Row(i, new[] { "", "а", "А", "a", "Z", new string('ж', 200) }[i % 6], i % 13, i % 11)));
            db.Index("cover").Checkpoint();
            db.Replace(new Row(3, "а", 4, 12));
            db.Delete(4);
            var first = db.Index("score").Between(1, 10);
            var composed = first.Union(db.Index("score").Equal(12)).Except(db.Index("score").Equal(8));
            foreach (var selection in new[] { db.Index("cover").All(), composed, db.Index("score").Equal(99) })
            foreach (bool descending in new[] { false, true })
            {
                var view = selection.View().OrderBy(x => x.Score, true).OrderBy(x => x.Value);
                var expected = view.GroupBy(x => x.Category, descending);
                using (var actual = view.GroupByDiskBacked(x => x.Category, descending, scratch))
                {
                    Assert.Equal(expected.DistinctCount, actual.DistinctCount);
                    Assert.Equal(expected.OccurrenceCount, actual.OccurrenceCount);
                    Assert.Equal(expected.Groups().Count, actual.GroupCount);
                    Assert.Equal(expected.Groups(), actual.Groups(0, 20));
                    Assert.Equal(expected.Page(0, 20000).Items, actual.Page(0, 20000).Items);
                    Assert.Equal(expected.Page(2999, 77).Items, actual.Page(2999, 77).Items);
                    foreach (int size in new[] { 5, 10, 25, 50, 100 })
                    {
                        Assert.Equal(expected.Groups().Skip(5).Take(size), actual.Groups(5, size));
                        Assert.Equal(expected.Page(5120, size).Items, actual.Page(5120, size).Items);
                        foreach (var group in expected.Groups())
                            Assert.Equal(expected.Page(group.Key, 5, size), actual.Page(group.Key, 5, size));
                    }
                    foreach (var g in expected.Groups())
                        Assert.Equal(expected.Page(g.Key, 10, 33), actual.Page(g.Key, 10, 33));
                    Assert.Empty(actual.Groups(long.MaxValue, 5));
                    Assert.Empty(actual.Page(GroupKey<string>.Present("absent"), 0, 5));
                    Assert.Empty(actual.Page(GroupKey<string>.Missing, 0, 5));
                    Assert.Empty(actual.Page(long.MaxValue, 5).Items);
                    Assert.Throws<ArgumentOutOfRangeException>(() => actual.Groups(-1, 1));
                    Assert.Throws<ArgumentOutOfRangeException>(() => actual.Page(0, -1));
                }
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
            var plain = first.View();
            Assert.Throws<InvalidOperationException>(() => plain.GroupByDiskBacked(x => x.Category, scratchDirectory: scratch, maxRows: 2));
            Assert.Throws<InvalidOperationException>(() => plain.GroupByDiskBacked(x => x.Category, scratchDirectory: scratch, maxWork: 13000));
            Assert.Throws<OperationCanceledException>(() => plain.GroupByDiskBacked(x => x.Category, scratchDirectory: scratch, cancellation: new(true)));
            var related = plain.OrderByRelated(x => x.Id, first, x => x.Id, x => x.Score, RelatedReduction.Min);
            using (var group = related.GroupByDiskBacked(x => x.Category, scratchDirectory: scratch))
                Assert.Equal(related.GroupBy(x => x.Category).Page(0, 50).Items, group.Page(0, 50).Items);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            using var stale = plain.GroupByDiskBacked(x => x.Category, scratchDirectory: scratch);
            db.Append(new Row(20000, "а", 5, 0));
            Assert.Throws<InvalidOperationException>(() => stale.Groups(0, 1));
            stale.Dispose();
            stale.Dispose();
            Assert.Throws<ObjectDisposedException>(() => stale.Page(0, 1));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void HighCardinalityCatalogAndDeepPages()
    {
        bool scale = Environment.GetEnvironmentVariable("POLAR_DISK_GROUP_SCALE") == "1";
        int n = scale ? 1000000 : 80000;
        string basePath = Environment.GetEnvironmentVariable("POLAR_DISK_GROUP_ROOT") ?? Path.GetTempPath();
        string root = Path.Combine(basePath, "PolarDiskGroupScale-" + Guid.NewGuid().ToString("N"));
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var db = new DbSet<Row>(Path.Combine(root, "db"), o => o.UseDiskBackedQueryIndexes()
                .UseKey(x => x.Id).UseCompoundIndex("cover", i => i.By(x => x.Value).ThenBy(x => x.Id)));
            for (int start = 0; start < n; start += 20000)
                db.AddRange(Enumerable.Range(start, Math.Min(20000, n - start))
                    .Select(i => new Row(i, "", 0, i / 2)));
            db.Index("cover").Checkpoint();
            var view = db.Index("cover").All().View();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            using (var groups = view.GroupByDiskBacked(x => x.Value, true, scratch))
            {
                double prepareMs = timer.Elapsed.TotalMilliseconds;
                long allocation = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Assert.Equal(n, groups.DistinctCount);
                Assert.Equal(n, groups.OccurrenceCount);
                Assert.Equal(n / 2, groups.GroupCount);
                Assert.Equal(24L * n + n / 2L, groups.ScratchBytes);
                timer.Restart();
                var page = groups.Page(n - 3, 3);
                double pageMs = timer.Elapsed.TotalMilliseconds;
                Assert.Equal(new[] { 3, 0, 1 }, page.Items.Select(x => x.Item.Id));
                Assert.Equal(new long[] { 1, 0 }, groups.Groups(n / 2 - 2, 2).Select(x => x.Key.Value));
                Assert.Equal(new[] { 0, 1 }, groups.Page(GroupKey<long>.Present(0), 0, 2).Select(x => x.Id));
                output.WriteLine(FormattableString.Invariant(
                    $"rows={n} groups={groups.GroupCount} prepare_ms={prepareMs:F2} page_ms={pageMs:F2} allocation_mib={allocation / 1048576.0:F2} bytes={groups.ScratchBytes}"));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(root, true); }
    }
}
