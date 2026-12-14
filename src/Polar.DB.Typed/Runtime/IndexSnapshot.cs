namespace Polar.DB.Typed.Runtime;

/// <summary>Immutable append-only logical index over a shared static array and sorted delta.</summary>
internal sealed class IndexSnapshot
{
    private readonly IndexEntry[] _static;
    private readonly IndexEntry[] _delta;
    private readonly int[] _insertedRanks;
    private readonly Comparison<IndexEntry> _compare;
    private readonly string[] _fieldNames;
    private readonly Func<long, IndexEntry> _readEntry;

    internal IndexSnapshot(IndexEntry[] staticEntries, IndexEntry[] delta,
        Comparison<IndexEntry> compare, Func<long, IndexEntry> readEntry, string[] fieldNames)
    {
        _static = staticEntries;
        _delta = delta;
        _compare = compare;
        _readEntry = readEntry;
        _fieldNames = fieldNames;
        Count = checked(staticEntries.Length + delta.Length);
        _insertedRanks = new int[delta.Length];
        for (int i = 0; i < delta.Length; i++)
        {
            int boundary = Bound(_static, e => compare(e, delta[i]), true);
            _insertedRanks[i] = checked(boundary + i);
        }
    }

    internal int Count { get; }
    internal int StaticCount => _static.Length;
    internal int DynamicCount => _delta.Length;

    internal int Bound(Func<IndexEntry, int> compare, bool upper) =>
        checked(Bound(_static, compare, upper) + Bound(_delta, compare, upper));

    private static int Bound(IndexEntry[] entries, Func<IndexEntry, int> compare, bool upper)
    {
        int left = 0, right = entries.Length;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            int c = compare(entries[middle]);
            if (c < 0 || (upper && c == 0)) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    internal IndexEntry At(int rank)
    {
        int index = Array.BinarySearch(_insertedRanks, rank);
        return index >= 0 ? _delta[index] : _static[rank - ~index];
    }

    // One seek, then a sequential traversal of only the requested logical slice.
    internal IEnumerable<long> Offsets(int start, int count) => Entries(start, count).Select(entry => entry.Offset);

    internal int FieldPosition(string name) => Array.IndexOf(_fieldNames, name);

    internal IEnumerable<IndexEntry> Entries(int start, int count)
    {
        if (count == 0) yield break;
        int found = Array.BinarySearch(_insertedRanks, start);
        int dynamic = found >= 0 ? found : ~found;
        int physical = start - dynamic;
        for (int i = 0; i < count; i++)
        {
            int rank = start + i;
            if (dynamic < _delta.Length && _insertedRanks[dynamic] == rank)
                yield return _delta[dynamic++];
            else
                yield return _static[physical++];
        }
    }

    // Only selected rows are decoded to obtain their order key. Do not build an
    // O(N) reverse-rank dictionary when a different index selects a small set.
    internal int Rank(long offset)
    {
        var entry = _readEntry(offset);
        int rank = Bound(candidate => _compare(candidate, entry), false);
        if (rank >= Count || At(rank).Offset != offset)
            throw new InvalidOperationException("Row is absent from the order snapshot.");
        return rank;
    }
}
