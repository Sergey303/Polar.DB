using Polar.Universal;
using Xunit;

namespace Polar.DB.Tests;

public class UIndexOrderedTraversalTests
{
    private static object[] Row(int id, string name, int age = 0) =>
        USequenceIntegrationTestHelpers.Row(id, name, age);

    private static int[] Ids(IEnumerable<object> rows) =>
        rows.Select(USequenceIntegrationTestHelpers.IdOf).ToArray();

    [Fact]
    public void MergesSnapshotAndDynamicRows_ExcludingStaleAndDeletedVersions()
    {
        using var scope = new Scope();
        using var sequence = scope.Open();
        sequence.Load(new object[] { Row(1, "C"), Row(2, "A"), Row(3, "B"), Row(4, "A") });
        sequence.Build();
        Assert.Equal(new[] { 2, 4, 3, 1 }, Ids(sequence.GetAllOrdered(0)));

        sequence.AppendElement(Row(5, "D"));
        sequence.AppendElement(Row(1, "AA"));
        sequence.AppendElement(Row(3, ""));
        sequence.AppendElement(Row(6, "A"));
        sequence.AppendElement(Row(5, "B"));
        var expected = new[] { 2, 4, 6, 1, 5 };
        Assert.Equal(expected, Ids(sequence.GetAllOrdered(0)));
        Assert.Equal(expected, Ids(((UIndex)sequence.uindexes[0]).GetAllOrdered()));
        // Search must still compare keys only, not offsets.
        Assert.Equal(new[] { 2, 4, 6 }, Ids(sequence.GetAllBySample(0, Row(0, "A"))).OrderBy(x => x));

        sequence.Build();
        Assert.Equal(expected, Ids(sequence.GetAllOrdered(0)));
    }

    [Fact]
    public void ReopenAndReplay_PreserveOrderedRows()
    {
        using var scope = new Scope();
        using (var sequence = scope.Open())
        {
            sequence.Load(new object[] { Row(1, "B"), Row(2, "A"), Row(3, "A") });
            sequence.Build();
            sequence.AppendElement(Row(4, "A"));
            sequence.AppendElement(Row(2, "C"));
            sequence.AppendElement(Row(1, ""));
            sequence.Flush();
        }
        using var reopened = scope.Open();
        reopened.Refresh();
        Assert.Equal(new[] { 3, 4, 2 }, Ids(reopened.GetAllOrdered(0)));
    }

    [Fact]
    public void EmptyAndDynamicOnly_RespectCustomComparerAndApplicability()
    {
        using var scope = new Scope();
        using var sequence = scope.Open(descending: true, applicable: r => (int)((object[])r)[2] > 0);
        sequence.Load(Array.Empty<object>());
        sequence.Build();
        Assert.Empty(sequence.GetAllOrdered(0));
        sequence.AppendElement(Row(1, "A", 1));
        sequence.AppendElement(Row(2, "C", 0));
        sequence.AppendElement(Row(3, "B", 1));
        sequence.AppendElement(Row(4, "B", 2));
        Assert.Equal(new[] { 3, 4, 1 }, Ids(sequence.GetAllOrdered(0)));
        sequence.AppendElement(Row(3, "B", 0));
        Assert.Equal(new[] { 4, 1 }, Ids(sequence.GetAllOrdered(0)));
    }

    [Fact]
    public void StaticTraversal_IsLazyAndSupportsInterleavedEnumerators()
    {
        using var scope = new Scope();
        int comparisons = 0;
        using var sequence = scope.Open(comparisonObserver: () => comparisons++);
        sequence.Load(new object[] { Row(1, "C"), Row(2, "A"), Row(3, "B") });
        sequence.Build();
        comparisons = 0;
        using var first = sequence.GetAllOrdered(0).GetEnumerator();
        using var second = sequence.GetAllOrdered(0).GetEnumerator();
        Assert.True(first.MoveNext());
        Assert.True(first.MoveNext());
        Assert.True(second.MoveNext());
        Assert.Equal(2, USequenceIntegrationTestHelpers.IdOf(second.Current));
        Assert.Equal(3, USequenceIntegrationTestHelpers.IdOf(first.Current));
        Assert.True(first.MoveNext());
        Assert.Equal(1, USequenceIntegrationTestHelpers.IdOf(first.Current));
        Assert.False(first.MoveNext());
        Assert.Equal(0, comparisons);
    }

    [Fact]
    public void HashedIndexAndInvalidPosition_AreRejected()
    {
        using var scope = new Scope();
        using var sequence = scope.Open(hashed: true);
        Assert.Throws<NotSupportedException>(() => sequence.GetAllOrdered(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.GetAllOrdered(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => sequence.GetAllOrdered(1));
    }

    private sealed class Scope : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "PolarOrderTests", Guid.NewGuid().ToString("N"));

        public Scope() => Directory.CreateDirectory(_path);

        public USequence Open(bool descending = false, Func<object, bool>? applicable = null,
            bool hashed = false, Action? comparisonObserver = null)
        {
            int part = 0;
            Stream StreamGen() => new FileStream(Path.Combine(_path, $"part_{part++}.bin"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);

            var sequence = new USequence(USequenceIntegrationTestHelpers.RecordType,
                Path.Combine(_path, "state.bin"), StreamGen,
                r => string.IsNullOrEmpty(USequenceIntegrationTestHelpers.NameOf(r)), optimise: false);
            sequence.SetPrimaryKey<int>(value => (int)((object[])value)[0]);
            var comparer = Comparer<object>.Create((a, b) =>
            {
                comparisonObserver?.Invoke();
                string left = USequenceIntegrationTestHelpers.NameOf(a);
                string right = USequenceIntegrationTestHelpers.NameOf(b);
                return descending ? StringComparer.Ordinal.Compare(right, left) : StringComparer.Ordinal.Compare(left, right);
            });
            sequence.uindexes = new IUIndex[] { new UIndex(StreamGen, sequence,
                applicable ?? (_ => true), hashed ? _ => 0 : null, comparer) };
            return sequence;
        }

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
