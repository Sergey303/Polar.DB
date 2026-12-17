using Polar.Universal;

namespace Polar.DB.Typed.Runtime;

/// <summary>Immutable logical index over static postings, sparse removals and sorted additions.</summary>
internal sealed class IndexSnapshot
{
    private readonly IReadOnlyList<IndexEntry> _static;
    private readonly IndexEntry[] _delta;
    private readonly long[] _removed;
    private readonly RankCorrectionIndex _ranks;
    private readonly Comparison<IndexEntry> _compare;
    private readonly string[] _fieldNames;
    private readonly Func<long, IndexEntry?> _readEntry;

    internal IndexSnapshot(IReadOnlyList<IndexEntry> staticEntries, IndexEntry[] delta,
        Comparison<IndexEntry> compare, Func<long, IndexEntry?> readEntry, string[] fieldNames,
        long[]? removed = null)
    {
        _static = staticEntries;
        _delta = delta;
        _compare = compare;
        _readEntry = readEntry;
        _fieldNames = fieldNames;
        _removed = removed ?? Array.Empty<long>();
        Count = checked(staticEntries.Count - _removed.Length + delta.Length);
        var inserted = new (long Boundary, long Offset)[delta.Length];
        for (int i = 0; i < delta.Length; i++)
        {
            int boundary = Bound(_static, e => compare(e, delta[i]), true);
            // Negative values encode delta positions, not storage offsets.
            inserted[i] = (boundary, -(long)i - 1);
        }
        _ranks = new RankCorrectionIndex(_static.Count, _removed, inserted);
    }

    internal int Count { get; }
    internal int StaticCount => _static.Count;
    internal bool IsFileBacked => _static is DiskIndexEntries;
    internal int DynamicCount => _delta.Length;
    internal int RemovedCount => _removed.Length;

    internal int Bound(Func<IndexEntry, int> compare, bool upper)
    {
        int end = Bound(_static, compare, upper);
        int found = Array.BinarySearch(_removed, (long)end);
        int removedBefore = found >= 0 ? found : ~found;
        return checked(end - removedBefore + Bound(_delta, compare, upper));
    }

    internal static int Bound(IReadOnlyList<IndexEntry> entries, Func<IndexEntry, int> compare, bool upper)
    {
        if (entries is DiskIndexEntries disk) return disk.Bound(compare, upper);
        int left = 0, right = entries.Count;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            int c = compare(entries[middle]);
            if (c < 0 || (upper && c == 0)) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    private IndexEntry Decode(long rank) => rank < 0 ? _delta[checked((int)(-rank - 1))] : _static[checked((int)rank)];

    internal IndexEntry At(int rank) => Decode(_ranks.GetPage(rank, 1, static position => position).Single());

    // One seek into sparse segments, then traverse only requested live entries.
    internal IEnumerable<long> Offsets(int start, int count) => Entries(start, count).Select(entry => entry.Offset);
    internal int FieldPosition(string name) => Array.IndexOf(_fieldNames, name);
    internal IEnumerable<IndexEntry> Entries(int start, int count) =>
        _ranks.GetPage(start, count, static position => position).Select(Decode);

    internal int TryRank(long offset)
    {
        var entry = _readEntry(offset);
        if (entry == null) return -1;
        int rank = Bound(candidate => _compare(candidate, entry), false);
        if (rank >= Count || At(rank).Offset != offset)
            return -1;
        return rank;
    }

    internal int Rank(long offset)
    {
        int rank = TryRank(offset);
        return rank >= 0 ? rank : throw new InvalidOperationException("Row is absent from the order snapshot.");
    }
}
