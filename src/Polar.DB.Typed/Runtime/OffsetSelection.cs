namespace Polar.DB.Typed.Runtime;

internal sealed record IndexEntry(IComparable[] Key, long Offset);

// A contiguous index range is represented without copying any offsets.
internal sealed class OffsetSelection
{
    internal IndexSnapshot? Snapshot { get; }
    private IndexSnapshot? OrderSnapshot { get; }
    private readonly int _start;
    private readonly IReadOnlyList<long>? _offsets;
    internal DiskOffsetList? DiskOffsets => _offsets as DiskOffsetList;
    internal int Count { get; }

    internal OffsetSelection(IndexSnapshot snapshot, int start, int end)
    {
        Snapshot = snapshot;
        OrderSnapshot = snapshot;
        _start = start;
        Count = end - start;
    }

    internal OffsetSelection(IReadOnlyList<long> offsets, IndexSnapshot? order = null)
    {
        OrderSnapshot = order;
        _offsets = offsets;
        Count = offsets.Count;
    }

    internal long At(int index) => Snapshot == null ? _offsets![index] : Snapshot.At(_start + index).Offset;
    internal IEnumerable<long> Offsets() => Offsets(0, Count);

    internal IEnumerable<long> Offsets(int start, int count)
    {
        if (Snapshot != null)
        {
            foreach (long offset in Snapshot.Offsets(_start + start, count)) yield return offset;
        }
        else
        {
            for (int i = 0; i < count; i++) yield return _offsets![start + i];
        }
    }

    internal IEnumerable<IndexEntry>? CoveringEntries() => Snapshot?.Entries(_start, Count);

    internal IEnumerable<(long Offset, IComparable Key)>? CoveringKeys(string field)
    {
        if (Snapshot is not { } snapshot) return null;
        int position = snapshot.FieldPosition(field);
        return position < 0 ? null : snapshot.Entries(_start, Count).Select(entry => (entry.Offset, entry.Key[position]));
    }

    internal IReadOnlyList<IReadOnlyList<IComparable>> KeyPage(int[] positions, long offset, int limit)
    {
        if (Snapshot == null) throw new InvalidOperationException("Contiguous index range required.");
        if (offset >= Count || limit == 0) return Array.Empty<IReadOnlyList<IComparable>>();
        int count = (int)Math.Min(limit, Count - offset);
        return Snapshot.Entries(_start + (int)offset, count)
            .Select(entry => (IReadOnlyList<IComparable>)positions.Select(p => entry.Key[p]).ToArray()).ToArray();
    }

    internal OffsetSelection Intersect(OffsetSelection other)
    {
        if (Snapshot != null && ReferenceEquals(Snapshot, other.Snapshot))
        {
            int begin = Math.Max(_start, other._start);
            return new OffsetSelection(Snapshot, begin, Math.Max(begin, Math.Min(_start + Count, other._start + other.Count)));
        }

        if (OffsetSpillScope.Current is { } spill)
            return spill.Combine(this, other, OffsetSetOperation.Intersect);

        var smaller = Count <= other.Count ? this : other;
        var larger = Count <= other.Count ? other : this;
        // For a very sparse selection, probe the contiguous larger range by rank
        // rather than scanning all its static and dynamic entries.
        if (larger.Snapshot is { } snapshot && PreferRankProbes(smaller.Count, larger.Count))
        {
            var matched = smaller.Offsets().Select(offset => (Offset: offset, Rank: snapshot.TryRank(offset)))
                .Where(item => item.Rank >= larger._start && item.Rank - larger._start < larger.Count)
                .OrderBy(item => item.Rank).Select(item => item.Offset).ToArray();
            return new OffsetSelection(matched, snapshot);
        }
        var set = smaller.Offsets().ToHashSet();
        return new OffsetSelection(larger.Offsets().Where(set.Contains).ToArray(), larger.OrderSnapshot);
    }

    internal OffsetSelection Union(OffsetSelection other) =>
        OffsetSpillScope.Current is { } spill ? spill.Combine(this, other, OffsetSetOperation.Union) :
            new(Offsets().Union(other.Offsets()).ToArray());

    internal OffsetSelection Except(OffsetSelection other) =>
        OffsetSpillScope.Current is { } spill ? spill.Combine(this, other, OffsetSetOperation.Except) :
            new(Offsets().Except(other.Offsets()).ToArray(), OrderSnapshot);

    // Conservative initial heuristic: a rank probe reads a row and searches keys.
    private static bool PreferRankProbes(int candidates, int scanCount) =>
        (long)candidates * 64 <= scanCount;

    internal OffsetSelection Order(IndexSnapshot? order)
    {
        if (order != null && ReferenceEquals(OrderSnapshot, order)) return this;
        if (OffsetSpillScope.Current is { } spill) return spill.Order(this, order);
        if (order != null && !PreferRankProbes(Count, order.Count))
        {
            // Dense selections are cheaper as a key-only ordered membership scan.
            var membership = Offsets().ToHashSet();
            var matched = order.Offsets(0, order.Count).Where(membership.Contains).ToArray();
            if (matched.Length != Count) throw new InvalidOperationException("Order index does not cover this selection.");
            return new OffsetSelection(matched, order);
        }
        long[] offsets = Offsets().ToArray();
        if (order == null) Array.Sort(offsets);
        else
        {
            int[] ranks = offsets.Select(order.Rank).ToArray();
            Array.Sort(ranks, offsets);
        }
        return new OffsetSelection(offsets, order);
    }
}
