using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedGroupedViewScaleTests
{
    private sealed record Relation(int Id,int Root,int Target,int Date);
    private sealed record Property(int Id,int Target,int Year,int Scope);
    [Fact]
    public void LargePreparedGroupAndRelatedOrderReuseRanks()
    {
        string path=Path.Combine(Path.GetTempPath(),"PolarGroupScale",Guid.NewGuid().ToString("N"));
        const int n=100_000;
        try
        {
            using var links=new DbSet<Relation>(path,o=>o.UseKey(x=>x.Id)
                .UseCompoundIndex("root",i=>i.By(x=>x.Root).ThenBy(x=>x.Target).ThenBy(x=>x.Date).ThenBy(x=>x.Id)));
            using var properties=new DbSet<Property>(path,o=>o.UseKey(x=>x.Id)
                .UseCompoundIndex("scope",i=>i.By(x=>x.Scope).ThenBy(x=>x.Target).ThenBy(x=>x.Year)));
            links.AddRange(Enumerable.Range(0,n).Select(i=>new Relation(i,1,i%1000,i)));
            var values=Enumerable.Range(0,1000).Select(i=>new Property(i,i,1980+i%10,1))
                .Concat(Enumerable.Range(0,500).Select(i=>new Property(1000+i,i,1990,1))).ToArray();
            properties.AddRange(values);
            var visible=properties.Index("scope").Equal(1);
            var view=links.Index("root").Equal(1).View()
                .OrderByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year,RelatedReduction.Max,true)
                .OrderBy(x=>x.Date,true);
            var grouped=view.GroupByRelated(x=>x.Target,visible,x=>x.Target,x=>x.Year);
            var ordered=view.Prepare();
            Assert.Equal(n,grouped.DistinctCount);
            Assert.Equal(150_000L,grouped.OccurrenceCount);
            Assert.Equal(50_000L,grouped.Groups().Single(g=>g.Key.Value==1990).Count);
            var byTarget=values.GroupBy(x=>x.Target).ToDictionary(g=>g.Key,g=>g.Select(x=>x.Year).Distinct().ToArray());
            var expected=Enumerable.Range(0,n).OrderByDescending(i=>byTarget[i%1000].Max()).ThenByDescending(i=>i).ToArray();
            var groupedExpected=expected.SelectMany(i=>byTarget[i%1000].Select(year=>(Year:year,Id:i)))
                .OrderBy(x=>x.Year).ToArray();
            foreach(int start in new[]{0,10_000,50_000,n-40})
            {
                Assert.Equal(expected.Skip(start).Take(40),ordered.Page(start,40).Select(x=>x.Id));
                Assert.Equal(groupedExpected.Skip(start).Take(40),
                    grouped.Page(start,40).Items.Select(x=>(x.Key.Value,x.Item.Id)));
            }
            long before=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<20;i++)
            {
                Assert.Equal(40,grouped.Page(100_000+i,40).Items.Count);
                Assert.Equal(40,ordered.Page(50_000+i,40).Count);
            }
            Assert.True(GC.GetAllocatedBytesForCurrentThread()-before<2_000_000,
                "Warm paging must not materialize all groups or sort keys.");
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void NestedRightSelectionRevisionAndExplicitScopeArePreserved()
    {
        string path=Path.Combine(Path.GetTempPath(),"PolarGroupDeps",Guid.NewGuid().ToString("N"));
        try
        {
            using var links=new DbSet<Relation>(path,o=>o.UseKey(x=>x.Id));
            using var properties=new DbSet<Property>(path,o=>o.UseKey(x=>x.Id).UseIndex("target",x=>x.Target));
            using var scope=new DbSet<ScopeRow>(path,o=>o.UseKey(x=>x.Id).UseIndex("scope",x=>x.Scope));
            links.Append(new Relation(1,1,7,1));
            properties.Append(new Property(1,7,1900,10));
            var right=properties.Query().SemiJoin(x=>x.Scope,scope.Query(),x=>x.Scope);
            var groups=links.Query().View().GroupByRelated(x=>x.Target,right,x=>x.Target,x=>x.Year);
            Assert.False(Assert.Single(groups.Groups()).Key.HasValue);
            scope.Append(new ScopeRow(1,10));
            Assert.Throws<InvalidOperationException>(()=>groups.DistinctCount);
            var fresh=links.Query().View().GroupByRelated(x=>x.Target,right,x=>x.Target,x=>x.Year);
            Assert.Equal(1900,Assert.Single(fresh.Groups()).Key.Value);
        }
        finally {Directory.Delete(path,true);}
    }
    private sealed record ScopeRow(int Id,int Scope);
}
