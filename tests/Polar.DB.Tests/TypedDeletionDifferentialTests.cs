using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDeletionDifferentialTests
{
    private sealed record Item(Guid Id, int Score, string Category);
    private sealed record Link(int Id, Guid Target);
    private static Guid Key(int id) => new(id,0,0,new byte[8]);
    private static DbSet<Item> Open(string path) => new(path,o=>o.EnableDeletion().UseKey(x=>x.Id)
        .UseIndex("category",x=>x.Category)
        .UseCompoundIndex("order",i=>i.By(x=>x.Score,descending:true).ThenBy(x=>x.Id))
        .UseExternalKey(x=>x.Category));
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarDeleteDiff",Guid.NewGuid().ToString("N"));

    [Fact]
    public void MixedMutationsAndReopenMatchReferenceIncludingJoins()
    {
        string path=NewPath();
        var random=new Random(121426);
        var live=new Dictionary<Guid,Item>();
        try
        {
            using var links=new DbSet<Link>(path,o=>o.UseKey(x=>x.Id).UseIndex("target",x=>x.Target));
            links.AddRange(Enumerable.Range(0,80).Select(i=>new Link(i,Key(i%40))));
            for(int round=0;round<8;round++)
            {
                using var db=Open(path);
                var order=db.Index("order");
                if(round!=0) Assert.Equal(1L,order.Diagnostics().CheckpointLoads);
                for(int n=0;n<50;n++)
                {
                    var id=Key(random.Next(40));
                    if(random.Next(3)==0)
                        Assert.Equal(live.Remove(id),db.Delete(id));
                    else
                    {
                        var row=new Item(id,random.Next(10),"c"+random.Next(3));
                        if(live.ContainsKey(id)) db.Replace(row); else db.Append(row);
                        live[id]=row;
                    }
                    var sorted=live.Values.OrderByDescending(x=>x.Score).ThenBy(x=>x.Id).ToArray();
                    Assert.Equal(sorted.Length,db.Count);
                    Assert.Equal(sorted,order.All().Page(0,100));
                    Assert.Equal(sorted.Skip(7).Take(11),order.All().Page(7,11));
                    Assert.Equal(sorted.Where(x=>x.Score==3),order.Equal(3).Page(0,100));
                    var expected=live.Values.Where(x=>x.Category=="c1").Select(x=>x.Id).ToHashSet();
                    var category=db.Index("category").Equal("c1");
                    Assert.Equal(expected.Order(),category.ProjectKeys(x=>x.Id).Order());
                    Assert.Equal(expected.Order(),db.Find(x=>x.Category,"c1").Select(x=>x.Id).Order());
                    var semi=links.Query().SemiJoin(x=>x.Target,category,x=>x.Id);
                    var anti=links.Query().AntiJoin(x=>x.Target,category,x=>x.Id);
                    Assert.Equal(Enumerable.Range(0,80).Where(i=>expected.Contains(Key(i%40))).ToArray(),
                        semi.Page(0,100).Select(x=>x.Id).Order().ToArray());
                    Assert.Equal(80L,semi.Count()+anti.Count());
                }
                order.Checkpoint();
            }
            using var final=Open(path);
            Assert.Equal(live.Values.OrderBy(x=>x.Id),final.All().OrderBy(x=>x.Id));
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void SparseDeletesDoNotCopyStaticIndexOrScanSkippedRanks()
    {
        string path=NewPath();
        const int n=100_000;
        try
        {
            using var db=Open(path);
            db.AddRange(Enumerable.Range(0,n).Select(i=>new Item(Key(i),i,"c")));
            var order=db.Index("order");
            Assert.Equal(n,order.Diagnostics().StaticRows);
            for(int i=0;i<100;i++) Assert.True(db.Delete(Key(n-1-i)));
            long before=GC.GetAllocatedBytesForCurrentThread();
            var page=order.All().PageWithTotal(50_000,40);
            Assert.True(GC.GetAllocatedBytesForCurrentThread()-before<512_000);
            Assert.Equal(n-100,page.Total);
            Assert.Equal(Enumerable.Range(n-100-50_000-40,40).Reverse(),page.Items.Select(x=>x.Score));
            var diag=order.Diagnostics();
            Assert.Equal(100,diag.RemovedStaticRows);
            Assert.Equal(0,diag.DynamicRows);
            Assert.Equal(1L,diag.StaticBuilds);
        }
        finally { Directory.Delete(path,true); }
    }
}
