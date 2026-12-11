using Polar.Universal;
using Xunit;

namespace Polar.DB.Tests;

public class RankCorrectionTests
{
    [Fact]
    public void SparsePlan_CombinesAdjacentDeletionsAndInsertionsAtSameBoundary()
    {
        using var scope = new Scope(false);
        using var sequence = scope.Open();
        sequence.Load(Enumerable.Range(0, 8).Select(i => Row(i, i * 10, true)));
        sequence.Build();
        foreach (int id in new[] { 0, 2, 3, 7 }) sequence.AppendElement(Row(id, -1, true));
        foreach (var row in new[] { Row(100, 0, true), Row(101, 15, true),
            Row(102, 15, true), Row(103, 35, true), Row(104, 80, true) })
            sequence.AppendElement(row);
        int[] expected = { 100, 1, 101, 102, 103, 4, 5, 6, 104 };
        for (int start = 0; start <= expected.Length; start++)
            for (int count = 0; count <= expected.Length; count++)
                Assert.Equal(expected.Skip(start).Take(count), Ids(sequence.GetOrderedPage(0, start, count)));
        Assert.Empty(sequence.GetOrderedPage(0, long.MaxValue, long.MaxValue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RandomizedChanges_PagesMatchIndependentLogicalOracle(bool descending)
    {
        using var scope = new Scope(descending);
        var history = new List<object[]>();
        var random = new Random(1042);
        using (var sequence = scope.Open())
        {
            for (int i = 0; i < 100; i++) history.Add(Row(i, random.Next(10), true));
            sequence.Load(history);
            sequence.Build();
            for (int round = 0; round < 5; round++)
            {
                for (int j = 0; j < 20; j++)
                {
                    var row = Row(random.Next(140), random.Next(-1, 10), random.Next(4) != 0);
                    history.Add(row);
                    sequence.AppendElement(row);
                }
                AssertPages(sequence, history, descending);
            }
            sequence.Flush();
        }
        using var reopened = scope.Open();
        reopened.Refresh();
        AssertPages(reopened, history, descending);
        reopened.Build();
        AssertPages(reopened, history, descending);
    }

    [Fact]
    public void DeepPageAfterChanges_ReadsOnlySparseCorrectionsThenRequestedRows()
    {
        using var scope = new Scope(false);
        using (var sequence = scope.Open())
        {
            sequence.Load(Enumerable.Range(0, 8192).Select(i => Row(i, i, true)));
            sequence.Build();
            sequence.AppendElement(Row(0, -1, true));
            sequence.AppendElement(Row(3, 10000, true));
            sequence.AppendElement(Row(8192, 2, true));
            sequence.AppendElement(Row(4, 4, false));
            AssertDeepPage(scope, sequence);
            sequence.Flush();
        }
        using var reopened = scope.Open();
        reopened.Refresh();
        AssertDeepPage(scope, reopened);
    }

    private static void AssertDeepPage(Scope scope, USequence sequence)
    {
        scope.ReadBytes = 0;
        Assert.Equal(new[] { 8002, 8003, 8004 }, Ids(sequence.GetOrderedPage(0, 8000, 3)));
        Assert.InRange(scope.ReadBytes, 1, 10000);
        scope.ReadBytes = 0;
        Assert.Equal(new[] { 8003, 8004, 8005 }, Ids(sequence.GetOrderedPage(0, 8001, 3)));
        Assert.InRange(scope.ReadBytes, 1, 200);
    }

    private static void AssertPages(USequence sequence, List<object[]> history, bool descending)
    {
        var latest = history.Select((row, index) => (row, index))
            .GroupBy(p => (int)p.row[0]).Select(g => g.Last())
            .Where(p => (int)p.row[1] >= 0 && (bool)p.row[2]);
        var expected = (descending ? latest.OrderByDescending(p => (int)p.row[1])
            : latest.OrderBy(p => (int)p.row[1])).ThenBy(p => p.index).Select(p => (int)p.row[0]).ToArray();
        Assert.Equal(expected, Ids(sequence.GetAllOrdered(0)));
        for (int start = 0; start <= expected.Length; start += 3)
            Assert.Equal(expected.Skip(start).Take(7), Ids(sequence.GetOrderedPage(0, start, 7)));
        Assert.Empty(sequence.GetOrderedPage(0, long.MaxValue, long.MaxValue));
    }

    private static object[] Row(int id, int key, bool applicable) => new object[] { id, key, applicable };
    private static int[] Ids(IEnumerable<object> rows) => rows.Select(r => (int)((object[])r)[0]).ToArray();

    private sealed class Scope : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "PolarRankTests", Guid.NewGuid().ToString("N"));
        private readonly bool _descending;
        public long ReadBytes;
        public Scope(bool descending) { _descending = descending; Directory.CreateDirectory(_path); }

        public USequence Open()
        {
            int part = 0;
            Stream StreamGen()
            {
                string path = Path.Combine(_path, $"part_{part++}.bin");
                return part == 1 ? new CountingFile(path, n => ReadBytes += n) :
                    new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
            var type = new PTypeRecord(new NamedType("id", new PType(PTypeEnumeration.integer)),
                new NamedType("key", new PType(PTypeEnumeration.integer)),
                new NamedType("applicable", new PType(PTypeEnumeration.boolean)));
            var sequence = new USequence(type, Path.Combine(_path, "state.bin"), StreamGen,
                r => (int)((object[])r)[1] < 0, optimise: false);
            sequence.SetPrimaryKey<int>(r => (int)((object[])r)[0]);
            sequence.uindexes = new IUIndex[] { new UIndex(StreamGen, sequence, r => (bool)((object[])r)[2],
                null, Comparer<object>.Create((a, b) => _descending
                    ? ((int)((object[])b)[1]).CompareTo((int)((object[])a)[1])
                    : ((int)((object[])a)[1]).CompareTo((int)((object[])b)[1]))) };
            return sequence;
        }
        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    private sealed class CountingFile : FileStream
    {
        private readonly Action<int> _read;
        public CountingFile(string path, Action<int> read)
            : base(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite) => _read = read;
        public override int Read(byte[] buffer, int offset, int count)
        { int n = base.Read(buffer, offset, count); _read(n); return n; }
        public override int Read(Span<byte> buffer)
        { int n = base.Read(buffer); _read(n); return n; }
        public override int ReadByte()
        { int n = base.ReadByte(); if (n >= 0) _read(1); return n; }
    }
}
