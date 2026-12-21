using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedCrossTableQueryTests
{
    private sealed record Relation(int Id, string Source, string Target, int Date);
    private sealed record Property(int Id, string Resource, string Predicate, int Value);
    private sealed record Scope(int Id, string Resource);
    private static DbSet<Relation> Relations(string path) => new(path, o => o.UseKey(r => r.Id)
        .UseIndex("target", r => r.Target).UseCompoundIndex("gallery", i => i.By(r => r.Source).ThenBy(r => r.Date)));
    private static DbSet<Property> Properties(string path) => new(path, o => o.UseKey(p => p.Id)
        .UseIndex("resource", p => p.Resource)
        .UseCompoundIndex("property", i => i.By(p => p.Predicate).ThenBy(p => p.Value).ThenBy(p => p.Resource)));
    private static DbSet<Scope> Scopes(string path) => new(path, o => o.UseKey(s => s.Id).UseIndex("resource", s => s.Resource));

    [Fact]
    public void CoveringProjectionAndJoinsUseTypedKeysNotOffsets()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarJoin", Guid.NewGuid().ToString("N"));
        try
        {
            using var relations = Relations(path);
            using var properties = Properties(path);
            relations.AddRange(new[] { new Relation(1,"p","a",30), new Relation(2,"p","b",20),
                new Relation(3,"p","a",10), new Relation(4,"p","A",40), new Relation(5,"q","a",5) });
            properties.AddRange(new[] { new Property(1,"a","date",1980), new Property(2,"a","date",1980),
                new Property(3,"b","other",1980), new Property(4,"A","date",1990) });
            var right = properties.Index("property").Equal("date",1980);
            var projection = right.ProjectKeysWithDiagnostics(p => p.Resource);
            Assert.Equal(new[] { "a" }, projection.Keys);
            Assert.Equal(2L, projection.IndexKeyReads);
            Assert.Equal(0L, projection.RawRowReads);
            var fallback = right.ProjectKeysWithDiagnostics(p => p.Id);
            Assert.Equal(new[] { 1,2 }, fallback.Keys);
            Assert.Equal(2L, fallback.RawRowReads);
            var gallery = relations.Index("gallery").Equal("p");
            var semi = gallery.SemiJoin(r => r.Target, right, p => p.Resource);
            var anti = gallery.AntiJoin(r => r.Target, right, p => p.Resource);
            Assert.Equal(2L, semi.Count());
            Assert.Equal(new[] { 3,1 }, semi.Page(0,10).Select(r => r.Id));
            Assert.Equal(new[] { 2,4 }, anti.Page(0,10).Select(r => r.Id));
            Assert.Equal(3L, relations.Query().SemiJoin(r => r.Target,right,p => p.Resource).Count());
            Assert.Empty(gallery.SemiJoin(r => r.Target, properties.Index("property").Equal("none"), p => p.Resource).Page(0,10));
            Assert.Equal(4L, gallery.AntiJoin(r => r.Target,properties.Index("property").Equal("none"),p => p.Resource).Count());
            var prepared = semi.Prepare();
            using var disk = semi.PrepareDiskBacked(path);
            Assert.Equal(prepared.Page(0, 3), disk.Page(0, 3));
            using var excluded = anti.PrepareDiskBacked(path);
            Assert.Equal(anti.Page(0, 3), excluded.Page(0, 3));
            properties.Append(new Property(5,"b","date",1980));
            Assert.Throws<InvalidOperationException>(() => disk.Count());
            Assert.Throws<InvalidOperationException>(() => prepared.Count());
            Assert.Equal(new[] { 3,2,1 }, semi.Page(0,10).Select(r => r.Id));
            // A separate set of right witnesses differs from AND on a single row.
            var both = properties.Index("property").Equal("date",1980)
                .Intersect(properties.Index("property").Equal("other",1980));
            Assert.Empty(gallery.SemiJoin(r => r.Target,both,p => p.Resource).Page(0,10));
            Assert.Equal(2, gallery.SemiJoin(r => r.Target,right,p => p.Resource)
                .SemiJoin(r => r.Target,properties.Index("property").Equal("other",1980),p => p.Resource).Page(0,10).Single().Id);
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void NestedDependenciesSurviveCompositionAndUnrelatedMutation()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarJoin", Guid.NewGuid().ToString("N"));
        try
        {
            using var relations = Relations(path);
            using var properties = Properties(path);
            using var scope = Scopes(path);
            relations.AddRange(new[] { new Relation(1,"p","a",1), new Relation(2,"p","b",2) });
            properties.AddRange(new[] { new Property(1,"a","date",1), new Property(2,"b","date",1) });
            scope.Append(new Scope(1,"a"));
            var right = properties.Index("property").Equal("date").SemiJoin(p => p.Resource,scope.Query(),s => s.Resource);
            var joined = relations.Index("gallery").Equal("p").SemiJoin(r => r.Target,right,p => p.Resource);
            var plan = relations.Index("target").Equal("a").Union(joined).OrderByIndex("gallery").Equal(r => r.Target,"a");
            var prepared = plan.Prepare();
            Assert.Equal(1, Assert.Single(prepared.Page(0,10)).Id);
            // An unrelated instance need not invalidate the prepared result.
            using var unrelated = Scopes(Path.Combine(path,"unrelated"));
            unrelated.Append(new Scope(1,"z"));
            Assert.Equal(1L, prepared.Count());
            scope.Append(new Scope(2,"b"));
            Assert.Throws<InvalidOperationException>(() => prepared.Page(0,10));
            Assert.Equal(new[] {1,2}, joined.Page(0,10).Select(r => r.Id));
            var second = joined.Prepare();
            relations.Append(new Relation(3,"p","a",3));
            Assert.Throws<InvalidOperationException>(() => second.Count());
            Assert.Equal(3L, joined.Count());
            var self = relations.Query().SemiJoin(r => r.Target,relations.Index("target").Equal("a"),r => r.Target);
            Assert.Equal(new[] {1,3}, self.Page(0,10).Select(r => r.Id));
            var final = joined.Prepare();
            scope.Dispose();
            Assert.Throws<ObjectDisposedException>(() => final.Count());
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public async Task OppositeJoinDirectionsAndConcurrentAppendsComplete()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarJoin", Guid.NewGuid().ToString("N"));
        try
        {
            using var left = Relations(path);
            using var right = Properties(path);
            left.AddRange(Enumerable.Range(0,100).Select(i => new Relation(i,"p","x",i)));
            right.Append(new Property(0,"x","date",0));
            var a = left.Query().SemiJoin(r => r.Target,right.Query(),p => p.Resource);
            var b = right.Query().SemiJoin(p => p.Resource,left.Query(),r => r.Target);
            var forward = Task.Run(() => { for (int i=0;i<60;i++) Assert.Equal(100L,a.Count()); });
            var backward = Task.Run(() => { for (int i=0;i<60;i++) Assert.InRange(b.Count(),1L,61L); });
            var writer = Task.Run(() => { for (int i=1;i<=60;i++) right.Append(new Property(i,"x","date",i)); });
            await Task.WhenAll(forward,backward,writer).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(61L,b.Count());
        }
        finally { Directory.Delete(path,true); }
    }
}
