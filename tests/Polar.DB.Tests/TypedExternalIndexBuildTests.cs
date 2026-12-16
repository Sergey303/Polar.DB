using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedExternalIndexBuildTests
{
    private readonly ITestOutputHelper _output;
    public TypedExternalIndexBuildTests(ITestOutputHelper output) => _output = output;
    private sealed record Row(int Id,string Group,string Value,bool Included);
    private static DbSet<Row> Open(string path,bool disk,Func<Row,string>? compute=null) => new(path,o=>
    {
        if(disk) o.UseDiskBackedQueryIndexes();
        o.UseKey(r=>r.Id).EnableDeletion().UseCompoundIndex("values",i=>i
            .Where("included-v1",r=>r.Included).By(r=>r.Group)
            .ThenByComputed("normalized","upper-v1",compute??(r=>r.Value.ToUpperInvariant()),descending:true)
            .ThenBy(r=>r.Id));
    });
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarExternalBuild",Guid.NewGuid().ToString("N"));
    private static Row Item(int i)=>new(i,$"c{i%7}",$"архив-{i%311:D4}-{(i%3==0?"а":"Б")}",i%7!=0);
    private static IEnumerable<string> Scratch(string path)=>Directory.EnumerateFileSystemEntries(path,"*.sort-*",SearchOption.AllDirectories);

    [Fact]
    public void MultiPassBuildMatchesMemoryAndReopensWithNoRecomputation()
    {
        string path=NewPath();
        int count=Environment.GetEnvironmentVariable("POLAR_EXTERNAL_BUILD_BENCH")=="1"?300_000:80_000;
        try
        {
            using(var db=Open(path,false)) db.AddRange(Enumerable.Range(0,count).Select(Item));
            int[]? expected=null;
            // Fresh lazy builds, no checkpoint before either mode.
            foreach(bool disk in new[]{false,true})
            {
                using var db=Open(path,disk);
                var clock=Stopwatch.StartNew();
                var index=db.Index("values");
                var diag=index.Diagnostics();
                double buildMs=clock.Elapsed.TotalMilliseconds;
                Assert.Equal(disk,diag.FileBacked);
                Assert.Equal(1L,diag.StaticBuilds);
                if(disk)
                {
                    Assert.InRange(diag.ExternalBuildPeakRows,1,4096);
                    Assert.True(diag.ExternalBuildRuns>16);
                    Assert.True(diag.ExternalBuildMergePasses>=2);
                    Assert.Equal(0,diag.ResidentStaticRows);
                    Assert.Equal((diag.StaticRows+127)/128,diag.DiskDirectoryEntries);
                    Assert.Empty(Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories));
                }
                else Assert.Equal(diag.StaticRows,diag.ResidentStaticRows);
                var ids=new List<int>();
                for(long offset=0;offset<diag.StaticRows;offset+=512)
                    ids.AddRange(index.All().PageIndexKeys("values",offset,512,"Id").Items.Select(r=>(int)r[0]));
                if(expected==null) expected=ids.ToArray();
                else Assert.Equal(expected,ids);
                _output.WriteLine(FormattableString.Invariant($"disk={disk} rows={diag.StaticRows} build_ms={buildMs:F2} resident={diag.ResidentStaticRows} fences={diag.DiskDirectoryEntries} runs={diag.ExternalBuildRuns} merge_passes={diag.ExternalBuildMergePasses} peak_sort_rows={diag.ExternalBuildPeakRows}"));
                if(disk)
                {
                    var prepared=index.All().Prepare();
                    index.Checkpoint();
                    Assert.Equal(expected.Skip(30_000).Take(40),prepared.Page(30_000,40).Select(r=>r.Id));
                    index.Rebuild();
                    Assert.Equal(expected.Skip(30_000).Take(40),index.All().Page(30_000,40).Select(r=>r.Id));
                }
            }
            Assert.Empty(Scratch(path));
            int calls=0;
            using(var reopened=Open(path,true,r=>{calls++;return r.Value.ToUpperInvariant();}))
            {
                var index=reopened.Index("values");
                Assert.Equal(expected!.Skip(30_000).Take(40),index.All().Page(30_000,40).Select(r=>r.Id));
                Assert.Equal(0,calls);
                Assert.Equal(1L,index.Diagnostics().CheckpointLoads);
            }
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void FailedBuildCleansRunsAndCanRetryWithoutPublishingCheckpoint()
    {
        string path=NewPath();
        try
        {
            using(var db=Open(path,false)) db.AddRange(Enumerable.Range(0,12_000).Select(Item));
            bool fail=true;
            int calls=0;
            using(var db=Open(path,true,r=>
            {
                if(fail&&++calls==5000) throw new InvalidOperationException("Injected key failure");
                return r.Value.ToUpperInvariant();
            }))
            {
                Assert.Throws<InvalidOperationException>(()=>db.Index("values").Diagnostics());
                Assert.Empty(Scratch(path));
                Assert.Empty(Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories));
                fail=false;
                var index=db.Index("values");
                Assert.Equal(Enumerable.Range(0,12_000).Count(i=>Item(i).Included),index.All().Count());
                Assert.True(index.Diagnostics().FileBacked);
                index.Checkpoint();
            }
            Assert.Empty(Scratch(path));
        }
        finally {Directory.Delete(path,true);}
    }
    [Fact]
    public void DisposeRemovesTemporaryBackingsEvenAfterOldSnapshotsAreCollected()
    {
        string path=NewPath();
        try
        {
            using(var db=Open(path,true))
            {
                db.AddRange(Enumerable.Range(0,100).Select(Item));
                var index=db.Index("values");
                for(int i=0;i<4;i++)
                {
                    index.Rebuild();
                    index.Checkpoint();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            }
            Assert.Empty(Scratch(path));
        }
        finally {Directory.Delete(path,true);}
    }
}
