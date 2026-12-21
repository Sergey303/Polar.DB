using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDiskViewOrderTests
{
    private sealed record Row(int Id, string Category, int Score);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScalarViewOrderAndMobilePagesMatchMemory(bool diskIndexes)
    {
        string root = Directory.CreateTempSubdirectory("PolarDiskView-").FullName;
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var db = new DbSet<Row>(Path.Combine(root, "db"), options =>
            {
                if (diskIndexes) options.UseDiskBackedQueryIndexes();
                options.UseKey(x => x.Id).UseCompoundIndex("cover", i => i.By(x => x.Category).ThenBy(x => x.Score).ThenBy(x => x.Id));
            });
            db.AddRange(Enumerable.Range(0, 12003).Reverse().Select(i => new Row(i, new[] { "а", "a", "А", "" }[i % 4], i % 13)));
            foreach (var selection in new[] { db.Index("cover").All(), db.Query() })
            {
                var view = selection.View().OrderBy(x => x.Score, true).OrderBy(x => x.Category);
                var expected = view.Prepare();
                using (var actual = view.PrepareDiskBacked(scratch))
                {
                    Assert.Equal(expected.Count(), actual.Count());
                    Assert.Equal("external-scalar-view", actual.Diagnostics().OrderStrategy);
                    Assert.Equal(actual.Count() * 8, actual.Diagnostics().OffsetBytes);
                    foreach (int size in new[] { 5, 10, 25, 50, 100 })
                    foreach (int offset in new[] { 0, 5120, 12000, 12005 })
                        Assert.Equal(expected.Page(offset, size), actual.Page(offset, size));
                    Assert.Equal(expected.Page(0, 12003), actual.Page(0, 12003));
                    Assert.Empty(actual.Page(long.MaxValue, 5));
                }
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
                Assert.Throws<InvalidOperationException>(() => view.PrepareDiskBacked(scratch, maxRows: 1));
                Assert.Throws<OperationCanceledException>(() => view.PrepareDiskBacked(scratch, cancellation: new(true)));
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
            using var stale = db.Query().View().OrderBy(x => x.Score).PrepareDiskBacked(scratch);
            db.Append(new Row(12003, "a", 0));
            Assert.Throws<InvalidOperationException>(() => stale.Page(0, 5));
        }
        finally { Directory.Delete(root, true); }
    }
}
