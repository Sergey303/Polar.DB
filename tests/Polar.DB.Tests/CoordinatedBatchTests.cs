using Polar.DB.Typed;
using Polar.DB.Typed.Transactions;
using Xunit;

namespace Polar.DB.Tests;

public sealed class CoordinatedBatchTests
{
    private sealed record Resource(int Id, string Name);
    private sealed record Property(int Id, int ResourceId, int Value);
    private static string PathForTest()=>Path.Combine(Path.GetTempPath(),"PolarBatch",Guid.NewGuid().ToString("N"));
    private static DbSet<Resource> Resources(CoordinatedDatabase db)=>db.OpenTable<Resource>(o=>o.Name("resources")
        .EnableDeletion().UseKey(x=>x.Id).UseIndex("name",x=>x.Name));
    private static DbSet<Property> Properties(CoordinatedDatabase db)=>db.OpenTable<Property>(o=>o.Name("properties")
        .EnableDeletion().UseKey(x=>x.Id).UseIndex("resource",x=>x.ResourceId));

    [Fact]
    public void ValidatesEntireBatchBeforePublicationAndPreservesPreparedQueriesOnFailure()
    {
        string path=PathForTest();
        try
        {
            using var db=new CoordinatedDatabase(path);
            var r=Resources(db); var p=Properties(db);
            db.BeginBatch().Append(r,new Resource(1,"a")).Append(p,new Property(1,1,5)).Commit();
            Assert.Equal(1L,db.CommittedRevision);
            var prepared=r.Query().SemiJoin(x=>x.Id,p.Query(),x=>x.ResourceId).Prepare();
            Assert.Throws<KeyNotFoundException>(()=>db.BeginBatch().Replace(r,new Resource(1,"bad"))
                .Delete(p,99).Commit());
            Assert.Throws<InvalidOperationException>(()=>db.BeginBatch().Delete(r,1)
                .Replace(r,new Resource(1,"duplicate")).Commit());
            Assert.Equal("a",Assert.Single(prepared.Page(0,10)).Name);
            Assert.False(File.Exists(Path.Combine(path,RedoJournal.FileName)));
            Assert.Equal(1L,db.CommittedRevision);
            Assert.Throws<InvalidOperationException>(()=>r.Append(new Resource(2,"direct")));
            db.BeginBatch().Replace(r,new Resource(1,"b")).Delete(p,1).Append(p,new Property(2,1,9)).Commit();
            Assert.Throws<InvalidOperationException>(()=>prepared.Count());
            Assert.Equal(2L,db.CommittedRevision);
            Assert.Equal("b",r.GetByKey(1).Name);
            Assert.False(p.ContainsKey(1));
            Assert.Equal(9,p.GetByKey(2).Value);
            Assert.Equal(1L,r.Query().SemiJoin(x=>x.Id,p.Query(),x=>x.ResourceId).Count());
            Assert.Throws<InvalidOperationException>(()=>new DbSet<Resource>(path,o=>o.Name("resources").EnableDeletion().UseKey(x=>x.Id)));
            Assert.Throws<IOException>(()=>new CoordinatedDatabase(path));
        }
        finally {Directory.Delete(path,true);}
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PublishedBatchRollsForwardAtEveryTableBoundary(int failAfter)
    {
        string path=PathForTest();
        try
        {
            using(var db=new CoordinatedDatabase(path))
            {
                var r=Resources(db); var p=Properties(db);
                db.BeginBatch().Append(r,new Resource(1,"old")).Append(p,new Property(1,1,5)).Commit();
                r.Index("name").Checkpoint(); p.Index("resource").Checkpoint();
                var prepared=r.Query().SemiJoin(x=>x.Id,p.Query(),x=>x.ResourceId).Prepare();
                db.AfterPublicationStep=step=> {if(step==failAfter) throw new IOException("injected interruption");};
                Assert.Throws<IOException>(()=>db.BeginBatch().Replace(r,new Resource(1,"new"))
                    .Delete(p,1).Append(p,new Property(2,1,7)).Commit());
                Assert.True(File.Exists(Path.Combine(path,RedoJournal.FileName)));
                Assert.Throws<InvalidOperationException>(()=>r.GetByKey(1));
                Assert.Throws<InvalidOperationException>(()=>p.Count);
                Assert.Throws<InvalidOperationException>(()=>prepared.Count());
            }
            using(var db=new CoordinatedDatabase(path))
            {
                var r=Resources(db); var p=Properties(db);
                Assert.False(File.Exists(Path.Combine(path,RedoJournal.FileName)));
                Assert.Equal(2L,db.CommittedRevision);
                Assert.Equal("new",r.GetByKey(1).Name);
                Assert.Equal(new Property(2,1,7),Assert.Single(p.All()));
                Assert.Equal("new",Assert.Single(r.Index("name").Equal("new").Page(0,10)).Name);
                Assert.Empty(r.Index("name").Equal("old").Page(0,10));
                Assert.Equal(2,Assert.Single(p.Index("resource").Equal(1).Page(0,10)).Id);
            }
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public async Task JoinedReaderCannotObserveOnlyFirstAppliedTable()
    {
        string path=PathForTest();
        try
        {
            using var db=new CoordinatedDatabase(path);
            var r=Resources(db); var p=Properties(db);
            using var first=new ManualResetEventSlim();
            using var release=new ManualResetEventSlim();
            using var started=new ManualResetEventSlim();
            db.AfterPublicationStep=step=>{if(step==0){first.Set();if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException();}};
            var writer=Task.Run(()=>db.BeginBatch().Append(r,new Resource(1,"a"))
                .Append(p,new Property(1,1,5)).Commit());
            try
            {
                Assert.True(first.Wait(TimeSpan.FromSeconds(10)));
                var reader=Task.Run(()=>{started.Set();return r.Query().SemiJoin(x=>x.Id,p.Query(),x=>x.ResourceId).Count();});
                Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
                Assert.NotSame(reader, await Task.WhenAny(reader,Task.Delay(100)));
                release.Set();
                await writer.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(1L,await reader.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally {release.Set(); await writer;}
        }
        finally {Directory.Delete(path,true);}
    }
}
