using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedBlockDirectoryTests
{
    private readonly ITestOutputHelper output;
    public TypedBlockDirectoryTests(ITestOutputHelper output) => this.output=output;
    private sealed record Row(int Id,string Group,long Value,bool Included);
    private static DbSet<Row> Open(string path,bool disk) => new(path,o=>
    {
        if(disk) o.UseDiskBackedQueryIndexes();
        o.EnableDeletion().UseKey(r=>r.Id).UseCompoundIndex("value",i=>i
            .Where("included-v1",r=>r.Included).By(r=>r.Group).ThenBy(r=>r.Value,true).ThenBy(r=>r.Id));
    });
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarBlockDirectory",Guid.NewGuid().ToString("N"));
    private static Row Item(int i)=>new(i,$"архив{i%3}",(i*7919L)%1009,i%5!=0);
    private static string Checkpoint(string path)=>Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories).Single();
    private static Row[] Ordered(IEnumerable<Row> rows)=>rows.Where(r=>r.Included)
        .OrderBy(r=>r.Group,StringComparer.Ordinal).ThenByDescending(r=>r.Value).ThenBy(r=>r.Id).ToArray();

    [Fact]
    public void LegacyDirectoryIsPersistedAndReusedWithAppendTail()
    {
        string path=NewPath();
        int n=Environment.GetEnvironmentVariable("POLAR_DIRECTORY_BENCH")=="1"?300_000:20_000;
        var rows=Enumerable.Range(0,n).Select(Item).ToList();
        try
        {
            using(var db=Open(path,false))
            {
                db.AddRange(rows);
                db.Index("value").Checkpoint();
            }
            string file=Checkpoint(path), sidecar=file+".blocks";
            Assert.False(File.Exists(sidecar));
            var expected=Ordered(rows);
            for(int round=0;round<4;round++)
            {
                using var db=Open(path,true);
                var clock=Stopwatch.StartNew();
                var index=db.Index("value");
                var diag=index.Diagnostics();
                output.WriteLine(FormattableString.Invariant($"round={round} rows={diag.StaticRows} load_ms={clock.Elapsed.TotalMilliseconds:F2} directory={diag.PersistentDirectoryLoads} verified={diag.CheckpointVerifiedRows}"));
                Assert.Equal(1L,diag.CheckpointLoads);
                Assert.Equal(round==0?0L:1L,diag.PersistentDirectoryLoads);
                Assert.Equal(round==0?expected.Length:0L,diag.CheckpointVerifiedRows);
                Assert.Equal(0,diag.ResidentStaticRows);
                Assert.True(File.Exists(sidecar));
                Assert.Equal(expected.Skip(expected.Length-80).Take(40),index.All().Page(expected.Length-80,40));
                Assert.Equal(expected.Where(r=>r.Group=="архив1"&&r.Value>=100&&r.Value<110),
                    index.BetweenPrefix(new IComparable[]{"архив1"},100L,110L,includeHigh:false).Page(0,n));
            }
            using(var db=Open(path,true)) db.Append(new Row(n,"архив0",99999,true));
            rows.Add(new(n,"архив0",99999,true));
            using(var db=Open(path,true))
            {
                var index=db.Index("value");
                Assert.Equal(1L,index.Diagnostics().PersistentDirectoryLoads);
                Assert.Equal(1L,index.Diagnostics().ReplayedRows);
                Assert.Equal(Ordered(rows).Take(40),index.All().Page(0,40));
            }
            using(var db=Open(path,false)) Assert.Equal(Ordered(rows).Take(40),db.Index("value").All().Page(0,40));
        }
        finally {Directory.Delete(path,true);}
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("checksum")]
    [InlineData("stale")]
    [InlineData("truncate")]
    public void InvalidDirectoryFallsBackWithoutRebuildingCheckpoint(string damage)
    {
        string path=NewPath();
        var rows=Enumerable.Range(0,2000).Select(Item).ToList();
        try
        {
            using(var db=Open(path,true)){db.AddRange(rows);db.Index("value").Checkpoint();}
            using(var db=Open(path,true)) Assert.Equal(0L,db.Index("value").Diagnostics().PersistentDirectoryLoads);
            string sidecar=Checkpoint(path)+".blocks";
            var bytes=File.ReadAllBytes(sidecar);
            if(damage=="missing")File.Delete(sidecar);
            else if(damage=="checksum"){bytes[^1]^=1;File.WriteAllBytes(sidecar,bytes);}
            else if(damage=="truncate") File.WriteAllBytes(sidecar,bytes[..24]);
            else
            {
                using(var db=Open(path,true))
                {
                    var index=db.Index("value");
                    db.Append(new Row(2000,"архив0",99999,true));
                    rows.Add(new(2000,"архив0",99999,true));
                    index.Checkpoint();
                }
                File.WriteAllBytes(sidecar,bytes);
            }
            using(var db=Open(path,true))
            {
                var index=db.Index("value");
                Assert.Equal(0L,index.Diagnostics().PersistentDirectoryLoads);
                Assert.Equal(Ordered(rows).Length,index.Diagnostics().CheckpointVerifiedRows);
                Assert.Equal(0L,index.Diagnostics().StaticBuilds);
                Assert.Equal(Ordered(rows),index.All().Page(0,3000));
            }
            using var final=Open(path,true);
            Assert.Equal(1L,final.Index("value").Diagnostics().PersistentDirectoryLoads);
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void StaleVersionsReuseRankMapAndCorruptPayloadIsNeverAccepted()
    {
        string path=NewPath();
        var rows=Enumerable.Range(0,1000).Select(Item).ToDictionary(r=>r.Id);
        try
        {
            using(var db=Open(path,true)){db.AddRange(rows.Values);db.Index("value").Checkpoint();}
            using(var db=Open(path,true)) _=db.Index("value").Diagnostics();
            using(var db=Open(path,true))
            {
                db.Replace(rows[1]=rows[1] with {Included=false});
                db.Replace(rows[5]=rows[5] with {Included=true});
                db.Delete(2);rows.Remove(2);
            }
            using(var db=Open(path,true))
            {
                var index=db.Index("value");var diag=index.Diagnostics();
                Assert.Equal(1L,diag.PersistentDirectoryLoads);
                Assert.Equal(1L,diag.PersistentRankMapLoads);
                Assert.Equal(0L,diag.CheckpointVerifiedRows);
                Assert.Equal(2,diag.RemovedStaticRows);
                Assert.Equal(Ordered(rows.Values),index.All().Page(0,2000));
            }
            string file=Checkpoint(path);var bytes=File.ReadAllBytes(file);bytes[^1]^=1;File.WriteAllBytes(file,bytes);
            using var rebuilt=Open(path,true);
            Assert.Equal(Ordered(rows.Values),rebuilt.Index("value").All().Page(0,2000));
            Assert.Equal(0L,rebuilt.Index("value").Diagnostics().CheckpointLoads);
            Assert.Equal(1L,rebuilt.Index("value").Diagnostics().StaticBuilds);
        }
        finally {Directory.Delete(path,true);}
    }
}
