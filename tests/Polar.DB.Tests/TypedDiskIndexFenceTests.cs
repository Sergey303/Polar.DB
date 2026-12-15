using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDiskIndexFenceTests
{
    private sealed record Row(int Id,string Group,int Value);
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundsAcrossManyEqualFencesAndPartialLastBlock(bool descending)
    {
        string path=Path.Combine(Path.GetTempPath(),"PolarDiskFence",Guid.NewGuid().ToString("N"));
        try
        {
            using var db=new DbSet<Row>(path,o=>o.UseDiskBackedQueryIndexes().UseKey(r=>r.Id)
                .UseCompoundIndex("values",i=>i.By(r=>r.Group).ThenBy(r=>r.Value,descending).ThenBy(r=>r.Id)));
            var rows=Enumerable.Range(0,2051).Select(i=>new Row(i,i<1800?"a":"b",i<13?0:i<1500?1:2)).ToArray();
            db.AddRange(rows);
            var index=db.Index("values");
            index.Checkpoint();
            var ordered=descending?rows.OrderBy(r=>r.Group).ThenByDescending(r=>r.Value).ThenBy(r=>r.Id):
                rows.OrderBy(r=>r.Group).ThenBy(r=>r.Value).ThenBy(r=>r.Id);
            foreach(string group in new[]{"","a","b","c"})
            foreach(int value in new[]{-1,0,1,2,3})
            {
                var query=index.Equal(group,value);
                var expected=ordered.Where(r=>r.Group==group&&r.Value==value).ToArray();
                Assert.Equal(expected.Length,query.Count());
                Assert.Equal(expected,query.Page(0,3000));
                var interval=index.BetweenPrefix(new IComparable[]{group},value,value+1,includeHigh:false);
                Assert.Equal(expected,interval.Page(0,3000));
            }
            db.Replace(new Row(500,"b",3));
            Assert.Equal(1486,index.Equal("a",1).Count());
            Assert.Equal(500,Assert.Single(index.Equal("b",3).Page(0,5)).Id);
        }
        finally {Directory.Delete(path,true);}
    }
    [Fact]
    public void NamedResidencyDoesNotChangeOtherIndexes()
    {
        string path=Path.Combine(Path.GetTempPath(),"PolarDiskNamed",Guid.NewGuid().ToString("N"));
        try
        {
            using var db=new DbSet<Row>(path,o=>o.UseKey(r=>r.Id).UseDiskBackedQueryIndex("value")
                .UseIndex("id",r=>r.Id).UseIndex("value",r=>r.Value));
            db.Append(new Row(1,"a",10));
            db.Index("id").Checkpoint();db.Index("value").Checkpoint();
            Assert.False(db.Index("id").Diagnostics().FileBacked);
            Assert.True(db.Index("value").Diagnostics().FileBacked);
            Assert.Equal(db.Index("id").All().Page(0,1),db.Index("value").All().Page(0,1));
        }
        finally {Directory.Delete(path,true);}
    }
}
