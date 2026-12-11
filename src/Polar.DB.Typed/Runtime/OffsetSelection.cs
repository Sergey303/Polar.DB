namespace Polar.DB.Typed.Runtime;

internal sealed record IndexEntry(IComparable[] Key, long Offset);

internal sealed class IndexSnapshot(IndexEntry[] entries)
{
    internal IndexEntry[] Entries { get; } = entries;
    private Dictionary<long, int>? _ranks;
    internal int Rank(long offset)
    {
        if (_ranks == null)
        {
            _ranks = new Dictionary<long, int>(Entries.Length);
            for (int i = 0; i < Entries.Length; i++) _ranks.Add(Entries[i].Offset, i);
        }
        return _ranks[offset];
    }
}

// A contiguous index range is represented without copying any offsets.
internal sealed class OffsetSelection
{
    internal IndexSnapshot? Snapshot { get; }
    private IndexSnapshot? OrderSnapshot { get; }
    private readonly int _start;
    private readonly long[]? _offsets;
    internal int Count { get; }

    internal OffsetSelection(IndexSnapshot snapshot, int start, int end)
    {
        Snapshot = snapshot;
        OrderSnapshot = snapshot;
        _start = start;
        Count = end - start;
    }

    internal OffsetSelection(long[] offsets, IndexSnapshot? order = null)
    {
        OrderSnapshot = order;
        _offsets = offsets;
        Count = offsets.Length;
    }

    internal long At(int index) => Snapshot == null ? _offsets![index] : Snapshot.Entries[_start + index].Offset;
    internal IEnumerable<long> Offsets()
    {
        for (int i = 0; i < Count; i++) yield return At(i);
    }

    internal OffsetSelection Intersect(OffsetSelection other)
    {
        if (Snapshot != null && ReferenceEquals(Snapshot, other.Snapshot))
        {
            int begin = Math.Max(_start, other._start);
            return new OffsetSelection(Snapshot, begin, Math.Max(begin, Math.Min(_start + Count, other._start + other.Count)));
        }

        var smaller = Count <= other.Count ? this : other;
        var larger = Count <= other.Count ? other : this;
        var set = smaller.Offsets().ToHashSet();
        return new OffsetSelection(larger.Offsets().Where(set.Contains).ToArray(), larger.OrderSnapshot);
    }

    internal OffsetSelection Union(OffsetSelection other) =>
        new(Offsets().Union(other.Offsets()).ToArray());

    internal OffsetSelection Except(OffsetSelection other) =>
        new(Offsets().Except(other.Offsets()).ToArray(), OrderSnapshot);

    internal OffsetSelection Order(IndexSnapshot? order)
    {
        if (order != null && ReferenceEquals(OrderSnapshot, order)) return this;
        long[] offsets = Offsets().ToArray();
        if (order == null) Array.Sort(offsets);
        else Array.Sort(offsets, (a, b) => order.Rank(a).CompareTo(order.Rank(b)));
        return new OffsetSelection(offsets, order);
    }
}
