using Polar.DB.Typed;
using Polar.DB.Typed.Runtime;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDiskSelectionOptimizationTests
{
    private sealed record Row(int Id, int Score, bool Included);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DenseAndSparseOrderingWithMutationsAndPartialIndex(bool disk)
    {
        string root = Path.Combine(Path.GetTempPath(), "PolarDiskOrder", Guid.NewGuid().ToString("N"));
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var db = new DbSet<Row>(Path.Combine(root, "db"), o =>
            {
                if (disk) o.UseDiskBackedQueryIndexes();
                o.EnableDeletion().UseKey(x => x.Id).UseIndex("id", x => x.Id)
                    .UseCompoundIndex("score", i => i.By(x => x.Score, descending: true).ThenBy(x => x.Id))
                    .UseCompoundIndex("partial", i => i.Where("included-v1", x => x.Included)
                        .By(x => x.Score).ThenBy(x => x.Id));
            });
            db.AddRange(Enumerable.Range(0, 10000).Select(i => new Row(i, i % 83, i % 2 == 0)));
            db.Index("score").Checkpoint();
            db.Index("partial").Checkpoint();
            db.Replace(new Row(3, 999, true));
            db.Delete(4);
            db.Append(new Row(10000, 1000, true));
            foreach (int last in new[] { 20, 2000, 8000 })
            {
                var query = db.Index("id").Between(0, last).OrderByIndex("score");
                using var prepared = query.PrepareDiskBacked(scratch);
                Assert.Equal(query.Page(0, 10001), prepared.Page(0, 10001));
                Assert.Equal(last == 8000 || (disk && last == 2000) ? "index-scan-merge" : "rank-probes",
                    prepared.Diagnostics().OrderStrategy);
            }
            Assert.Throws<InvalidOperationException>(() => db.Index("id").Between(0, 8000)
                .OrderByIndex("partial").PrepareDiskBacked(scratch));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void IntermediateFilesReleasedDuringComposition()
    {
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PolarDiskOrder",
            Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using (var scope = new OffsetSpillScope(scratch, default))
            {
                var result = scope.Store(Enumerable.Range(0, 2000).Select(i => (long)i), sorted: true);
                for (int step = 0; step < 12; step++)
                {
                    var other = scope.Store(Enumerable.Range(0, 2000).Select(i => (long)i), sorted: true);
                    result = scope.Combine(result, other, OffsetSetOperation.Union);
                    Assert.Equal(2000, result.Count);
                    Assert.Single(Directory.EnumerateFiles(scratch));
                }
                Assert.Equal(24, scope.ReleasedOffsetFiles);
                Assert.Equal(3L * 2000 * sizeof(long), scope.PeakOffsetBytes);
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, true); }
    }
}
