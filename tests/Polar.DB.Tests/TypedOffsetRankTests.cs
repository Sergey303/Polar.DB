using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedOffsetRankTests
{
    private readonly ITestOutputHelper _output;
    public TypedOffsetRankTests(ITestOutputHelper output) => _output=output;
    private sealed record Row(int Id,string Group,string Raw,bool Included);
    private static DbSet<Row> Open(string path,Func<Row,long>? compute=null) => new(path,o=>o
        .UseDiskBackedQueryIndexes().EnableDeletion().UseKey(r=>r.Id)
        .UseCompoundIndex("values",i=>i.Where("included-v1",r=>r.Included).By(r=>r.Group)
            .ThenByComputed("value","long-v1",compute??(r=>long.Parse(r.Raw)),descending:true).ThenBy(r=>r.Id)));
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarOffsetRanks",Guid.NewGuid().ToString("N"));
    private static Row Item(int i)=>new(i,$"архив{i%3}",((i*7919L)%1009).ToString(),i%5!=0);
    private static Row[] Ordered(IEnumerable<Row> rows)=>rows.Where(r=>r.Included).OrderBy(r=>r.Group,StringComparer.Ordinal)
        .ThenByDescending(r=>long.Parse(r.Raw)).ThenBy(r=>r.Id).ToArray();
    private static string RankFile(string path)=>Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories).Single()+".ranks";

    [Fact]
    public void SparseReplayMatchesFullScanWithPartialTransitionsAndHistoricalOffsets()
    {
        string path=NewPath();
        bool bench=Environment.GetEnvironmentVariable("POLAR_RANK_BENCH")=="1";
        int n=bench?300_000:12_000;
        int changes=bench?100:40;
        var rows=Enumerable.Range(0,n).Select(Item).ToDictionary(r=>r.Id);
        try
        {
            using(var db=Open(path)){db.AddRange(rows.Values);db.Index("values").Checkpoint();}
            using(var db=Open(path)) _=db.Index("values").Diagnostics();
            string file=RankFile(path);
            Assert.True(File.Exists(file));
            using(var db=Open(path))
            {
                for(int i=0;i<changes;i++)
                {
                    if(i%4==0){db.Delete(i);rows.Remove(i);}
                    else db.Replace(rows[i]=rows[i] with {Raw=(10000+i).ToString(),Included=i%4!=1});
                }
                db.Append(rows[n]=new(n,"архив0","99999",true));
                db.Replace(rows[n]=rows[n] with {Raw="99998"});
            }
            var expected=Ordered(rows.Values);
            var slow=new List<double>();var fast=new List<double>();
            void Run(bool sparse)
            {
                if(!sparse) File.Delete(file);
                int calls=0;
                using var db=Open(path,r=>{calls++;return long.Parse(r.Raw);});
                var clock=Stopwatch.StartNew();
                var index=db.Index("values");
                var diag=index.Diagnostics();
                (sparse?fast:slow).Add(clock.Elapsed.TotalMilliseconds);
                Assert.Equal(sparse?1L:0L,diag.PersistentRankMapLoads);
                Assert.Equal(sparse?0L:n-n/5,diag.CheckpointVerifiedRows);
                Assert.Equal(1L,diag.CheckpointLoads);
                Assert.Equal(0L,diag.StaticBuilds);
                Assert.Equal(changes+2L,diag.ReplayedRows);
                Assert.Equal(expected.Length,index.All().Count());
                Assert.InRange(calls,1,changes+2);
                foreach(int offset in new[]{0,123,expected.Length-40})
                    Assert.Equal(expected.Skip(offset).Take(40),index.All().Page(offset,40));
                if(!bench) Assert.Equal(expected,index.All().Page(0,expected.Length));
            }
            for(int round=0;round<(bench?3:1);round++){Run(false);Run(true);}
            _output.WriteLine($"rows={n-n/5} changes={changes} full_ms={string.Join(", ",slow.Select(v=>v.ToString("F2")))} sparse_ms={string.Join(", ",fast.Select(v=>v.ToString("F2")))} map_bytes={new FileInfo(file).Length}");
            using(var db=Open(path)) db.Index("values").Checkpoint();
            // The old map belongs to a different checkpoint. A new full
            // validation followed by fast reopen must ignore historical offsets.
            using(var db=Open(path)) Assert.Equal(expected.Take(40),db.Index("values").All().Page(0,40));
            using(var db=Open(path))
            {
                var index=db.Index("values");
                Assert.Equal(1L,index.Diagnostics().PersistentDirectoryLoads);
                Assert.Equal(0,index.Diagnostics().RemovedStaticRows);
                Assert.Equal(expected.Length,index.All().Count());
            }
        }
        finally {Directory.Delete(path,true);}
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("truncate")]
    [InlineData("foreign")]
    public void BrokenRankSidecarFallsBackAndRepairs(string damage)
    {
        string path=NewPath(),other=NewPath();
        try
        {
            using(var db=Open(path)){db.AddRange(Enumerable.Range(0,2000).Select(Item));db.Index("values").Checkpoint();}
            using(var db=Open(path)) _=db.Index("values").Diagnostics();
            string file=RankFile(path);
            if(damage=="foreign")
            {
                using(var db=Open(other)){db.AddRange(Enumerable.Range(0,2000).Select(i=>Item(i) with {Raw=(i+1).ToString()}));db.Index("values").Checkpoint();}
                using(var db=Open(other)) _=db.Index("values").Diagnostics();
                File.Copy(RankFile(other),file,true);
            }
            else
            {
                var bytes=File.ReadAllBytes(file);
                if(damage=="checksum"){bytes[^1]^=1;File.WriteAllBytes(file,bytes);}
                else File.WriteAllBytes(file,bytes[..20]);
            }
            using(var db=Open(path)){db.Delete(1);db.Replace(Item(5) with {Included=true,Raw="99999"});}
            var expected=Ordered(Enumerable.Range(0,2000).Where(i=>i!=1).Select(i=>i==5?Item(i) with {Included=true,Raw="99999"}:Item(i)));
            using(var db=Open(path))
            {
                var index=db.Index("values");
                Assert.Equal(0L,index.Diagnostics().PersistentRankMapLoads);
                Assert.Equal(1600L,index.Diagnostics().CheckpointVerifiedRows);
                Assert.Equal(expected,index.All().Page(0,2000));
            }
            using(var db=Open(path))
            {
                var index=db.Index("values");
                Assert.Equal(1L,index.Diagnostics().PersistentRankMapLoads);
                Assert.Equal(expected,index.All().Page(0,2000));
            }
        }
        finally{Directory.Delete(path,true);if(Directory.Exists(other))Directory.Delete(other,true);}
    }
    [Fact]
    public void ManyStaleOffsetsUseFullScanEvenWithValidMap()
    {
        string path=NewPath();
        try
        {
            using(var db=Open(path)){db.AddRange(Enumerable.Range(0,2000).Select(Item));db.Index("values").Checkpoint();}
            using(var db=Open(path)) _=db.Index("values").Diagnostics();
            using(var db=Open(path)) for(int i=0;i<100;i++) db.Delete(i);
            using var reopened=Open(path);
            var index=reopened.Index("values");
            Assert.Equal(0L,index.Diagnostics().PersistentRankMapLoads);
            Assert.Equal(1600L,index.Diagnostics().CheckpointVerifiedRows);
            Assert.Equal(Ordered(Enumerable.Range(100,1900).Select(Item)),index.All().Page(0,2000));
        }
        finally {Directory.Delete(path,true);}
    }
}
