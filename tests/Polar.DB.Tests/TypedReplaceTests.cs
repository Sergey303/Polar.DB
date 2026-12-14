using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedReplaceTests
{
    private sealed record Row(int Id, string Name, int Value);
    private static DbSet<Row> Open(string path) => new(path, o => o.UseKey(x => x.Id)
        .UseIndex("value", x => x.Value).UseIndex("name", x => x.Name)
        .UseExternalKey(x => x.Name)
        .UseCompoundIndex("order", i => i.By(x => x.Value).ThenBy(x => x.Id)));
    private static string NewPath() => Path.Combine(Path.GetTempPath(),"PolarReplace",Guid.NewGuid().ToString("N"));

    [Fact]
    public void RepeatedReplacementSuppressesOldPostingsAndInvalidatesPreparedSelection()
    {
        string path = NewPath();
        try
        {
            using var db = Open(path);
            db.AddRange(new[] {new Row(1,"old",10),new Row(2,"same",20),new Row(3,"same",30)});
            var index = db.Index("value");
            var prepared = index.All().Prepare();
            Assert.Single(db.Find(x => x.Name,"old"));
            db.Replace(new Row(1,"new",40));
            Assert.Throws<InvalidOperationException>(() => prepared.Count());
            Assert.Empty(index.Equal(10).Page(0,10));
            Assert.Empty(db.Find(x => x.Name,"old"));
            Assert.Equal(new Row(1,"new",40),Assert.Single(db.Find(x => x.Name,"new")));
            db.Replace(new Row(1,"final",15));
            db.Replace(new Row(2,"changed",20)); // unchanged indexed value
            Assert.Equal(new[] {1,2,3},index.All().Page(0,10).Select(x => x.Id));
            Assert.Equal("changed",Assert.Single(index.Equal(20).Page(0,10)).Name);
            Assert.Empty(index.Equal(40).Page(0,10));
            Assert.Equal(3,db.Count);
            Assert.Equal(3,db.All().Count);
            Assert.Equal(3L,db.Query().Count());
            Assert.Equal(new Row(1,"final",15),db.GetByKey(1));
            var diag = index.Diagnostics();
            Assert.Equal(3,diag.StaticRows);
            Assert.Equal(2,diag.RemovedStaticRows);
            Assert.Equal(2,diag.DynamicRows);
            Assert.Equal(1L,diag.StaticBuilds);
            var unchanged = index.All().Prepare();
            Assert.Throws<KeyNotFoundException>(() => db.Replace(new Row(99,"missing",0)));
            Assert.Throws<InvalidOperationException>(() => db.Append(new Row(1,"duplicate",0)));
            Assert.Equal(3L,unchanged.Count());
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void VersionedCheckpointReplaysOnlyLiveTailAndReopensAfterConsolidation()
    {
        string path = NewPath();
        try
        {
            using (var db = Open(path))
            {
                db.AddRange(new[] {new Row(1,"a",10),new Row(2,"b",20),new Row(3,"c",30)});
                db.Index("order").Checkpoint();
                db.Replace(new Row(1,"d",50));
                db.Replace(new Row(1,"e",60));
                db.Append(new Row(4,"f",40));
                db.Replace(new Row(4,"g",5));
            }
            using (var db = Open(path))
            {
                var index = db.Index("order");
                Assert.Equal(new[] {4,2,3,1},index.All().Page(0,10).Select(x => x.Id));
                Assert.Equal(4,db.Count);
                var diag = index.Diagnostics();
                Assert.Equal(1L,diag.CheckpointLoads);
                Assert.Equal(0L,diag.StaticBuilds);
                Assert.Equal(4L,diag.ReplayedRows);
                Assert.Equal(1,diag.RemovedStaticRows);
                Assert.Equal(2,diag.DynamicRows);
                index.Checkpoint();
                db.Replace(new Row(2,"h",80));
            }
            using var final = Open(path);
            var finalIndex = final.Index("order");
            Assert.Equal(new[] {4,3,1,2},finalIndex.All().Page(0,10).Select(x => x.Id));
            Assert.Equal(1L,finalIndex.Diagnostics().CheckpointLoads);
            Assert.Equal(1L,finalIndex.Diagnostics().ReplayedRows);
            Assert.Equal(4,final.Count);
            Assert.Empty(final.Index("name").Equal("b").Page(0,10));
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void SparseReplacementsAndDeepPagesMatchReferenceWithoutFullStaticCopy()
    {
        string path = NewPath();
        const int n = 100_000;
        var rows = Enumerable.Range(0,n).Select(i => new Row(i,"n",i*2)).ToArray();
        try
        {
            using var db = Open(path);
            db.AddRange(rows);
            var index = db.Index("order");
            Assert.Equal(n,index.Diagnostics().StaticRows);
            var random = new Random(1214);
            for (int round = 0; round < 10; round++)
            {
                for (int j = 0; j < 10; j++)
                {
                    int id = random.Next(n);
                    var next = new Row(id,"r",random.Next(-100,2*n));
                    rows[id] = next;
                    db.Replace(next);
                }
                long before = GC.GetAllocatedBytesForCurrentThread();
                var actual = index.All().PageWithTotal(50_000,40);
                Assert.True(GC.GetAllocatedBytesForCurrentThread()-before < 512_000);
                Assert.Equal(rows.OrderBy(x => x.Value).ThenBy(x => x.Id).Skip(50_000).Take(40),actual.Items);
                Assert.Equal(n,actual.Total);
                Assert.Equal(1L,index.Diagnostics().StaticBuilds);
                Assert.Equal(index.Diagnostics().DynamicRows,index.Diagnostics().RemovedStaticRows);
            }
        }
        finally { Directory.Delete(path,true); }
    }
}
