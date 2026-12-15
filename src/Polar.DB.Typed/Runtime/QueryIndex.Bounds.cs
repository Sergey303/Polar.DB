namespace Polar.DB.Typed.Runtime;

internal sealed partial class QueryIndex
{
    internal OffsetSelection BetweenPrefix(IComparable[] prefix, IComparable? low, IComparable? high,
        bool includeLow, bool includeHigh)
    {
        if (prefix.Length >= _types.Length) throw new ArgumentException("Range requires a following index key.");
        if (prefix.Length != 0) Validate(prefix);
        IComparable[] Extend(IComparable value) => prefix.Append(value).ToArray();
        if (low != null) Validate(Extend(low));
        if (high != null) Validate(Extend(high));
        int field = prefix.Length;
        if (low != null && high != null && CompareField(low, high, field) * (_descending[field] ? -1 : 1) > 0)
            throw new ArgumentException("Lower bound exceeds upper bound.");
        if (_descending[field]) (low, high, includeLow, includeHigh) = (high, low, includeHigh, includeLow);
        var snapshot = Snapshot();
        int begin = low != null ? Bound(snapshot, Extend(low), !includeLow) :
            prefix.Length == 0 ? 0 : Bound(snapshot, prefix, false);
        int end = high != null ? Bound(snapshot, Extend(high), includeHigh) :
            prefix.Length == 0 ? snapshot.Count : Bound(snapshot, prefix, true);
        return new OffsetSelection(snapshot, begin, Math.Max(begin, end));
    }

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
