using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedJoinDifferentialTests
{
    private sealed record Link(int Id, int Source, Guid Target, int Date);
    private sealed record Value(int Id, Guid Resource, int Property, int Number);
    private static DbSet<Link> Links(string path) => new(path, o => o.UseKey(x => x.Id)
        .UseIndex("target", x => x.Target)
        .UseCompoundIndex("gallery", i => i.By(x => x.Source).ThenBy(x => x.Date).ThenBy(x => x.Id)));
    private static DbSet<Value> Values(string path) => new(path, o => o.UseKey(x => x.Id)
        .UseCompoundIndex("property", i => i.By(x => x.Property).ThenBy(x => x.Number).ThenBy(x => x.Resource)));
    private static Guid Key(int value) => new(value, 0, 0, new byte[8]);

    [Fact]
    public void ReferenceMatchesAcrossMultipleAppendRevisionsAndReopen()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarJoinDifferential", Guid.NewGuid().ToString("N"));
        var random = new Random(20261214);
        var links = new List<Link>();
        var values = new List<Value>();
        try
        {
            using (var left = Links(path))
            using (var right = Values(path))
            {
                for (int round = 0; round < 10; round++)
                {
                    var newLinks = Enumerable.Range(links.Count, 80)
                        .Select(i => new Link(i, random.Next(3), Key(random.Next(40)), random.Next(15))).ToArray();
                    var newValues = Enumerable.Range(values.Count, 20)
                        .Select(i => new Value(i, Key(random.Next(40)), random.Next(3), random.Next(5))).ToArray();
                    left.AddRange(newLinks); right.AddRange(newValues);
                    links.AddRange(newLinks); values.AddRange(newValues);
                    Check(left, right);
                }
            }
            using var reopenedLeft = Links(path);
            using var reopenedRight = Values(path);
            Check(reopenedLeft, reopenedRight);
        }
        finally { Directory.Delete(path, true); }

        void Check(DbSet<Link> left, DbSet<Value> right)
        {
            foreach (int source in Enumerable.Range(0, 3))
            foreach (int number in Enumerable.Range(0, 5))
            {
                var scope = left.Index("gallery").Equal(source);
                var selection = right.Index("property").Equal(1, number);
                var expectedKeys = values.Where(x => x.Property == 1 && x.Number == number)
                    .Select(x => x.Resource).ToHashSet();
                var expected = links.Where(x => x.Source == source).OrderBy(x => x.Date).ThenBy(x => x.Id).ToArray();
                var joined = scope.SemiJoin(x => x.Target, selection, x => x.Resource);
                var anti = scope.AntiJoin(x => x.Target, selection, x => x.Resource);
                Assert.Equal(expectedKeys.Order(), selection.ProjectKeys(x => x.Resource).Order());
                Assert.Equal(expected.Where(x => expectedKeys.Contains(x.Target)), joined.Page(0, 1000));
                Assert.Equal(expected.Where(x => !expectedKeys.Contains(x.Target)), anti.Page(0, 1000));
                Assert.Equal(expected.Length, joined.Count() + anti.Count());
            }
        }
    }

    [Fact]
    public void SparseJoinProbesWarmIndexWithoutMaterializingWholeLeftTable()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarJoinSparse", Guid.NewGuid().ToString("N"));
        try
        {
            using var left = Links(path);
            using var right = Values(path);
            const int n = 100_000;
            left.AddRange(Enumerable.Range(0,n).Select(i => new Link(i,1,Key(i),n-i)));
            right.AddRange(new[] { new Value(0,Key(1),1,10), new Value(1,Key(90000),1,10),
                new Value(2,Key(90000),1,10) });
            Assert.Equal(n, left.Index("target").Diagnostics().StaticRows);
            Assert.Equal(n, left.Index("gallery").Diagnostics().StaticRows);
            Assert.Equal(3, right.Index("property").Diagnostics().StaticRows);
            var plan = left.Index("gallery").All().SemiJoin(x => x.Target,
                right.Index("property").Equal(1,10), x => x.Resource);
            Assert.Equal(2L, plan.Count());
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var result = plan.PageWithTotal(0,40);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            Assert.True(allocated < 512_000, $"Sparse join allocated {allocated:N0} bytes.");
            Assert.Equal(2L,result.Total);
            Assert.Equal(new[] {90000,1},result.Items.Select(x => x.Id));
            var prepared = plan.Prepare();
            Assert.Equal(result.Items,prepared.Page(0,40));
            right.Append(new Value(3,Key(50000),1,10));
            Assert.Throws<InvalidOperationException>(() => prepared.Page(0,40));
            Assert.Equal(new[] {90000,50000,1},plan.Page(0,40).Select(x => x.Id));
            Assert.Equal(1L,left.Index("target").Diagnostics().StaticBuilds);
            Assert.Equal(1,right.Index("property").Diagnostics().DynamicRows);
        }
        finally { Directory.Delete(path,true); }
    }
}
