using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedDiskRelatedScaleTests
{
    private readonly ITestOutputHelper output;
    public TypedDiskRelatedScaleTests(ITestOutputHelper output) => this.output = output;
    private sealed record Link(int Id, int Target);
    private sealed record Value(int Id, int Target, int Key);

    [Fact]
    public void HighCardinalityRelatedOrderAndMemberships()
    {
        if (Environment.GetEnvironmentVariable("POLAR_RELATED_SCALE") != "1") return;
        const int n = 100_000;
        string root = Directory.CreateTempSubdirectory("PolarRelatedScale-").FullName;
        string scratch = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("POLAR_RELATED_SCRATCH") ?? root,
            "related-scratch-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var timer = Stopwatch.StartNew();
            using var left = new DbSet<Link>(Path.Combine(root, "left"), o => o.UseDiskBackedQueryIndexes()
                .UseKey(x => x.Id).UseCompoundIndex("cover", i => i.By(x => x.Id).ThenBy(x => x.Target)));
            using var right = new DbSet<Value>(Path.Combine(root, "right"), o => o.UseDiskBackedQueryIndexes()
                .UseKey(x => x.Id).UseCompoundIndex("cover", i => i.By(x => x.Target).ThenBy(x => x.Key)));
            for (int start = 0; start < n; start += 10000)
            {
                left.AddRange(Enumerable.Range(start, 10000).Select(i => new Link(i, i)));
                right.AddRange(Enumerable.Range(start, 10000).Where(i => i % 5 != 0).SelectMany(i =>
                    new[] { new Value(i*3, i, i), new Value(i*3+1, i, i+n), new Value(i*3+2, i, i) }));
            }
            left.Index("cover").Checkpoint(); right.Index("cover").Checkpoint();
            var lhs = left.Index("cover").All(); var rhs = right.Index("cover").All();
            output.WriteLine(FormattableString.Invariant($"setup_ms={timer.Elapsed.TotalMilliseconds:F3} left={n} right={rhs.Count()}"));
            long startAllocation = GC.GetAllocatedBytesForCurrentThread();
            timer.Restart();
            using (var ordered = lhs.View().OrderByRelated(x => x.Target, rhs, x => x.Target, x => x.Key, RelatedReduction.Max).PrepareDiskBacked(scratch))
            {
                double prepare = timer.Elapsed.TotalMilliseconds;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - startAllocation;
                Assert.Equal(n, ordered.Count());
                timer.Restart();
                var page = ordered.Page(n-5,5);
                double pageMs = timer.Elapsed.TotalMilliseconds;
                Assert.Equal(Enumerable.Range(1,5).Reverse().Select(i=>n-i*5),page.Select(x=>x.Id));
                Assert.Equal(new[]{1,2,3,4,6},ordered.Page(0,5).Select(x=>x.Id));
                output.WriteLine(FormattableString.Invariant($"mode=related_order rows={n} prepare_ms={prepare:F3} deep_page_ms={pageMs:F3} alloc_mib={allocated/1048576.0:F2} final_bytes={ordered.Diagnostics().OffsetBytes}"));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            startAllocation = GC.GetAllocatedBytesForCurrentThread();
            timer.Restart();
            using (var groups = lhs.View().GroupByRelatedDiskBacked(x => x.Target, rhs, x => x.Target, x => x.Key, scratchDirectory: scratch))
            {
                double prepare = timer.Elapsed.TotalMilliseconds;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - startAllocation;
                Assert.Equal(n, groups.DistinctCount);
                Assert.Equal(n*18/10, groups.OccurrenceCount);
                Assert.Equal(n*16/10+1, groups.GroupCount);
                timer.Restart();
                var page = groups.Page(groups.OccurrenceCount-5,5);
                double pageMs = timer.Elapsed.TotalMilliseconds;
                Assert.Equal(Enumerable.Range(1,5).Reverse().Select(i=>n-i*5),page.Items.Select(x=>x.Item.Id));
                Assert.All(page.Items,x=>Assert.False(x.Key.HasValue));
                Assert.Equal(new[]{1,2,3,4,6},groups.Page(0,5).Items.Select(x=>x.Item.Id));
                Assert.Equal(20000, groups.Groups(groups.GroupCount-1,5).Single().Count);
                Assert.Equal(new[]{n-1},groups.Page(GroupKey<int>.Present(2*n-1),0,5).Select(x=>x.Id));
                output.WriteLine(FormattableString.Invariant($"mode=related_groups distinct={groups.DistinctCount} occurrences={groups.OccurrenceCount} groups={groups.GroupCount} prepare_ms={prepare:F3} deep_page_ms={pageMs:F3} alloc_mib={allocated/1048576.0:F2} final_bytes={groups.ScratchBytes}"));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch,true); Directory.Delete(root,true); }
    }
}
