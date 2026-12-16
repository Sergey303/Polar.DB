using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedQueryCheckpointTests
{
    private sealed record Row(int Id, string Group, long Date, Guid Tag, bool Missing);
    private static DbSet<Row> Open(string path, bool descending = false, bool disk = false) => new(path, o =>
    {
        if (disk) o.UseDiskBackedQueryIndexes();
        o.UseKey(x => x.Id).UseCompoundIndex("gallery", i => i.By(x => x.Group).ThenBy(x => x.Missing)
            .ThenBy(x => x.Date, descending).ThenBy(x => x.Tag).ThenBy(x => x.Id));
    });

    private static Row Item(int id, long date) => new(id, "архив", date, new Guid(id,0,0,new byte[8]), id % 7 == 0);
    private static Row[] Ordered(IEnumerable<Row> rows, bool descending = false)
    {
        var order = rows.OrderBy(x => x.Group, StringComparer.Ordinal).ThenBy(x => x.Missing);
        return (descending ? order.ThenByDescending(x => x.Date) : order.ThenBy(x => x.Date))
            .ThenBy(x => x.Tag).ThenBy(x => x.Id).ToArray();
    }
    private static string NewPath() => Path.Combine(Path.GetTempPath(), "PolarQueryCheckpoint", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckpointReopensAndReplaysOnlyTailAcrossMultipleReopens(bool disk)
    {
        string path = NewPath();
        var rows = Enumerable.Range(0, 3000).Select(i => Item(i, (long)i * 2)).ToList();
        try
        {
            using (var db = Open(path, disk: disk))
            {
                db.AddRange(rows);
                var index = db.Index("gallery");
                var prepared = index.All().Prepare();
                index.Checkpoint();
                Assert.Equal(Ordered(rows).Take(12), prepared.Page(0,12));
                Assert.Equal(3000, index.Diagnostics().StaticRows);
                db.Append(Item(3000, -1)); rows.Add(Item(3000,-1));
            }
            for (int round = 0; round < 3; round++)
            {
                using var db = Open(path, disk: disk);
                var index = db.Index("gallery");
                var diag = index.Diagnostics();
                Assert.Equal(1L, diag.CheckpointLoads);
                Assert.Equal(disk, diag.FileBacked);
                Assert.Equal(0L, diag.StaticBuilds);
                Assert.Equal(3000, diag.StaticRows);
                Assert.Equal(round + 1, diag.DynamicRows);
                Assert.Equal(round + 1, diag.ReplayedRows);
                Assert.Equal(Ordered(rows).Skip(2000).Take(40), index.All().Page(2000,40));
                Assert.Equal(rows.Count, index.Equal("архив").Count());
                var next = Item(rows.Count, long.MaxValue - round);
                db.Append(next); rows.Add(next);
            }
            using (var db = Open(path, disk: disk))
            {
                var index = db.Index("gallery");
                Assert.Equal(4, index.Diagnostics().DynamicRows);
                index.Checkpoint();
                Assert.Equal(rows.Count, index.Diagnostics().StaticRows);
                Assert.Equal(0, index.Diagnostics().DynamicRows);
            }
            using var final = Open(path, disk: disk);
            Assert.Equal(Ordered(rows), final.Index("gallery").All().Page(0,rows.Count));
            Assert.Equal(0L, final.Index("gallery").Diagnostics().ReplayedRows);
        }
        finally { Directory.Delete(path,true); }
    }

    [Theory]
    [InlineData("truncate", false)]
    [InlineData("truncate", true)]
    [InlineData("checksum", false)]
    [InlineData("checksum", true)]
    [InlineData("definition", false)]
    [InlineData("definition", true)]
    [InlineData("foreign-data", false)]
    [InlineData("foreign-data", true)]
    public void InvalidCheckpointRebuildsFromAuthoritativeSequence(string damage, bool disk)
    {
        string path = NewPath(), other = NewPath();
        var rows = Enumerable.Range(0, 25).Select(i => Item(i, i * 5)).ToArray();
        try
        {
            using (var db = Open(path, disk: disk))
            {
                db.AddRange(rows); db.Index("gallery").Checkpoint();
            }
            string file = Directory.GetFiles(path, "*.qidx", SearchOption.AllDirectories).Single();
            if (damage == "truncate")
            {
                using var stream = File.OpenWrite(file); stream.SetLength(40);
            }
            else if (damage == "checksum")
            {
                var bytes = File.ReadAllBytes(file); bytes[90] ^= 1; File.WriteAllBytes(file,bytes);
            }
            else if (damage == "foreign-data")
            {
                using (var db = Open(other, disk: disk))
                {
                    db.AddRange(rows.Select(r => r with { Date = -r.Date }));
                    db.Index("gallery").Checkpoint();
                }
                File.Copy(Directory.GetFiles(other,"*.qidx",SearchOption.AllDirectories).Single(),file,true);
            }
            bool descending = damage == "definition";
            using var reopened = Open(path, descending, disk);
            var index = reopened.Index("gallery");
            Assert.Equal(Ordered(rows,descending),index.All().Page(0,100));
            Assert.Equal(0L,index.Diagnostics().CheckpointLoads);
            Assert.Equal(1L,index.Diagnostics().StaticBuilds);
        }
        finally
        {
            Directory.Delete(path,true);
            if (Directory.Exists(other)) Directory.Delete(other,true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyCheckpointAndInterruptedTemporaryFileAreSafe(bool disk)
    {
        string path = NewPath();
        try
        {
            using (var db = Open(path, disk: disk))
            {
                db.Index("gallery").Checkpoint();
                db.Append(Item(0,99));
            }
            string file = Directory.GetFiles(path,"*.qidx",SearchOption.AllDirectories).Single();
            File.WriteAllBytes(file + ".interrupted.tmp", new byte[12]);
            for(int round=0;round<2;round++)
            {
                using var reopened = Open(path, disk: disk);
                var index = reopened.Index("gallery");
                Assert.Equal(Item(0,99),Assert.Single(index.All().Page(0,10)));
                Assert.Equal(1L,index.Diagnostics().CheckpointLoads);
                Assert.Equal(0,index.Diagnostics().StaticRows);
                Assert.Equal(1,index.Diagnostics().DynamicRows);
                Assert.Equal(disk && round==1 ? 1L : 0L,index.Diagnostics().PersistentDirectoryLoads);
            }
        }
        finally { Directory.Delete(path,true); }
    }
}
