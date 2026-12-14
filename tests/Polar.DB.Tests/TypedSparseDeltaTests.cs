using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedSparseDeltaTests
{
    private sealed record Row(int Id, string Name, int Value, int Group);
    private static DbSet<Row> Open(string path) => new(path, o => o.UseKey(x => x.Id)
        .UseIndex("value", x => x.Value)
        .UseIndex("group", x => x.Group)
        .UseCompoundIndex("ordered", i => i.By(x => x.Group).ThenBy(x => x.Value, descending: true))
        .UseCompoundIndex("name", i => i.By(x => x.Name, descending: true).ThenBy(x => x.Id)));

    [Fact]
    public void RepeatedDeltasMatchReferenceAcrossBoundsAndOrders()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarSparse", Guid.NewGuid().ToString("N"));
        var random = new Random(19057);
        var rows = new List<Row>();
        try
        {
            using (var db = Open(path))
            {
                void Add(int count)
                {
                    var next = Enumerable.Range(rows.Count, count)
                        .Select(i => new Row(i, "n" + random.Next(0, 20), random.Next(-5, 6), random.Next(0, 3))).ToArray();
                    db.AddRange(next);
                    rows.AddRange(next);
                }
                // Empty static index must support later appends.
                Assert.Empty(db.Index("value").All().Page(0, 10));
                Add(90);
                Assert.Equal(90L, db.Index("ordered").All().Count());
                for (int round = 0; round < 12; round++)
                {
                    var before = db.Index("ordered").All().Prepare();
                    Add(round + 1);
                    Assert.Throws<InvalidOperationException>(() => before.Page(0, 1));
                    var expected = rows.OrderBy(r => r.Group).ThenByDescending(r => r.Value).ThenBy(r => r.Id).ToArray();
                    Assert.Equal(expected, db.Index("ordered").All().Page(0, rows.Count + 1));
                    foreach (int offset in new[] { 0, 1, rows.Count / 2, rows.Count - 1, rows.Count })
                        Assert.Equal(expected.Skip(offset).Take(7), db.Index("ordered").All().Page(offset, 7));
                    Assert.Equal(expected.Where(r => r.Group == 1 && r.Value == 0),
                        db.Index("ordered").Equal(1, 0).Page(0, rows.Count));
                    Assert.Equal(expected.Where(r => r.Group == 1 && r.Value > 0),
                        db.Index("ordered").Equal(1).Intersect(db.Index("value").GreaterThan(0)).Page(0, rows.Count));
                    Assert.Equal(rows.Where(r => r.Value > -2 && r.Value <= 2).OrderBy(r => r.Value).ThenBy(r => r.Id),
                        db.Index("value").Between(-2, 2, false, true).Page(0, rows.Count));
                    Assert.Equal(rows.Where(r => r.Name.StartsWith("n1", StringComparison.Ordinal))
                        .OrderByDescending(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Id),
                        db.Index("name").StartsWith("n1").Page(0, rows.Count));
                    Assert.Equal(expected.Where(r => r.Value == 1 || r.Value == 3),
                        db.Index("value").In(new[] { 1, 3, 1 }).OrderByIndex("ordered").Page(0, rows.Count));
                }
                Assert.Equal(90, db.Index("ordered").Diagnostics().StaticRows);
                Assert.Equal(rows.Count - 90, db.Index("ordered").Diagnostics().DynamicRows);
                Assert.Equal(1L, db.Index("ordered").Diagnostics().StaticBuilds);
                Assert.Equal(0, db.Index("value").Diagnostics().StaticRows);
            }
            using var reopened = Open(path);
            Assert.Equal(rows.OrderBy(r => r.Value).ThenBy(r => r.Id),
                reopened.Index("value").All().Page(0, rows.Count));
            Assert.Equal(rows.Count, reopened.Index("value").Diagnostics().StaticRows);
            Assert.Equal(0, reopened.Index("value").Diagnostics().DynamicRows);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void SparseAppendKeepsStaticArrayAndDeepPageAllocationBounded()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarSparse", Guid.NewGuid().ToString("N"));
        try
        {
            using var db = Open(path);
            const int n = 100_000;
            db.AddRange(Enumerable.Range(0, n).Select(i => new Row(i, "n", i * 2, i == n / 2 ? 1 : 0)));
            var index = db.Index("value");
            Assert.Equal(n, index.Diagnostics().StaticRows);
            Assert.Single(index.All().Page(n / 2, 1));
            Assert.Equal(1L, db.Index("group").Equal(1).Count());
            int additions = 0;
            foreach (int batch in new[] { 1, 9, 90, 900 })
            {
                db.AddRange(Enumerable.Range(additions, batch).Select(i => new Row(n + i, "n", i * 2 + 1, 0)));
                additions += batch;
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                var page = index.All().PageWithTotal(n / 2, 40);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                // Old implementation allocated a new N-reference array on first lookup.
                Assert.True(allocated < 512_000, $"Post-append query allocated {allocated:N0} bytes.");
                Assert.Equal(n + additions, page.Total);
                Assert.Equal(Enumerable.Range(n / 2 - additions, 40), page.Items.Select(r => r.Id));
                var diag = index.Diagnostics();
                Assert.Equal(n, diag.StaticRows);
                Assert.Equal(additions, diag.DynamicRows);
                Assert.Equal(1L, diag.StaticBuilds);
                Assert.Equal(page.Items, index.All().Page(n / 2, 40));
                Assert.Equal(diag, index.Diagnostics());
                long beforeSparse = GC.GetAllocatedBytesForCurrentThread();
                var rare = index.All().Intersect(db.Index("group").Equal(1)).Page(0, 40);
                var ordered = db.Index("group").Equal(1).OrderByIndex("value").Page(0, 40);
                Assert.True(GC.GetAllocatedBytesForCurrentThread() - beforeSparse < 512_000);
                Assert.Equal(n / 2, Assert.Single(rare).Id);
                Assert.Equal(rare, ordered);
                Assert.Empty(index.All().Page(n + additions, 1));
            }
            var prepared = index.All().Prepare();
            var expected = prepared.Page(n / 2, 40);
            index.Rebuild();
            Assert.Equal(n + additions, index.Diagnostics().StaticRows);
            Assert.Equal(0, index.Diagnostics().DynamicRows);
            Assert.Equal(expected, index.All().Page(n / 2, 40));
            Assert.Equal(expected, prepared.Page(n / 2, 40));
        }
        finally { Directory.Delete(path, true); }
    }
}
