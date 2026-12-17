using System.Diagnostics;
using Polar.DB.Typed.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedFixedSortBenchmarkTests
{
    private readonly ITestOutputHelper output;
    public TypedFixedSortBenchmarkTests(ITestOutputHelper output) => this.output = output;

    [Fact]
    public void FixedSortScale()
    {
        if (Environment.GetEnvironmentVariable("POLAR_FIXED_SORT_BENCH") != "1") return;
        string scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PolarFixedBench",
            Guid.NewGuid().ToString("N"))).FullName;
        string prefix = Path.Combine(scratch, "bench");
        try
        {
            foreach (int count in new[] { 100000, 1000000, 10000000 })
            {
                long Value(int i) => i * 7919L % count;
                void Measure(bool old)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    long managedBefore = GC.GetTotalMemory(false);
                    var clock = Stopwatch.StartNew();
                    long expected = 0, checksum = 0;
                    int runs, passes, buffer, readers;
                    void Check(long offset)
                    {
                        if (offset != expected++) throw new InvalidDataException("Unexpected sorted offset.");
                        checksum += offset;
                    }
                    if (old)
                    {
                        var sorter = new ExternalIndexBuilder(prefix, Array.Empty<Type>(), (a, b) => a.Offset.CompareTo(b.Offset));
                        using var run = sorter.Build(emit =>
                        {
                            for (int i = 0; i < count; i++) emit(new IndexEntry(Array.Empty<IComparable>(), Value(i)));
                        });
                        foreach (var row in run) Check(row.Offset);
                        runs = sorter.InitialRuns; passes = sorter.MergePasses;
                        buffer = sorter.PeakBufferedRows; readers = Math.Min(runs, ExternalIndexBuilder.FanIn);
                    }
                    else
                    {
                        var sorter = new FixedRunSorter<long>(prefix, (a, b) => a.CompareTo(b), default);
                        using var run = sorter.Build(emit =>
                        {
                            for (int i = 0; i < count; i++) emit(Value(i));
                        });
                        foreach (long row in run) Check(row);
                        runs = sorter.InitialRuns; passes = sorter.MergePasses;
                        buffer = sorter.PeakBufferedRows; readers = sorter.PeakMergeReaders;
                    }
                    double ms = clock.Elapsed.TotalMilliseconds;
                    long alloc = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    long managedAfter = GC.GetTotalMemory(false);
                    Assert.Equal(count, expected);
                    Assert.Equal((long)count * (count - 1) / 2, checksum);
                    output.WriteLine(FormattableString.Invariant(
                        $"rows={count} old={old} ms={ms:F2} allocated_mib={alloc/1048576.0:F2} heap_delta_mib={(managedAfter-managedBefore)/1048576.0:F2} runs={runs} passes={passes} buffer={buffer} readers={readers} checksum={checksum}"));
                    Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
                }
                if (count <= 1000000) Measure(true);
                Measure(false);
            }
        }
        finally { Directory.Delete(scratch, true); }
    }
}
