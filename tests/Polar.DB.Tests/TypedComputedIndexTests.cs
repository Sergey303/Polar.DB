using System.Globalization;
using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedComputedIndexTests
{
    private sealed record Row(int Id, string Kind, string Raw);
    private static string NewPath() => Path.Combine(Path.GetTempPath(),"PolarComputed",Guid.NewGuid().ToString("N"));
    private static long Number(Row row) => long.Parse(row.Raw,CultureInfo.InvariantCulture);
    private static DbSet<Row> Open(string path,string keyVersion="number-v1",string filterVersion="valid-v1",
        Func<Row,long>? compute=null,Func<Row,bool>? include=null) => new(path,o=>o.EnableDeletion().UseKey(x=>x.Id)
        .UseCompoundIndex("number",i=>i.Where(filterVersion,include??(r=>r.Kind=="n"&&long.TryParse(r.Raw,out _)))
            .By(x=>x.Kind).ThenByComputed("number",keyVersion,compute??Number).ThenBy(x=>x.Id))
        .UseCompoundIndex("descending",i=>i.Where("valid-v1",r=>r.Kind=="n"&&long.TryParse(r.Raw,out _))
            .By(x=>x.Kind).ThenByComputed("number","number-v1",Number,descending:true).ThenBy(x=>x.Id))
        .UseIndex("kind",x=>x.Kind).UseIndex("id",x=>x.Id));

    [Fact]
    public void PartialScopeAndCompoundRangesHaveExactMembershipAndCoveringKeys()
    {
        string path=NewPath();
        try
        {
            using var db=Open(path);
            db.AddRange(new[]{new Row(1,"n","1000"),new Row(2,"n","200"),new Row(3,"n","bad"),
                new Row(4,"text","7"),new Row(5,"n","0200"),new Row(6,"n","-5")});
            var index=db.Index("number");
            Assert.Equal(6L,db.Query().Count());
            Assert.Equal(5L,db.Query().Equal(x=>x.Kind,"n").Count());
            Assert.Equal(new[]{6,2,5,1},index.All().Page(0,10).Select(x=>x.Id));
            Assert.Equal(4L,index.All().Count());
            Assert.Equal(new[]{2,5},index.BetweenPrefix(new IComparable[]{"n"},200L,1000L,includeHigh:false).Page(0,10).Select(x=>x.Id));
            Assert.Equal(new[]{1},index.BetweenPrefix(new IComparable[]{"n"},200L,null,includeLow:false).Page(0,10).Select(x=>x.Id));
            Assert.Equal(new[]{6},index.BetweenPrefix(new IComparable[]{"n"},null,200L,includeHigh:false).Page(0,10).Select(x=>x.Id));
            Assert.Equal(new[]{1,2,5},db.Index("descending").BetweenPrefix(new IComparable[]{"n"},200L,1000L).Page(0,10).Select(x=>x.Id));
            Assert.Empty(index.BetweenPrefix(new IComparable[]{"text"},null,null).Page(0,10));
            var keys=index.Equal("n").ProjectIndexKeysWithDiagnostics<long>("number","number");
            Assert.Equal(new long[]{-5,200,1000},keys.Keys);
            Assert.Equal(4L,keys.IndexKeyReads);Assert.Equal(0L,keys.RawRowReads);
            var tuples=index.Equal("n").PageIndexKeys("number",1,2,"Id","number");
            Assert.Equal(4L,tuples.Total);
            Assert.Equal(new IComparable[]{2,200L},tuples.Items[0]);
            Assert.Equal(new IComparable[]{5,200L},tuples.Items[1]);
            Assert.Empty(index.Equal("n").PageIndexKeys("number",4,1,"Id").Items);

            var selected=index.All().Intersect(db.Index("id").In(new[]{1,3,5}));
            Assert.Equal(new long[]{200,1000},selected.ProjectIndexKeys<long>("number","number").Order());
            Assert.Throws<InvalidOperationException>(()=>db.Query().ProjectIndexKeys<long>("number","number"));
            Assert.Throws<InvalidOperationException>(()=>db.Query().OrderByIndex("number"));
            Assert.Throws<InvalidOperationException>(()=>index.All().Union(db.Index("id").Equal(3)).Page(0,10));
            Assert.Throws<ArgumentException>(()=>index.All().ProjectIndexKeys<int>("number","number"));
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void CheckpointReplaysEveryMembershipTransitionAndRetainsComputedKeys()
    {
        string path=NewPath();int evaluations=0;
        long Compute(Row r){evaluations++;return Number(r);}
        try
        {
            using(var db=Open(path,compute:Compute))
            {
                db.AddRange(new[]{new Row(1,"n","1"),new Row(2,"text","bad"),new Row(3,"n","3"),new Row(4,"n","4")});
                var index=db.Index("number");
                index.Checkpoint();
                db.Replace(new Row(1,"text","bad"));
                db.Replace(new Row(2,"n","22"));
                db.Replace(new Row(3,"n","33"));
                db.Delete(4);
                db.Append(new Row(5,"n","5"));
                db.Replace(new Row(5,"text","bad"));
                Assert.Equal(new[]{2,3},index.All().Page(0,10).Select(x=>x.Id));
                Assert.Equal(3,index.Diagnostics().RemovedStaticRows);
            }
            using(var db=Open(path,compute:Compute))
            {
                var index=db.Index("number");
                Assert.Equal(new[]{2,3},index.All().Page(0,10).Select(x=>x.Id));
                Assert.Equal(1L,index.Diagnostics().CheckpointLoads);
                Assert.Equal(6L,index.Diagnostics().ReplayedRows);
                Assert.Equal(0L,index.Diagnostics().StaticBuilds);
                index.Checkpoint();
            }
            evaluations=0;
            using(var db=Open(path,compute:Compute))
            {
                var index=db.Index("number");
                Assert.Equal(new long[]{22,33},index.All().ProjectIndexKeys<long>("number","number"));
                Assert.Equal(0,evaluations);
                Assert.Equal(1L,index.Diagnostics().CheckpointLoads);
                Assert.Equal(4,db.Count);
            }
            using(var db=Open(path,keyVersion:"number-v2",compute:r=>-Number(r)))
            {
                var index=db.Index("number");
                Assert.Equal(new long[]{-33,-22},index.All().ProjectIndexKeys<long>("number","number"));
                Assert.Equal(1L,index.Diagnostics().StaticBuilds);
                Assert.Equal(0L,index.Diagnostics().CheckpointLoads);
                index.Checkpoint();
            }
            using(var db=Open(path,keyVersion:"number-v2",filterVersion:"valid-v2",compute:r=>-Number(r),include:r=>false))
            {
                var index=db.Index("number");
                Assert.Equal(0L,index.All().Count());
                Assert.Equal(1L,index.Diagnostics().StaticBuilds);
                index.Checkpoint();
            }
            using(var db=Open(path,keyVersion:"number-v2",filterVersion:"valid-v2",compute:r=>-Number(r),include:r=>false))
            {
                Assert.Equal(0L,db.Index("number").All().Count());
                Assert.Equal(1L,db.Index("number").Diagnostics().CheckpointLoads);
                Assert.Equal(4L,db.Query().Count());
            }
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void PartialOnlyIndexNeverBecomesImplicitTableUniverse()
    {
        string path=NewPath();
        try
        {
            using var db=new DbSet<Row>(path,o=>o.UseKey(x=>x.Id).UseCompoundIndex("partial",
                i=>i.Where("n-v1",x=>x.Kind=="n").By(x=>x.Kind)));
            db.AddRange(new[]{new Row(1,"n","1"),new Row(2,"text","a")});
            Assert.Equal(2L,db.Query().Count());
            Assert.Equal(new[]{"n","text"},db.Query().ProjectKeys(x=>x.Kind).Order());
            Assert.Equal(1L,db.Index("partial").All().Count());
            Assert.Throws<InvalidOperationException>(()=>db.Query().Equal(x=>x.Kind,"text").Count());
        }
        finally {Directory.Delete(path,true);}
    }
}
