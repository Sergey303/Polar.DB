using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedDiskIndexBenchmarkTests
{
    private readonly ITestOutputHelper output;
    public TypedDiskIndexBenchmarkTests(ITestOutputHelper output) => this.output = output;
    private sealed record Row(int Id, string Cassette, string Predicate, string Value);
    private static DbSet<Row> Open(string path,bool disk) => new(path,o =>
    {
        if(disk) o.UseDiskBackedQueryIndexes();
        o.UseKey(x=>x.Id).EnableDeletion()
            .UseCompoundIndex("value",i=>i.By(x=>x.Cassette).ThenBy(x=>x.Predicate)
                .ThenByComputed("normalized","upper-v1",x=>x.Value.ToUpperInvariant()).ThenBy(x=>x.Id));
    });

    [Fact]
    public void CompareDiskAndMemoryQueryWorkloads()
    {
        // Explicitly opt in to the larger exploratory benchmark.
        if(Environment.GetEnvironmentVariable("POLAR_DISK_BENCH")!="1") return;
        int n=200_000;
        string path=Path.Combine(Path.GetTempPath(),"PolarDiskBench",Guid.NewGuid().ToString("N"));
        try
        {
            Row Item(int i)=>new(i,$"c{i%8:D2}",$"p{i%5:D2}",$"value-{(i*7919L)%n:D8}-архив-{i%17:D2}");
            using(var db=Open(path,false))
            {
                db.AddRange(Enumerable.Range(0,n).Select(Item));
                db.Index("value").Checkpoint();
            }
            output.WriteLine($"Rows={n}; random pages=100x40; ranges=100x40; scan={n}; alternating pairs=3; warm filesystem (no cache drops)");
            long? reference=null;
            void Run(bool disk,int round,bool tail)
            {
                GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
                long memory=GC.GetTotalMemory(true);
                var clock=Stopwatch.StartNew();
                using var db=Open(path,disk);
                double tableMs=clock.Elapsed.TotalMilliseconds;
                var index=db.Index("value");
                clock.Restart();
                var initial=index.Diagnostics();
                double indexMs=clock.Elapsed.TotalMilliseconds;
                Assert.Equal(1L,initial.CheckpointLoads);
                Assert.Equal(disk,initial.FileBacked);
                long retained=GC.GetTotalMemory(true)-memory;
                long sum=0;
                var random=new Random(1729);
                // Warm the call sites; the timed pages have a separate fixed sequence.
                _=index.All().PageIndexKeys("value",100,40,"Id");
                _=index.Equal("c00","p00").PageIndexKeys("value",0,40,"Id");
                clock.Restart();
                for(int i=0;i<100;i++)
                    foreach(var row in index.All().PageIndexKeys("value",random.Next(0,n-140),40,"Id").Items)
                        sum+= (int)row[0];
                double pages=clock.Elapsed.TotalMilliseconds;
                clock.Restart();
                for(int i=0;i<100;i++)
                    foreach(var row in index.Equal($"c{i%8:D2}",$"p{i%5:D2}").PageIndexKeys("value",100,40,"Id").Items)
                        sum+=(int)row[0];
                double ranges=clock.Elapsed.TotalMilliseconds;
                clock.Restart();
                long scanCount=0;
                var all=index.All();
                for(long offset=0;;offset+=512)
                {
                    var page=all.PageIndexKeys("value",offset,512,"Id");
                    foreach(var row in page.Items) sum+=(int)row[0];
                    scanCount+=page.Items.Count;
                    if(offset+page.Items.Count>=page.Total) break;
                }
                double scan=clock.Elapsed.TotalMilliseconds;
                Assert.Equal(n-(tail?50:0),scanCount);
                if(reference==null) reference=sum;
                else Assert.Equal(reference.Value,sum);
                var diag=index.Diagnostics();
                output.WriteLine(FormattableString.Invariant(
                    $"tail={tail} round={round} disk={disk} table_ms={tableMs:F2} index_ms={indexMs:F2} managed_delta_mib={retained/1048576.0:F2} pages_ms={pages:F2} ranges_ms={ranges:F2} scan_ms={scan:F2} resident={diag.ResidentStaticRows} blocks={diag.DiskBlockReads} replay={diag.ReplayedRows} removed={diag.RemovedStaticRows} checksum={sum}"));
            }
            // JIT warm-up, then alternate ordering on the same immutable checkpoint.
            Run(false,-1,false);Run(true,-1,false);
            for(int i=0;i<3;i++){Run(i%2==1,i,false);Run(i%2==0,i,false);}
            using(var db=Open(path,false))
            {
                for(int i=0;i<50;i++) db.Replace(Item(i) with {Value="updated-"+i});
                for(int i=50;i<100;i++) db.Delete(i);
            }
            reference=null;
            for(int i=0;i<3;i++){Run(i%2==0,i,true);Run(i%2==1,i,true);}
        }
        finally {Directory.Delete(path,true);}
    }
}
