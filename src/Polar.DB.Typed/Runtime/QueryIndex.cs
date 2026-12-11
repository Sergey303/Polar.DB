using Polar.DB.Typed.Schema;
using Polar.Universal;

namespace Polar.DB.Typed.Runtime;

// Derived, single-valued index for append-only DbSet. All access is under DbSetGate.
internal sealed partial class QueryIndex : IUIndex
{
    private readonly USequence _source;
    private readonly FieldScheme[] _fields;
    private readonly bool[] _descending;
    private readonly List<IndexEntry> _delta = new();
    private IndexSnapshot _snapshot = new(Array.Empty<IndexEntry>());
    private bool _built;

    internal QueryIndex(USequence source, FieldScheme[] fields, bool[] descending)
    {
        _source = source;
        _fields = fields;
        _descending = descending;
    }

    private IndexEntry MakeEntry(object record, long offset) => new(
        _fields.Select(f => (IComparable)(f.FromStorageValue(f.ReadStorageValue(record))
            ?? throw new InvalidDataException("Null query index key."))).ToArray(), offset);

    private int CompareField(IComparable a, IComparable b, int field)
    {
        int c = a is string s ? StringComparer.Ordinal.Compare(s, (string)b) : a.CompareTo(b);
        return _descending[field] ? -Math.Sign(c) : Math.Sign(c);
    }

    private int Compare(IndexEntry a, IndexEntry b)
    {
        for (int i = 0; i < _fields.Length; i++)
        {
            int c = CompareField(a.Key[i], b.Key[i], i);
            if (c != 0) return c;
        }
        return a.Offset.CompareTo(b.Offset);
    }

    internal IndexSnapshot Snapshot()
    {
        if (!_built) Build();
        if (_delta.Count == 0) return _snapshot;
        _delta.Sort(Compare);
        var merged = new IndexEntry[checked(_snapshot.Entries.Length + _delta.Count)];
        int a = 0, b = 0, n = 0;
        while (a < _snapshot.Entries.Length && b < _delta.Count)
            merged[n++] = Compare(_snapshot.Entries[a], _delta[b]) <= 0
                ? _snapshot.Entries[a++] : _delta[b++];
        while (a < _snapshot.Entries.Length) merged[n++] = _snapshot.Entries[a++];
        while (b < _delta.Count) merged[n++] = _delta[b++];
        _snapshot = new IndexSnapshot(merged);
        _delta.Clear();
        return _snapshot;
    }

    internal OffsetSelection Equal(IComparable[] prefix)
    {
        Validate(prefix);
        var snapshot = Snapshot();
        return new OffsetSelection(snapshot, Bound(snapshot, prefix, false), Bound(snapshot, prefix, true));
    }

    internal OffsetSelection Between(IComparable low, IComparable high, bool includeLow, bool includeHigh)
    {
        Validate(new[] { low }); Validate(new[] { high });
        int logical = CompareField(low, high, 0) * (_descending[0] ? -1 : 1);
        if (logical > 0) throw new ArgumentException("Lower bound exceeds upper bound.");
        var snapshot = Snapshot();
        if (_descending[0]) (low, high, includeLow, includeHigh) = (high, low, includeHigh, includeLow);
        int begin = Bound(snapshot, new[] { low }, !includeLow);
        int end = Bound(snapshot, new[] { high }, includeHigh);
        return new OffsetSelection(snapshot, begin, Math.Max(begin, end));
    }

    private void Validate(IComparable[] prefix)
    {
        if (prefix.Length == 0 || prefix.Length > _fields.Length) throw new ArgumentException("Invalid key prefix.");
        for (int i = 0; i < prefix.Length; i++)
            if (prefix[i] == null || prefix[i].GetType() != _fields[i].ClrType)
                throw new ArgumentException($"Index key {i} expects {_fields[i].ClrType.Name}.");
    }

    private int Bound(IndexSnapshot snapshot, IComparable[] prefix, bool upper)
    {
        int left = 0, right = snapshot.Entries.Length;
        while (left < right)
        {
            int mid = left + (right - left) / 2, c = 0;
            for (int j = 0; j < prefix.Length && c == 0; j++)
                c = CompareField(snapshot.Entries[mid].Key[j], prefix[j], j);
            if (c < 0 || (upper && c == 0)) left = mid + 1;
            else right = mid;
        }
        return left;
    }

    public void Build()
    {
        var entries = new List<IndexEntry>();
        _source.Scan((offset, record) => { entries.Add(MakeEntry(record, offset)); return true; });
        entries.Sort(Compare);
        _snapshot = new IndexSnapshot(entries.ToArray());
        _delta.Clear();
        _built = true;
    }

    public void OnAppendElement(object element, long offset)
    {
        if (_built) _delta.Add(MakeEntry(element, offset));
    }

    public void Clear() { _snapshot = new(Array.Empty<IndexEntry>()); _delta.Clear(); _built = false; }
    public void Refresh() => Clear();
    public void Flush() { }
    public void Close() => Clear();
    public void Dispose() => Clear();
}
