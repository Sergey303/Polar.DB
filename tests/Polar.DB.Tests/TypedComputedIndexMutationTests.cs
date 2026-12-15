using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedComputedIndexMutationTests
{
    private sealed record Row(int Id,bool Active,string Text);
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarComputedMutation",Guid.NewGuid().ToString("N"));
    private static void Configure(DbSetOptions<Row> o) => o.EnableDeletion().UseKey(x=>x.Id)
        .UseIndex("id",x=>x.Id)
        .UseCompoundIndex("active",i=>i.Where("active-v1",x=>x.Active)
            .ByComputed("normalized","uppercase-v1",x=>x.Text.ToUpperInvariant()).ThenBy(x=>x.Id));

    [Fact]
    public void SparseIntersectionSkipsNonmembersAndUpdatesDoNotRebuildStatic()
    {
        string path=NewPath();
        const int n=100_000;
        try
        {
            using var db=new DbSet<Row>(path,Configure);
            db.AddRange(Enumerable.Range(0,n).Select(i=>new Row(i,i%2==0,$"key{i:D6}")));
            var active=db.Index("active");
            Assert.Equal(n/2,active.Diagnostics().StaticRows);
            var sparse=db.Index("id").In(new[]{1,2,3,4,5});
            Assert.Equal(new[]{2,4},active.All().Intersect(sparse).Page(0,10).Select(r=>r.Id));
            Assert.Equal(new[]{2,4},sparse.Intersect(active.All()).Page(0,10).Select(r=>r.Id));
            for(int i=0;i<100;i++) db.Replace(new Row(i,i%2!=0,$"key{i:D6}"));
            long before=GC.GetAllocatedBytesForCurrentThread();
            var page=active.All().PageWithTotal(30_000,40);
            Assert.True(GC.GetAllocatedBytesForCurrentThread()-before<512_000);
            Assert.Equal(50_000L,page.Total);
            Assert.Equal(Enumerable.Range(30_000,40).Select(i=>i*2),page.Items.Select(r=>r.Id));
            var diag=active.Diagnostics();
            Assert.Equal(1L,diag.StaticBuilds);
            Assert.Equal(50,diag.RemovedStaticRows);
            Assert.Equal(50,diag.DynamicRows);
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void InvalidComputedValueFailsBeforeWritingEvenWhenIndexIsLazy()
    {
        string path=NewPath();
        try
        {
            using var db=new DbSet<Row>(path,o=>o.UseKey(x=>x.Id)
                .UseCompoundIndex("x",i=>i.Where("active-v1",r=>r.Active)
                    .ByComputed<string>("computed","v1",r=>r.Text=="bad"?null!:r.Text)));
            db.Append(new Row(1,false,"bad")); // excluded: no compute
            Assert.Throws<ArgumentException>(()=>db.Append(new Row(2,true,"bad")));
            Assert.Throws<ArgumentException>(()=>db.Replace(new Row(1,true,"bad")));
            Assert.Throws<ArgumentException>(()=>db.AddRange(new[]{new Row(3,true,"good"),new Row(4,true,"bad")}));
            Assert.Equal(1,db.Count);
            Assert.Equal(new Row(1,false,"bad"),db.GetByKey(1));
            Assert.Equal(0L,db.Index("x").All().Count());
        }
        finally {Directory.Delete(path,true);}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoordinatedBatchTransitionsAndRecoveryRespectPartialMembership(bool disk)
    {
        string path=NewPath();
        try
        {
            using(var db=new CoordinatedDatabase(path))
            {
                var rows=db.OpenTable<Row>(o=>{Configure(o); if(disk) o.UseDiskBackedQueryIndexes();});
                db.BeginBatch().Append(rows,new Row(1,true,"a")).Append(rows,new Row(2,false,"b")).Commit();
                rows.Index("active").Checkpoint();
                db.AfterPublicationStep=step=>{if(step==-1)throw new IOException("injected interruption");};
                Assert.Throws<IOException>(()=>db.BeginBatch().Replace(rows,new Row(1,false,"a"))
                    .Replace(rows,new Row(2,true,"c")).Commit());
            }
            using(var db=new CoordinatedDatabase(path))
            {
                var rows=db.OpenTable<Row>(o=>{Configure(o); if(disk) o.UseDiskBackedQueryIndexes();});
                var active=rows.Index("active");
                Assert.Equal(new[]{"C"},active.All().ProjectIndexKeys<string>("active","normalized"));
                Assert.Equal(1L,active.Diagnostics().CheckpointLoads);
                Assert.Equal(disk,active.Diagnostics().FileBacked);
                Assert.Equal(2L,db.CommittedRevision);
                db.BeginBatch().Delete(rows,2).Append(rows,new Row(3,true,"d")).Commit();
                Assert.Equal(new[]{"D"},active.All().ProjectIndexKeys<string>("active","normalized"));
                Assert.Equal(2,rows.Count);
            }
        }
        finally {Directory.Delete(path,true);}
    }
}
