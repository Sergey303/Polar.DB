namespace Polar.Universal;

public partial class UIndex
{
    private RankCorrectionIndex? BuildRankCorrections()
    {
        var deleted = new HashSet<long>();
        var dynamicRows = new List<ObjOff>();
        foreach (var pair in sequence.DynamicOffsets)
        {
            // CorrectOnAppendElement may notify an existing physical offset. The sparse
            // plan assumes append-only versions; retain the legacy traversal otherwise.
            if (pair.Value < _snapshotTail) return null;

            if (sequence.TryGetSnapshotRow(pair.Key, out object old, out long oldOffset)
                && applicable(old))
            {
                long rank = FindSnapshotRank(old, oldOffset);
                if (rank < 0) return null; // Snapshot definition/storage does not match.
                deleted.Add(rank);
            }

            object value = sequence.GetByOffset(pair.Value);
            if (!sequence.IsEmpty(value) && applicable(value))
                dynamicRows.Add(new ObjOff(value, pair.Value));
        }

        dynamicRows.Sort((a, b) =>
        {
            int order = comp.Compare(a.obj, b.obj);
            return order != 0 ? order : a.off.CompareTo(b.off);
        });

        var inserted = new List<(long Boundary, long Offset)>(dynamicRows.Count);
        foreach (var item in dynamicRows)
            inserted.Add((FindBoundary(item.obj, upper: true), item.off));

        var removals = deleted.ToArray();
        Array.Sort(removals);
        return new RankCorrectionIndex(offsets.Count(), removals, inserted);
    }

    private long FindBoundary(object value, bool upper)
    {
        long left = 0, right = offsets.Count();
        while (left < right)
        {
            long mid = left + (right - left) / 2;
            long offset = (long)offsets.GetByIndex(mid);
            int order = comp.Compare(sequence.GetByOffset(offset), value);
            if (order < 0 || (upper && order == 0)) left = mid + 1;
            else right = mid;
        }
        return left;
    }

    private long FindSnapshotRank(object value, long offset)
    {
        long first = FindBoundary(value, upper: false);
        long end = FindBoundary(value, upper: true);
        long left = first, right = end;
        // New snapshots are sorted by physical offset inside every equal-key run.
        while (left < right)
        {
            long mid = left + (right - left) / 2;
            long candidate = (long)offsets.GetByIndex(mid);
            if (candidate == offset) return mid;
            if (candidate < offset) left = mid + 1;
            else right = mid;
        }

        // Legacy snapshots may have arbitrary tie order. Find the exact offset without
        // assuming the old file has been rebuilt with the deterministic tie-breaker.
        for (long i = first; i < end; i++)
            if ((long)offsets.GetByIndex(i) == offset) return i;
        return -1;
    }
}
