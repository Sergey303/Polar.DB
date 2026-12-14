using Polar.DB.Typed;
using Polar.DB.Typed.Schema;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDeletionTests
{
    private sealed record Row(int Id, string Name, int Value);
    private static string NewPath() => Path.Combine(Path.GetTempPath(),"PolarDelete",Guid.NewGuid().ToString("N"));
    private static DbSet<Row> Open(string path, bool deletion = true) => new(path, o =>
    {
        o.UseKey(x=>x.Id).UseExternalKey(x=>x.Name).UseIndex("name",x=>x.Name)
            .UseCompoundIndex("order",i=>i.By(x=>x.Value).ThenBy(x=>x.Id));
        if (deletion) o.EnableDeletion();
    });

    [Fact]
    public void DeleteAndReinsertAcrossAllReadPaths()
    {
        string path = NewPath();
        try
        {
            using var db = Open(path);
            db.AddRange(new[] { new Row(1,"a",10), new Row(2,"a",20),new Row(3,"c",30) });
            var order = db.Index("order");
            var prepared = order.All().Prepare();
            Assert.Equal(2,db.Find(x=>x.Name,"a").Count);
            Assert.True(db.Delete(1));
            Assert.Throws<InvalidOperationException>(()=>prepared.Count());
            Assert.False(db.ContainsKey(1));
            Assert.False(db.TryGetByKey(1,out _));
            Assert.Throws<KeyNotFoundException>(()=>db.GetByKey(1));
            Assert.Throws<KeyNotFoundException>(()=>db.Replace(new Row(1,"x",10)));
            Assert.Equal(2,db.Count);
            Assert.Equal(2,db.All().Count);
            Assert.Equal(2L,db.Query().Count());
            Assert.Equal(2,Assert.Single(db.Find(x=>x.Name,"a")).Id);
            Assert.Equal(2,Assert.Single(db.Index("name").Equal("a").Page(0,10)).Id);
            Assert.Empty(order.Equal(10).Page(0,10));
            var stillValid = order.All().Prepare();
            Assert.False(db.Delete(1));
            Assert.Equal(2L,stillValid.Count());
            db.Append(new Row(1,"new",5));
            Assert.Equal(new[]{1,2,3},order.All().Page(0,10).Select(x=>x.Id));
            Assert.True(db.Delete(1)); // deleting a dynamic posting
            Assert.Equal(1,order.Diagnostics().RemovedStaticRows);
            Assert.Equal(0,order.Diagnostics().DynamicRows);
            Assert.Equal(2,db.Count);
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void CheckpointReplayAndAllDeletedTable()
    {
        string path = NewPath();
        try
        {
            using (var db=Open(path))
            {
                db.AddRange(new[]{new Row(1,"a",1),new Row(2,"b",2)});
                db.Index("order").Checkpoint();
                db.Delete(1);
                db.Replace(new Row(2,"new",3));
                db.Append(new Row(3,"c",4));
                db.Delete(3);
            }
            using (var db=Open(path))
            {
                var index=db.Index("order");
                Assert.Equal(new Row(2,"new",3),Assert.Single(index.All().Page(0,10)));
                Assert.Equal(1L,index.Diagnostics().CheckpointLoads);
                Assert.Equal(2,index.Diagnostics().RemovedStaticRows);
                Assert.Equal(4L,index.Diagnostics().ReplayedRows);
                Assert.Equal(1,db.Count);
                Assert.False(db.ContainsKey(1));
                Assert.False(db.ContainsKey(3));
                db.Delete(2);
                index.Checkpoint();
                Assert.Empty(index.All().Page(0,10));
            }
            using (var db=Open(path))
            {
                Assert.Equal(0,db.Count);
                Assert.Empty(db.All());
                Assert.Equal(0L,db.Index("order").All().Count());
                Assert.Equal(1L,db.Index("order").Diagnostics().CheckpointLoads);
                db.Append(new Row(1,"reborn",11));
                Assert.Equal(1,db.Count);
            }
            using var final=Open(path);
            Assert.Equal(new Row(1,"reborn",11),Assert.Single(final.Index("order").All().Page(0,10)));
            Assert.Equal(1L,final.Index("order").Diagnostics().CheckpointLoads);
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void ExplicitLayoutRejectsLegacyAndViceVersaWithoutChangingData()
    {
        string legacy=NewPath(), modern=NewPath();
        try
        {
            using(var db=Open(legacy,false))
            {
                db.Append(new Row(1,"a",1));
                Assert.Throws<NotSupportedException>(()=>db.Delete(1));
            }
            string legacyFile=Directory.GetFiles(legacy,"data-00.bin",SearchOption.AllDirectories).Single();
            byte[] before=File.ReadAllBytes(legacyFile);
            Assert.Throws<SchemeCompatibilityException>(()=>Open(legacy,true));
            Assert.Equal(before,File.ReadAllBytes(legacyFile));
            using(var db=Open(modern))
            {
                db.Append(new Row(1,"a",1)); db.Delete(1);
            }
            string modernFile=Directory.GetFiles(modern,"data-00.bin",SearchOption.AllDirectories).Single();
            before=File.ReadAllBytes(modernFile);
            Assert.Throws<SchemeCompatibilityException>(()=>Open(modern,false));
            Assert.Equal(before,File.ReadAllBytes(modernFile));
        }
        finally { Directory.Delete(legacy,true); Directory.Delete(modern,true); }
    }
}
