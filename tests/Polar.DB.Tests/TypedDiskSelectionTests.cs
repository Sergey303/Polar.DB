using Polar.DB.Typed;
using Polar.DB.Typed.Runtime;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDiskSelectionTests
{
    private sealed record Row(int Id, int Group, int Score);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComposedSelectionsMatchMemoryOrderAndReleaseScratch(bool diskIndexes)
    {
        string root = Path.Combine(Path.GetTempPath(), "PolarDiskSelection", Guid.NewGuid().ToString("N"));
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var db = new DbSet<Row>(Path.Combine(root, "db"), o =>
            {
                if (diskIndexes) o.UseDiskBackedQueryIndexes();
                o.UseKey(x => x.Id).UseIndex("group", x => x.Group)
                    .UseCompoundIndex("score", i => i.By(x => x.Score, descending: true).ThenBy(x => x.Id));
            });
            db.AddRange(Enumerable.Range(0, 12000).Select(i => new Row(i, i % 4, i % 71)));
            var first = db.Index("group").In(new[] { 0, 1, 1 });
            var second = db.Query().In(x => x.Group, new[] { 1, 2, 2 });
            var queries = new[] { first.Intersect(second), first.Union(second), first.Except(second),
                first.Except(first), first.Union(second).Except(db.Index("group").Equal(1)) };
            foreach (var query in queries)
            {
                foreach (var ordered in new[] { query, query.OrderByIndex("score") })
                {
                    var expected = ordered.Prepare();
                    using (var disk = ordered.PrepareDiskBacked(scratch))
                    {
                        Assert.Equal(expected.Count(), disk.Count());
                        Assert.Equal(expected.Page(0, 12000), disk.Page(0, 12000));
                        Assert.Equal(expected.Page(2500, 23), disk.Page(2500, 23));
                        Assert.Equal(expected.Count() * sizeof(long), disk.Diagnostics().OffsetBytes);
                        Assert.True(disk.Diagnostics().FileBacked);
                        Assert.Empty(disk.Page(long.MaxValue, 1));
                    }
                    Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
                }
            }
            Assert.Throws<NotSupportedException>(() => first.SemiJoin(x => x.Group, second, x => x.Group)
                .PrepareDiskBacked(scratch));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            using var range = db.Index("group").Equal(1).PrepareDiskBacked(scratch);
            Assert.False(range.Diagnostics().FileBacked);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            using var stale = first.PrepareDiskBacked(scratch);
            db.Append(new Row(12000, 1, 99));
            Assert.Throws<InvalidOperationException>(() => stale.Count());
            stale.Dispose();
            stale.Dispose();
            Assert.Throws<ObjectDisposedException>(() => stale.Page(0, 1));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FullScanWithoutNamedIndexAndCancelledSortCleanUp()
    {
        string root = Path.Combine(Path.GetTempPath(), "PolarDiskSelection", Guid.NewGuid().ToString("N"));
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var db = new DbSet<Row>(Path.Combine(root, "db"), o => o.UseKey(x => x.Id));
            db.AddRange(Enumerable.Range(0, 9000).Select(i => new Row(i, 0, i)));
            using (var prepared = db.Query().PrepareDiskBacked(scratch))
            {
                Assert.Equal(9000L, prepared.Count());
                Assert.Equal(new[] { 8000, 8001 }, prepared.Page(8000, 2).Select(r => r.Id));
            }
            using var cancel = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() =>
            {
                using var scope = new OffsetSpillScope(scratch, cancel.Token);
                scope.Unique(Enumerable.Range(0, 10000).Select(i =>
                {
                    if (i == 5000) cancel.Cancel();
                    return (long)i;
                }));
            });
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Throws<OperationCanceledException>(() => db.Query().PrepareDiskBacked(scratch, cancel.Token));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void MultiPassSortDeduplicatesAndCancellationDuringMergeCleansScratch()
    {
        string path = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PolarDiskSelection",
            Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using (var scope = new OffsetSpillScope(path, default))
            {
                var unique = scope.Unique(Enumerable.Range(0, 80000).Select(i => (long)(39999 - i % 40000)));
                Assert.Equal(40000, unique.Count);
                Assert.Equal(Enumerable.Range(0, 40000).Select(i => (long)i), unique.Offsets());
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(path));
            using var cancel = new CancellationTokenSource();
            bool merging = false;
            var builder = new ExternalIndexBuilder(Path.Combine(path, "test"), Array.Empty<Type>(), (a, b) =>
            {
                if (merging) cancel.Cancel();
                return a.Offset.CompareTo(b.Offset);
            }, cancel.Token);
            Assert.Throws<OperationCanceledException>(() => builder.Build(emit =>
            {
                foreach (int i in Enumerable.Range(0, ExternalIndexBuilder.RunRows * 2))
                    emit(new IndexEntry(Array.Empty<IComparable>(), i));
                merging = true;
            }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(path));
        }
        finally { Directory.Delete(path, true); }
    }
}
