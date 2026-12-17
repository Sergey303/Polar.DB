using Polar.DB.Typed.Runtime;
using Xunit;

namespace Polar.DB.Tests;

public sealed class TypedFixedRunSorterTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(70000)]
    public void FixedOffsetsSortAndRelease(int count)
    {
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PolarFixedSort",
            Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var sorter = new FixedRunSorter<long>(Path.Combine(scratch, "test"), (a, b) => a.CompareTo(b), default);
            using (var run = sorter.Build(emit =>
            {
                for (int i = count - 1; i >= 0; i--) emit((i / 2L) - 20000);
            }))
            {
                Assert.Equal(count, run.Count);
                Assert.Equal(Enumerable.Range(0, count).Select(i => i / 2L - 20000), run);
                Assert.InRange(sorter.PeakBufferedRows, 0, FixedRunSorter<long>.RunRows);
                Assert.InRange(sorter.PeakMergeReaders, 0, FixedRunSorter<long>.FanIn);
                Assert.Equal((count + 4095) / 4096, sorter.InitialRuns);
                Assert.Empty(Directory.EnumerateDirectories(scratch));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, true); }
    }

    [Fact]
    public void FixedRankPostingsPreservePayloadAndLongBounds()
    {
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PolarFixedSort",
            Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            const int count = 70000;
            var sorter = new FixedRunSorter<OffsetRank>(Path.Combine(scratch, "test"),
                (a, b) => a.Rank.CompareTo(b.Rank), default);
            using var run = sorter.Build(emit =>
            {
                for (int i = count - 1; i >= 0; i--) emit(new OffsetRank(long.MaxValue - i, i));
            });
            long rank = 0;
            foreach (var row in run)
            {
                Assert.Equal(rank, row.Rank);
                Assert.Equal(long.MaxValue - rank, row.Offset);
                rank++;
            }
            Assert.Equal(count, rank);
            Assert.Equal(16, FixedSortedRun<OffsetRank>.RowBytes);
            Assert.Equal(8, FixedSortedRun<long>.RowBytes);
            Assert.True(sorter.MergePasses >= 2);
        }
        finally { Directory.Delete(scratch, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationAndFailureCleanAllRuns(bool merge)
    {
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PolarFixedSort",
            Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using var cancel = new CancellationTokenSource();
            bool merging = false;
            var sorter = new FixedRunSorter<long>(Path.Combine(scratch, "test"), (a, b) =>
            {
                if (merging) cancel.Cancel();
                return a.CompareTo(b);
            }, cancel.Token);
            Assert.Throws<OperationCanceledException>(() => sorter.Build(emit =>
            {
                for (int i = 0; i < 4096 * 20; i++)
                {
                    if (!merge && i == 5000) cancel.Cancel();
                    emit(i);
                }
                merging = true;
            }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            var failing = new FixedRunSorter<long>(Path.Combine(scratch, "test"), (a, b) => a.CompareTo(b), default);
            Assert.Throws<InvalidOperationException>(() => failing.Build(emit =>
            {
                for (int i = 0; i < 5000; i++) emit(i);
                throw new InvalidOperationException("scan failed");
            }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, true); }
    }
}
