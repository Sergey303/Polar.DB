using Polar.Universal;
using Xunit;

namespace Polar.DB.Tests;

public class SequencePagingTests
{
    private static int[] Ids(IEnumerable<object> rows) =>
        rows.Select(USequenceIntegrationTestHelpers.IdOf).ToArray();

    private static object[] Row(int id, string name, int age = 1) =>
        USequenceIntegrationTestHelpers.Row(id, name, age);

    [Fact]
    public void FixedPhysicalPage_HandlesLargeBoundsAndInterleavedReaders()
    {
        using var sequence = UniversalSequenceBaseTestHelpers.CreateFixedLongSequence(new MemoryStream());
        for (long i = 0; i < 20; i++) sequence.AppendElement(i);
        Assert.Equal(new long[] { 17, 18, 19 }, sequence.GetPage(17, long.MaxValue).Cast<long>());
        Assert.Empty(sequence.GetPage(long.MaxValue, long.MaxValue));
        Assert.Empty(sequence.GetPage(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.GetPage(-1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.GetPage(0, -1));
        using var first = sequence.GetPage(2, 2).GetEnumerator();
        using var second = sequence.GetPage(10, 2).GetEnumerator();
        Assert.True(first.MoveNext());
        Assert.True(second.MoveNext());
        Assert.True(first.MoveNext());
        Assert.Equal(3L, (long)first.Current);
        Assert.True(second.MoveNext());
        Assert.Equal(11L, (long)second.Current);
    }

    [Fact]
    public void VariablePhysicalPage_SkipsRecordsAndResumesAfterOtherReads()
    {
        using var sequence = UniversalSequenceBaseTestHelpers.CreateVariableSequence(new MemoryStream());
        for (int i = 0; i < 10; i++)
            sequence.AppendElement(new object[] { i, new string('x', i * 20) });
        using var first = sequence.GetPage(3, 3).GetEnumerator();
        Assert.True(first.MoveNext());
        Assert.Equal(3, USequenceIntegrationTestHelpers.IdOf(first.Current));
        Assert.Equal(new[] { 8, 9 }, Ids(sequence.GetPage(8, 20)));
        Assert.True(first.MoveNext());
        Assert.Equal(4, USequenceIntegrationTestHelpers.IdOf(first.Current));
        Assert.True(first.MoveNext());
        Assert.Equal(5, USequenceIntegrationTestHelpers.IdOf(first.Current));
        Assert.False(first.MoveNext());
    }

    [Fact]
    public void OrderedDeepPage_UsesDirectReadAfterBuildAndCleanReopen()
    {
        using var scope = new Scope();
        using (var sequence = scope.Open())
        {
            sequence.Load(Enumerable.Range(0, 2048).Select(i => Row(i, (2047 - i).ToString("D4"))));
            sequence.Build();
            AssertDeepPage(sequence, scope);
        }
        using var reopened = scope.Open();
        reopened.Refresh();
        AssertDeepPage(reopened, scope);
    }

    private static void AssertDeepPage(USequence sequence, Scope scope)
    {
        scope.DataBytes = 0;
        Assert.Equal(new[] { 47, 46, 45 }, Ids(sequence.GetOrderedPage(0, 2000, 3)));
        Assert.InRange(scope.DataBytes, 1, 512);
        scope.DataBytes = 0;
        Assert.Empty(sequence.GetOrderedPage(0, long.MaxValue, long.MaxValue));
        Assert.Equal(0, scope.DataBytes);
    }

    [Fact]
    public void LogicalAndOrderedPages_IgnoreDeletedSupersededAndNonApplicableRows()
    {
        using var scope = new Scope();
        using (var sequence = scope.Open())
        {
            sequence.Load(new object[] { Row(1, "Z"), Row(2, "A"), Row(3, "C"), Row(4, "B") });
            sequence.Build();
            // Non-applicable replacement must invalidate direct ranks even though it adds no index entry.
            sequence.AppendElement(Row(2, "A", 0));
            Assert.Equal(new[] { 3, 1 }, Ids(sequence.GetOrderedPage(0, 1, 2)));
            sequence.AppendElement(Row(1, ""));
            sequence.AppendElement(Row(5, "A"));
            sequence.AppendElement(Row(3, "D"));
            AssertPages(sequence);
            sequence.Flush();
        }
        using var reopened = scope.Open();
        reopened.Refresh();
        AssertPages(reopened);
        reopened.Build();
        AssertPages(reopened);
    }

    private static void AssertPages(USequence sequence)
    {
        Assert.Equal(new[] { 2, 5 }, Ids(sequence.GetPage(1, 2)));
        Assert.Equal(new[] { 4, 3 }, Ids(sequence.GetOrderedPage(0, 1, long.MaxValue)));
        Assert.Equal(new[] { 5 }, Ids(sequence.GetOrderedPage(0, 0, 1)));
        Assert.Empty(sequence.GetOrderedPage(0, 3, 1));
        Assert.Empty(sequence.GetPage(long.MaxValue, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.GetOrderedPage(0, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.GetPage(0, -1));
    }

    private sealed class Scope : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "PolarPageTests", Guid.NewGuid().ToString("N"));
        public long DataBytes;
        public Scope() => Directory.CreateDirectory(_path);
        public USequence Open()
        {
            int part = 0;
            Stream StreamGen()
            {
                string path = Path.Combine(_path, $"part_{part++}.bin");
                return part == 1 ? new ReadCountingFile(path, bytes => DataBytes += bytes) :
                    new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
            var sequence = new USequence(USequenceIntegrationTestHelpers.RecordType,
                Path.Combine(_path, "state.bin"), StreamGen,
                r => string.IsNullOrEmpty(USequenceIntegrationTestHelpers.NameOf(r)), optimise: false);
            sequence.SetPrimaryKey<int>(r => (int)((object[])r)[0]);
            sequence.uindexes = new IUIndex[] { new UIndex(StreamGen, sequence,
                r => (int)((object[])r)[2] > 0, null, Comparer<object>.Create((a, b) =>
                    StringComparer.Ordinal.Compare(USequenceIntegrationTestHelpers.NameOf(a), USequenceIntegrationTestHelpers.NameOf(b)))) };
            return sequence;
        }
        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    private sealed class ReadCountingFile : FileStream
    {
        private readonly Action<int> _read;
        public ReadCountingFile(string path, Action<int> read)
            : base(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite) => _read = read;
        public override int Read(byte[] buffer, int offset, int count)
        { int n = base.Read(buffer, offset, count); _read(n); return n; }
        public override int Read(Span<byte> buffer)
        { int n = base.Read(buffer); _read(n); return n; }
        public override int ReadByte()
        { int n = base.ReadByte(); if (n >= 0) _read(1); return n; }
    }
}
