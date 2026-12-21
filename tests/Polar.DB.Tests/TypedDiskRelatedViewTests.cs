using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedDiskRelatedViewTests
{
    private sealed record Link(int Id, int Target, int Score);
    private sealed record Value(int Id, int Target, string Name, bool Visible);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RelatedSortAndGroupMatchRamAcrossExternalRuns(bool disk)
    {
        string root = Directory.CreateTempSubdirectory("PolarRelated-").FullName;
        string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
        try
        {
            using var left = new DbSet<Link>(Path.Combine(root, "left"), o =>
            {
                if (disk) o.UseDiskBackedQueryIndexes();
                o.UseKey(x => x.Id).UseIndex("target", x => x.Target);
            });
            using var right = new DbSet<Value>(Path.Combine(root, "right"), o =>
            {
                if (disk) o.UseDiskBackedQueryIndexes();
                o.UseKey(x => x.Id).UseCompoundIndex("visible", i => i.By(x => x.Visible).ThenBy(x => x.Target).ThenBy(x => x.Name));
            });
            left.AddRange(Enumerable.Range(0, 113).Reverse().Select(i => new Link(i, i % 13, i % 7)));
            string[] names = { "", "a", "A", "а", "А", new string('ж', 200) };
            right.AddRange(Enumerable.Range(0, 12003).Reverse().Select(i => new Value(i, i % 10, names[(i/10)%6], i % 19 != 0)));
            var visible = right.Index("visible").Equal(true);
            var selected = left.Index("target").All();
            foreach (var reduction in new[] { RelatedReduction.Min, RelatedReduction.Max })
            foreach (bool descending in new[] { false, true })
            {
                var view = selected.View().OrderByRelated(x => x.Target, visible, x => x.Target, x => x.Name, reduction, descending)
                    .OrderBy(x => x.Score, true);
                var expected = view.Prepare();
                using (var actual = view.PrepareDiskBacked(scratch))
                {
                    Assert.Equal(expected.Page(0, 113), actual.Page(0, 113));
                    Assert.Equal(expected.Page(110, 5), actual.Page(110, 5));
                    Assert.Equal(expected.Count(), actual.Count());
                    Assert.Equal("external-related-view", actual.Diagnostics().OrderStrategy);
                }
                var ram = view.GroupByRelated(x => x.Target, visible, x => x.Target, x => x.Name, descending);
                using (var actual = view.GroupByRelatedDiskBacked(x => x.Target, visible, x => x.Target, x => x.Name, descending, scratch))
                {
                    Assert.Equal(113, actual.DistinctCount);
                    Assert.True(actual.OccurrenceCount > actual.DistinctCount);
                    Assert.Equal(ram.OccurrenceCount, actual.OccurrenceCount);
                    Assert.Equal(ram.Groups(), actual.Groups(0, 100));
                    Assert.Equal(ram.Page(0, 1000).Items, actual.Page(0, 1000).Items);
                    Assert.Equal(ram.Page(50, 25).Items, actual.Page(50, 25).Items);
                    Assert.Equal(ram.DistinctCount, actual.Page(0, 5).DistinctCount);
                    Assert.Equal(ram.OccurrenceCount, actual.Page(0, 5).OccurrenceCount);
                    foreach (var group in ram.Groups())
                        Assert.Equal(ram.Page(group.Key, 5, 10), actual.Page(group.Key, 5, 10));
                }
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
            var noMatches = right.Index("visible").Equal(false).Except(right.Index("visible").Equal(false));
            using (var missing = selected.View().GroupByRelatedDiskBacked(x => x.Target, noMatches, x => x.Target, x => x.Name, scratchDirectory: scratch))
            {
                Assert.Equal(113, missing.OccurrenceCount);
                Assert.False(Assert.Single(missing.Groups(0, 5)).Key.HasValue);
            }
            var relatedView = selected.View().OrderByRelated(x => x.Target, visible, x => x.Target, x => x.Name, RelatedReduction.Max);
            Assert.Throws<InvalidOperationException>(() => relatedView.PrepareDiskBacked(scratch, maxWork: 5));
            Assert.Throws<OperationCanceledException>(() => relatedView.PrepareDiskBacked(scratch, cancellation: new(true)));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            using var stale = relatedView.PrepareDiskBacked(scratch);
            using var staleGroups = selected.View().GroupByRelatedDiskBacked(x => x.Target, visible, x => x.Target, x => x.Name, scratchDirectory: scratch);
            right.Append(new Value(12003, 1, "new", true));
            Assert.Throws<InvalidOperationException>(() => stale.Page(0, 5));
            Assert.Throws<InvalidOperationException>(() => staleGroups.Groups(0, 5));
        }
        finally { Directory.Delete(root, true); }
    }
}
