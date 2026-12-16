using System.Diagnostics;
using Polar.DB.Typed;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedQueryBatchTests
{
    private readonly ITestOutputHelper _output;
    public TypedQueryBatchTests(ITestOutputHelper output) => _output=output;
    private sealed record Row(int Id,string Group,string Value);
    private static readonly string[] Names = {"id","group","value","reverse","compound","other"};
    private static DbSet<Row> Open(string path) => new(path,o=>o.UseKey(r=>r.Id)
        .UseDiskBackedQueryIndexes().UseIndex("id",r=>r.Id).UseIndex("group",r=>r.Group)
        .UseIndex("value",r=>r.Value)
        .UseCompoundIndex("reverse",i=>i.By(r=>r.Id,true))
        .UseCompoundIndex("compound",i=>i.By(r=>r.Group).ThenBy(r=>r.Value))
        .UseCompoundIndex("other",i=>i.By(r=>r.Value).ThenBy(r=>r.Group)));
    private static string NewPath()=>Path.Combine(Path.GetTempPath(),"PolarQueryBatch",Guid.NewGuid().ToString("N"));
    private static Row Item(int i)=>new(i,$"g{i%9}",$"{i:D8}-"+new string((char)('a'+i%26),200));
    private static long Payload(string path)=>new FileInfo(Directory.GetFiles(path,"data-00.bin",SearchOption.AllDirectories).Single()).Length-8;

    [Fact]
    public void SamePrefixIsHashedOnceAndEveryCheckpointIsValidated()
    {
        string path=NewPath();
        bool bench=Environment.GetEnvironmentVariable("POLAR_HASH_BATCH_BENCH")=="1";
        int n=bench?100_000:2000;
        try
        {
            using(var db=Open(path))
            {
                db.AddRange(Enumerable.Range(0,n).Select(Item));
                var result=db.CheckpointQueryIndexes(Names);
                Assert.Equal(Payload(path),result.SourceBytesRead);
                Assert.Equal(1,result.SourcePrefixReads);
                Assert.Equal(5,result.ReusedSourceDigests);
            }
            // Generate sidecars before comparison, so timings measure the same read path.
            using(var db=Open(path)) db.PrepareQueryIndexes(Names);
            var separate=new List<double>(); var batched=new List<double>();
            for(int i=0;i<(bench?3:1);i++)
            foreach(bool batch in i%2==0?new[]{false,true}:new[]{true,false})
            {
                using var db=Open(path);
                var clock=Stopwatch.StartNew();
                if(batch)
                {
                    var result=db.PrepareQueryIndexes(Names);
                    Assert.Equal(Payload(path),result.SourceBytesRead);
                    Assert.Equal(1,result.SourcePrefixReads);
                    Assert.Equal(5,result.ReusedSourceDigests);
                }
                else foreach(var name in Names) _=db.Index(name).Diagnostics();
                (batch?batched:separate).Add(clock.Elapsed.TotalMilliseconds);
                foreach(var name in Names)
                {
                    var index=db.Index(name);
                    Assert.Equal(1L,index.Diagnostics().CheckpointLoads);
                    Assert.Equal(1L,index.Diagnostics().PersistentDirectoryLoads);
                    Assert.Equal(n,index.All().Count());
                }
                Assert.Equal(Item(n-1),Assert.Single(db.Index("id").All().Page(n-1,1)));
            }
            _output.WriteLine($"rows={n} payload_bytes={Payload(path)} separate_ms={string.Join(", ",separate.Select(v=>v.ToString("F2")))} batch_ms={string.Join(", ",batched.Select(v=>v.ToString("F2")))}");
            // Corrupt one checkpoint only: a shared source digest must not bless it.
            var file=Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories).First();
            var bytes=File.ReadAllBytes(file);bytes[^1]^=1;File.WriteAllBytes(file,bytes);
            using var reopened=Open(path);
            reopened.PrepareQueryIndexes(Names);
            Assert.Equal(1,Names.Count(name=>reopened.Index(name).Diagnostics().StaticBuilds==1));
            Assert.All(Names,name=>Assert.Equal(n,reopened.Index(name).All().Count()));
        }
        finally {Directory.Delete(path,true);}
    }

    [Fact]
    public void DifferentTailsUseStreamingHashAndRestartForEarlierPrefix()
    {
        string path=NewPath();
        try
        {
            long first,second,third;
            using(var db=Open(path))
            {
                db.AddRange(Enumerable.Range(0,300).Select(Item));db.Index("id").Checkpoint();first=Payload(path);
                db.AddRange(Enumerable.Range(300,300).Select(Item));db.Index("group").Checkpoint();second=Payload(path);
                db.AddRange(Enumerable.Range(600,300).Select(Item));db.Index("value").Checkpoint();third=Payload(path);
                db.Index("other").Checkpoint();
            }
            using(var db=Open(path))
            {
                var result=db.PrepareQueryIndexes(new[]{"id","group","value","other"});
                Assert.Equal(third,result.SourceBytesRead);
                Assert.Equal(3,result.SourcePrefixReads);
                Assert.Equal(1,result.ReusedSourceDigests);
                Assert.All(new[]{"id","group","value","other"},name=>Assert.Equal(1L,db.Index(name).Diagnostics().CheckpointLoads));
            }
            using(var db=Open(path))
            {
                var result=db.PrepareQueryIndexes(new[]{"value","id","group","other"});
                Assert.Equal(third+second,result.SourceBytesRead);
                Assert.Equal(3,result.SourcePrefixReads);
                Assert.Equal(1,result.ReusedSourceDigests);
                Assert.All(new[]{"id","group","value","other"},name=>Assert.Equal(900,db.Index(name).All().Count()));
                Assert.Throws<ArgumentException>(()=>db.PrepareQueryIndexes(new[]{"id","unknown"}));
                using var cancelled=new CancellationTokenSource();cancelled.Cancel();
                Assert.Throws<OperationCanceledException>(()=>db.PrepareQueryIndexes(new[]{"id"},cancelled.Token));
                db.Append(Item(900));
                var saved=db.CheckpointQueryIndexes(new[]{"id","value"});
                Assert.Equal(Payload(path),saved.SourceBytesRead);
                Assert.Equal(1,saved.ReusedSourceDigests);
                Assert.True(first<second && second<third);
            }
            using var final=Open(path);
            final.PrepareQueryIndexes(new[]{"id","value"});
            Assert.Equal(901,final.Index("id").All().Count());
            Assert.Equal(1L,final.Index("value").Diagnostics().CheckpointLoads);
        }
        finally {Directory.Delete(path,true);}
    }
}
