namespace Polar.Universal;

/// <summary>Immutable sparse merge plan over a static rank sequence.</summary>
internal sealed class RankCorrectionIndex
{
    private readonly List<Segment> _segments = new();
    private long _count;

    private readonly struct Segment
    {
        internal readonly long End, Start;
        internal readonly bool Dynamic;
        internal Segment(long end, long start, bool dynamic)
        {
            End = end;
            Start = start;
            Dynamic = dynamic;
        }
    }

    // Insertions are sorted by boundary, then by their desired order at that boundary.
    // Deletions are unique sorted static ranks. Insertions precede the static row at boundary.
    internal RankCorrectionIndex(long staticCount, long[] deleted,
        IReadOnlyList<(long Boundary, long Offset)> inserted)
    {
        int d = 0, a = 0;
        long cursor = 0;
        while (d < deleted.Length || a < inserted.Count)
        {
            long deletion = d < deleted.Length ? deleted[d] : long.MaxValue;
            long addition = a < inserted.Count ? inserted[a].Boundary : long.MaxValue;
            long boundary = Math.Min(deletion, addition);
            Add(cursor, boundary - cursor, false);
            cursor = boundary;
            while (a < inserted.Count && inserted[a].Boundary == boundary)
                Add(inserted[a++].Offset, 1, true);
            if (d < deleted.Length && deleted[d] == boundary)
            {
                cursor++;
                d++;
            }
        }
        Add(cursor, staticCount - cursor, false);
    }

    private void Add(long start, long count, bool dynamic)
    {
        if (count == 0) return;
        _count = checked(_count + count);
        _segments.Add(new Segment(_count, start, dynamic));
    }

    internal IEnumerable<long> GetPage(long start, long count, Func<long, long> staticOffset)
    {
        if (count == 0 || start >= _count) yield break;
        long remaining = Math.Min(count, _count - start);
        int left = 0, right = _segments.Count;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (_segments[mid].End <= start) left = mid + 1;
            else right = mid;
        }

        for (int i = left; remaining > 0; i++)
        {
            Segment segment = _segments[i];
            long previousEnd = i == 0 ? 0 : _segments[i - 1].End;
            long local = Math.Max(0, start - previousEnd);
            long take = Math.Min(remaining, segment.End - previousEnd - local);
            for (long j = 0; j < take; j++)
                yield return segment.Dynamic ? segment.Start : staticOffset(segment.Start + local + j);
            remaining -= take;
        }
    }
}
