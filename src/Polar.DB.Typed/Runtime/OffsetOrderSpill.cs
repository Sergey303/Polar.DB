namespace Polar.DB.Typed.Runtime;

/// <summary>Translate selected physical offsets to named-index ranks without a dense in-memory map.</summary>
internal sealed class OffsetOrderSpill(string prefix, CancellationToken cancellation)
{
    // Initial measured crossover: file-backed probes decode blocks repeatedly,
    // while RAM indexes tolerate sparse random lookups much better.
    internal static bool PreferScan(int count, IndexSnapshot order) =>
        count > 0 && (long)count * (order.IsFileBacked ? 8 : 2) >= order.Count;

    private ExternalIndexBuilder Builder(Comparison<IndexEntry> compare) =>
        new(prefix, new[] { typeof(int) }, compare, cancellation);

    internal DiskIndexEntries Sort(OffsetSelection selection, IndexSnapshot order, bool scan)
    {
        var ranks = Builder((a, b) => ((int)a.Key[0]).CompareTo((int)b.Key[0]));
        if (!scan)
            return ranks.Build(emit =>
            {
                foreach (long offset in selection.Offsets())
                {
                    cancellation.ThrowIfCancellationRequested();
                    emit(Posting(offset, order.Rank(offset)));
                }
            });

        // Read the order index sequentially, avoiding random row decoding and
        // key comparisons for every candidate. The second sort restores rank order.
        using var byOffset = Builder((a, b) => a.Offset.CompareTo(b.Offset)).Build(emit =>
        {
            int rank = 0;
            foreach (long offset in order.Offsets(0, order.Count))
                emit(Posting(offset, rank++));
        });
        return ranks.Build(emit =>
        {
            using var wanted = selection.Offsets().GetEnumerator();
            using var available = byOffset.GetEnumerator();
            bool hasAvailable = available.MoveNext();
            while (wanted.MoveNext())
            {
                cancellation.ThrowIfCancellationRequested();
                while (hasAvailable && available.Current.Offset < wanted.Current)
                {
                    cancellation.ThrowIfCancellationRequested();
                    hasAvailable = available.MoveNext();
                }
                if (!hasAvailable || available.Current.Offset != wanted.Current)
                    throw new InvalidOperationException("Order index does not cover this selection.");
                emit(available.Current);
            }
        });
    }

    private static IndexEntry Posting(long offset, int rank) =>
        new(new IComparable[] { rank }, offset);
}
