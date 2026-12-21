namespace Polar.DB.Typed.Runtime;

internal sealed partial class OffsetSpillScope
{
    internal OffsetSelection Join<TKey>(OffsetSelection lhs, OffsetSelection rhs,
        IEnumerable<(long Offset, TKey Key)> left, IEnumerable<(long Offset, TKey Key)> right, bool anti)
        where TKey : IComparable<TKey>, IComparable
    {
        if (!QueryCheckpointCodec.SupportsKeyType(typeof(TKey)))
            throw new NotSupportedException("Disk joins require a supported checkpoint key type.");

        // For equal keys all right witnesses precede the left rows, even across runs.
        static int Compare(IndexEntry a, IndexEntry b)
        {
            int c = ViewKeyComparer.Compare(a.Key[0], b.Key[0]);
            return c != 0 ? c : ((bool)a.Key[1]).CompareTo((bool)b.Key[1]);
        }

        var sorter = new ExternalIndexBuilder(_prefix, new[] { typeof(TKey), typeof(bool) }, Compare, _cancellation);
        var result = StoreScan(write =>
        {
            IComparable? witness = null;
            sorter.BuildTo(emit =>
            {
                foreach (var pair in right)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    if (pair.Key is not null) emit(new(new IComparable[] { pair.Key, false }, pair.Offset));
                }
                foreach (var pair in left)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    if (pair.Key is not null) emit(new(new IComparable[] { pair.Key, true }, pair.Offset));
                    else if (anti) write(pair.Offset);
                }
            }, entry =>
            {
                if (!(bool)entry.Key[1]) witness = entry.Key[0];
                else if ((witness != null && ViewKeyComparer.Compare(witness, entry.Key[0]) == 0) != anti)
                    write(entry.Offset);
            });
        });
        Release(lhs);
        Release(rhs);
        return result;
    }
}
