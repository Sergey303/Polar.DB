using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedGroupedViewTests
{
    private sealed record Link(int Id,int Source,int Target,int Date);
    private sealed record Value(int Id,int Target,int Year,int Visible);
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarGroups",Guid.NewGuid().ToString("N"));
    private static DbSet<Link> Links(string path)=>new(path,o=>o.EnableDeletion().UseKey(x=>x.Id)
        .UseCompoundIndex("source",i=>i.By(x=>x.Source).ThenBy(x=>x.Target).ThenBy(x=>x.Date).ThenBy(x=>x.Id)));
    private static DbSet<Value> Values(string path)=>new(path,o=>o.EnableDeletion().UseKey(x=>x.Id)
        .UseCompoundIndex("visible",i=>i.By(x=>x.Visible).ThenBy(x=>x.Target).ThenBy(x=>x.Year)));

    [Fact]
    public void RelatedGroupsDeduplicateMembersAndSeparateMissingFromZero()
    {
        string path=NewPath();
        try
        {
            using var left=Links(path); using var right=Values(path);
            left.AddRange(new[]{new Link(1,1,11,10),new Link(2,1,22,20),new Link(3,1,33,30),
                new Link(4,1,11,40),new Link(5,2,11,50),new Link(6,1,44,60)});
            right.AddRange(new[]{new Value(1,11,1985,1),new Value(2,11,1985,1),new Value(3,11,1990,1),
                new Value(4,22,0,1),new Value(5,33,2000,0),new Value(6,11,1900,0)});
            var visible=right.Index("visible").Equal(1);
            var view=left.Index("source").Equal(1).View().OrderBy(x=>x.Date,descending:true);
            var groups=view.GroupByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year);
            Assert.Equal(5L,groups.DistinctCount);
            Assert.Equal(7L,groups.OccurrenceCount);
            Assert.Equal(new[]{0,1985,1990},groups.Groups().Where(g=>g.Key.HasValue).Select(g=>g.Key.Value));
            Assert.Equal(new long[]{1,2,2,2},groups.Groups().Select(g=>g.Count));
            Assert.False(groups.Groups()[^1].Key.HasValue);
            Assert.Equal(new[]{4,1},groups.Page(GroupKey<int>.Present(1985),0,10).Select(x=>x.Id));
            Assert.Equal(new[]{6,3},groups.Page(GroupKey<int>.Missing,0,10).Select(x=>x.Id));
            Assert.Empty(groups.Page(GroupKey<int>.Present(1900),0,10));
            Assert.Equal(new[]{1,4,1,6},groups.Page(2,4).Items.Select(x=>x.Item.Id));
            Assert.Empty(groups.Page(7,1).Items);
            Assert.Empty(groups.Page(0,0).Items);
            Assert.Throws<ArgumentOutOfRangeException>(()=>groups.Page(-1,1));
            Assert.Throws<ArgumentOutOfRangeException>(()=>groups.Page(GroupKey<int>.Missing,0,-1));
            var reverse=view.GroupByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year,descending:true);
            Assert.Equal(new[]{1990,1985,0},reverse.Groups().Where(g=>g.Key.HasValue).Select(g=>g.Key.Value));
            Assert.False(reverse.Groups()[^1].Key.HasValue);
            right.Delete(1);
            Assert.Throws<InvalidOperationException>(()=>groups.Groups());
            Assert.Throws<InvalidOperationException>(()=>reverse.Page(0,1));
            Assert.Equal(7L,view.GroupByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year).OccurrenceCount);
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void RelatedSortReductionDirectionAndLogicalTieBreakAreIndependent()
    {
        string path=NewPath();
        try
        {
            using var left=Links(path);using var right=Values(path);
            left.AddRange(new[]{new Link(3,1,3,10),new Link(2,1,2,10),new Link(1,1,1,10),
                new Link(4,1,4,10),new Link(5,1,2,20)});
            right.AddRange(new[]{new Value(1,1,10,1),new Value(2,1,100,1),new Value(3,2,30,1),
                new Value(4,3,10,1),new Value(5,4,500,0)});
            var visible=right.Index("visible").Equal(1);
            var view=left.Index("source").Equal(1).View();
            var min=view.OrderByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year,RelatedReduction.Min);
            Assert.Equal(new[]{1,3,2,5,4},min.Prepare().Page(0,10).Select(x=>x.Id));
            var descending=view.OrderByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year,RelatedReduction.Min,true)
                .OrderBy(x=>x.Date,true);
            Assert.Equal(new[]{5,2,1,3,4},descending.Prepare().Page(0,10).Select(x=>x.Id));
            var max=view.OrderByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year,RelatedReduction.Max);
            Assert.Equal(new[]{3,2,5,1,4},max.Prepare().Page(0,10).Select(x=>x.Id));
            var prepared=min.Prepare();
            left.Replace(new Link(1,1,1,10));
            Assert.Throws<InvalidOperationException>(()=>prepared.Count());
            Assert.Equal(new[]{1,3,2,5,4},min.Prepare().Page(0,10).Select(x=>x.Id));
            var snapshot=min.Prepare();
            right.Replace(new Value(4,3,200,1));
            Assert.Throws<InvalidOperationException>(()=>snapshot.Page(0,1));
            Assert.Equal(new[]{1,2,5,3,4},min.Prepare().Page(0,10).Select(x=>x.Id));
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void ScalarGroupingAggregatesAndLimits()
    {
        string path=NewPath();
        try
        {
            using var left=Links(path);
            left.AddRange(new[]{new Link(1,1,1,10),new Link(2,1,2,20),new Link(3,1,3,20),new Link(4,2,4,100)});
            var selected=left.Index("source").Equal(1);
            var agg=selected.Aggregate(x=>x.Date);
            Assert.Equal(3L,agg.RowCount);Assert.Equal(3L,agg.ValueCount);Assert.Equal(2L,agg.DistinctCount);
            Assert.True(agg.HasValues);Assert.Equal(10,agg.Min);Assert.Equal(20,agg.Max);
            var empty=left.Index("source").Equal(99).Aggregate(x=>x.Date);
            Assert.False(empty.HasValues);Assert.Equal(0L,empty.ValueCount);
            var grouped=selected.View().GroupBy(x=>x.Date,descending:true);
            Assert.Equal(3L,grouped.OccurrenceCount);
            Assert.Equal(new[]{20,10},grouped.Groups().Select(g=>g.Key.Value));
            Assert.Equal(new[]{2,3,1},grouped.Page(0,10).Items.Select(x=>x.Item.Id));
            Assert.Empty(left.Index("source").Equal(99).View().GroupBy(x=>x.Date).Groups());
            Assert.Throws<InvalidOperationException>(()=>selected.View().Prepare(maxRows:2));
            Assert.Throws<InvalidOperationException>(()=>selected.View().GroupBy(x=>x.Date,maxWork:2));
            Assert.Throws<OperationCanceledException>(()=>selected.View().Prepare(cancellation:new CancellationToken(true)));
        }
        finally {Directory.Delete(path,true);}
    }
}
