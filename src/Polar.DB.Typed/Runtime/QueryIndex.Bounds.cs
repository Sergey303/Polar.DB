namespace Polar.DB.Typed.Runtime;

internal sealed partial class QueryIndex
{
    internal OffsetSelection GreaterThan(IComparable value)
    {
        Validate(new[] { value });
        var snapshot = Snapshot();
        return _descending[0]
            ? new OffsetSelection(snapshot, 0, Bound(snapshot, new[] { value }, false))
            : new OffsetSelection(snapshot, Bound(snapshot, new[] { value }, true), snapshot.Entries.Length);
    }

    internal OffsetSelection StartsWith(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        Validate(new IComparable[] { prefix });
        var snapshot = Snapshot();
        int PrefixBound(bool upper)
        {
            int left = 0, right = snapshot.Entries.Length;
            while (left < right)
            {
                int mid = left + (right - left) / 2;
                string key = (string)snapshot.Entries[mid].Key[0];
                int c = key.StartsWith(prefix, StringComparison.Ordinal) ? 0 : CompareField(key, prefix, 0);
                if (c < 0 || (upper && c == 0)) left = mid + 1;
                else right = mid;
            }
            return left;
        }
        return new OffsetSelection(snapshot, PrefixBound(false), PrefixBound(true));
    }

}
