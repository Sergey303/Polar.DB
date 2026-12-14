namespace Polar.DB.Typed.Runtime;

internal sealed partial class QueryIndex
{
    internal OffsetSelection GreaterThan(IComparable value)
    {
        Validate(new[] { value });
        var snapshot = Snapshot();
        return _descending[0]
            ? new OffsetSelection(snapshot, 0, Bound(snapshot, new[] { value }, false))
            : new OffsetSelection(snapshot, Bound(snapshot, new[] { value }, true), snapshot.Count);
    }

    internal OffsetSelection StartsWith(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        Validate(new IComparable[] { prefix });
        var snapshot = Snapshot();
        int PrefixBound(bool upper) => snapshot.Bound(entry =>
        {
            string key = (string)entry.Key[0];
            return key.StartsWith(prefix, StringComparison.Ordinal) ? 0 : CompareField(key, prefix, 0);
        }, upper);
        return new OffsetSelection(snapshot, PrefixBound(false), PrefixBound(true));
    }

}
