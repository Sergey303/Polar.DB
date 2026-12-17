using System.Diagnostics;
using System.Text;
using Polar.DB.Typed.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace Polar.DB.Tests;

public sealed class TypedExternalMergeIoTests
{
    private readonly ITestOutputHelper output;
    public TypedExternalMergeIoTests(ITestOutputHelper output) => this.output = output;

    [Fact]
    public void MixedKeyExternalMergeMatchesReference()
    {
        bool bench = Environment.GetEnvironmentVariable("POLAR_EXTERNAL_IO_BENCH") == "1";
        int count = bench ? 100000 : 70000;
        string root = Environment.GetEnvironmentVariable("POLAR_EXTERNAL_IO_ROOT") ?? Path.GetTempPath();
        string scratch = Directory.CreateDirectory(Path.Combine(root, "PolarExternalIO-" + Guid.NewGuid().ToString("N"))).FullName;
        Type[] types = { typeof(string), typeof(int), typeof(long), typeof(bool), typeof(Guid) };
        IndexEntry Item(int i) => new(new IComparable[] { "архив-" + (i % 71).ToString("D2") + new string('ж', i % 23),
            i % 103, (long)i * 7919, i % 2 == 0, new Guid(i, 0, 0, new byte[8]) }, i + 8L);
        int Compare(IndexEntry a, IndexEntry b)
        {
            int c = StringComparer.Ordinal.Compare((string)a.Key[0], (string)b.Key[0]);
            if (c == 0) c = ((int)b.Key[1]).CompareTo((int)a.Key[1]);
            return c == 0 ? a.Offset.CompareTo(b.Offset) : c;
        }
        try
        {
            var expected = Enumerable.Range(0, count).Select(Item).ToArray();
            Array.Sort(expected, Compare);
            for (int round = 0; round < (bench ? 2 : 1); round++)
            {
                var builder = new ExternalIndexBuilder(Path.Combine(scratch, "test"), types, Compare);
                var timer = Stopwatch.StartNew();
                using (var result = builder.Build(emit =>
                {
                    for (int i = count - 1; i >= 0; i--) emit(Item(i));
                }))
                {
                    double buildMs = timer.Elapsed.TotalMilliseconds;
                    timer.Restart();
                    int index = 0;
                    foreach (var row in result)
                    {
                        var reference = expected[index++];
                        Assert.Equal(reference.Offset, row.Offset);
                        Assert.Equal(reference.Key, row.Key);
                    }
                    Assert.Equal(count, index);
                    Assert.True(builder.MergePasses >= 2);
                    output.WriteLine(FormattableString.Invariant(
                        $"round={round} rows={count} build_ms={buildMs:F2} scan_ms={timer.Elapsed.TotalMilliseconds:F2} runs={builder.InitialRuns} passes={builder.MergePasses}"));
                }
                Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            }
        }
        finally { Directory.Delete(scratch, true); }
    }
    [Fact]
    public void BoundedPostingDecoderDoesNotQueryStreamLengthAndRejectsOverrun()
    {
        using var stream = new LengthCountingStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(8L);
            writer.Write("архив");
            writer.Write(42);
            writer.Flush();
        }
        long end = stream.Position;
        using var reader = new BinaryReader(stream, Encoding.UTF8, true);
        stream.Position = 0;
        stream.ResetLengthReads();
        var entry = DiskIndexEntries.ReadEntry(reader, new[] { typeof(string), typeof(int) }, end);
        Assert.Equal(8L, entry.Offset);
        Assert.Equal(new IComparable[] { "архив", 42 }, entry.Key);
        Assert.Equal(0, stream.LengthReads);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            DiskIndexEntries.ReadEntry(reader, new[] { typeof(string), typeof(int) }, end - 1));
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            DiskIndexEntries.ReadEntry(reader, new[] { typeof(string), typeof(int) }, sizeof(long) + 1));
        Assert.Equal(0, stream.LengthReads);
    }

    private sealed class LengthCountingStream : MemoryStream
    {
        public int LengthReads { get; private set; }
        public void ResetLengthReads() => LengthReads = 0;
        public override long Length
        {
            get { LengthReads++; return base.Length; }
        }
    }
}
