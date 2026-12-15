using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDiskIndexTests
{
    private sealed record Row(int Id, string Group, string Raw, bool Included);
    private static DbSet<Row> Open(string path, bool disk, Func<Row,long>? compute = null)
    {
        return new(path, o =>
        {
            if (disk) o.UseDiskBackedQueryIndexes();
            o.EnableDeletion().UseKey(x => x.Id)
                .UseCompoundIndex("values", i => i.Where("included-v1", r => r.Included)
                    .By(r => r.Group).ThenByComputed("value", "long-v1", compute ?? (r => long.Parse(r.Raw)),
                        descending: true).ThenBy(r => r.Id))
                .UseIndex("id", r => r.Id);
        });
    }
    private static string NewPath() => Path.Combine(Path.GetTempPath(), "PolarDiskIndex", Guid.NewGuid().ToString("N"));
    private static Row[] Ordered(IEnumerable<Row> rows) => rows.Where(r => r.Included)
        .OrderBy(r => r.Group, StringComparer.Ordinal).ThenByDescending(r => long.Parse(r.Raw)).ThenBy(r => r.Id).ToArray();

    [Fact]
    public void LegacyCheckpointSupportsBoundedDeepPagesAndComputedKeys()
    {
        string path = NewPath();
        var rows = Enumerable.Range(0, 50_000)
            .Select(i => new Row(i, i % 2 == 0 ? "архив" : "photo", (i % 1000).ToString(), true)).ToArray();
        try
        {
            using (var db = Open(path, false))
            {
                db.AddRange(rows);
                db.Index("values").Checkpoint();
            }
            int calls = 0;
            using (var db = Open(path, true, r => { calls++; return long.Parse(r.Raw); }))
            {
                var index = db.Index("values");
                var initial = index.Diagnostics();
                Assert.True(initial.FileBacked);
                Assert.Equal(50_000, initial.StaticRows);
                Assert.Equal(391, initial.DiskDirectoryEntries);
                Assert.Equal(0, initial.ResidentStaticRows);
                Assert.Equal(1L, initial.CheckpointLoads);
                var expected = Ordered(rows);
                var keys = index.All().PageIndexKeys("values", 40_000, 40, "Id", "value");
                Assert.Equal(50_000L, keys.Total);
                Assert.Equal(expected.Skip(40_000).Take(40).Select(r => r.Id), keys.Items.Select(k => (int)k[0]));
                var page = index.All().Page(40_000, 40);
                Assert.Equal(expected.Skip(40_000).Take(40), page);
                var after = index.Diagnostics();
                Assert.InRange(after.ResidentStaticRows, 1, 512);
                Assert.InRange(after.DiskDecodedRows, 1L, 256L);
                Assert.Equal(0, calls);
                var range = index.BetweenPrefix(new IComparable[]{"архив"}, 200L, 300L, includeHigh:false);
                Assert.Equal(expected.Where(r => r.Group == "архив" && long.Parse(r.Raw) is >= 200 and < 300).Take(40),
                    range.Page(0,40));
                Assert.InRange(index.Diagnostics().ResidentStaticRows, 1, 512);
                index.Checkpoint();
                Assert.True(index.Diagnostics().FileBacked);
            }
            using var memory = Open(path, false);
            Assert.Equal(Ordered(rows).Skip(40_000).Take(40), memory.Index("values").All().Page(40_000,40));
            Assert.False(memory.Index("values").Diagnostics().FileBacked);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void DiskBackedCheckpointReplaysReplacementsDeletionsAndPartialTransitions()
    {
        string path = NewPath();
        var rows = Enumerable.Range(0, 2048).ToDictionary(i => i,
            i => new Row(i, "g", i.ToString(), i % 2 == 0));
        try
        {
            using (var db = Open(path, true))
            {
                db.AddRange(rows.Values);
                var index = db.Index("values");
                index.Checkpoint();
                var prepared = index.All().Prepare();
                index.Checkpoint();
                index.Rebuild();
                Assert.Equal(Ordered(rows.Values).Skip(700).Take(40), prepared.Page(700,40));
                index.Checkpoint();
                db.Replace(rows[0] = rows[0] with { Included = false });
                db.Replace(rows[1] = rows[1] with { Included = true, Raw = "5000" });
                db.Replace(rows[2] = rows[2] with { Raw = "6000" });
                db.Replace(rows[3] = rows[3] with { Raw = "9999" });
                db.Delete(4); rows.Remove(4);
                db.Append(rows[2048] = new(2048,"g","7000",true));
                Assert.Equal(Ordered(rows.Values),index.All().Page(0,3000));
                Assert.Throws<InvalidOperationException>(() => prepared.Page(0,1));
            }
            using (var db = Open(path, true))
            {
                var index = db.Index("values");
                Assert.Equal(Ordered(rows.Values),index.All().Page(0,3000));
                var diag = index.Diagnostics();
                Assert.True(diag.FileBacked);
                Assert.Equal(1L,diag.CheckpointLoads);
                Assert.Equal(0L,diag.StaticBuilds);
                Assert.Equal(6L,diag.ReplayedRows);
                Assert.Equal(3,diag.RemovedStaticRows);
                Assert.Equal(3,diag.DynamicRows);
                index.Checkpoint();
                Assert.Equal(0,index.Diagnostics().DynamicRows);
            }
            using var reopened = Open(path, true);
            Assert.Equal(Ordered(rows.Values),reopened.Index("values").All().Page(0,3000));
        }
        finally { Directory.Delete(path,true); }
    }

    [Fact]
    public void CorruptDiskCheckpointFallsBackToSource()
    {
        string path = NewPath();
        try
        {
            using (var db = Open(path,true))
            {
                db.Append(new Row(1,"g","42",true));
                db.Index("values").Checkpoint();
            }
            var file = Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories).Single();
            var bytes = File.ReadAllBytes(file);
            bytes[^1] ^= 1;
            File.WriteAllBytes(file,bytes);
            using var reopened = Open(path,true);
            Assert.Equal(1,Assert.Single(reopened.Index("values").All().Page(0,10)).Id);
            Assert.False(reopened.Index("values").Diagnostics().FileBacked);
            Assert.Equal(1L,reopened.Index("values").Diagnostics().StaticBuilds);
            reopened.Index("values").Checkpoint();
            Assert.True(reopened.Index("values").Diagnostics().FileBacked);
        }
        finally { Directory.Delete(path,true); }
    }
}
