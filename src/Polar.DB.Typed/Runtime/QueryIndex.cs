using Polar.DB.Typed.Schema;
using Polar.Universal;

namespace Polar.DB.Typed.Runtime;

// Derived, single-valued index for append-only DbSet. All access is under DbSetGate.
internal sealed partial class QueryIndex : IUIndex
{
    private readonly USequence _source;
    private readonly FieldScheme[] _fields;
    private readonly bool[] _descending;
    private readonly string[] _fieldNames;
    private readonly Dictionary<long, IndexEntry> _delta = new();
    private readonly HashSet<long> _removed = new();
    private IndexEntry[] _static = Array.Empty<IndexEntry>();
    private IndexSnapshot? _snapshot;
    private long _staticBuilds, _deltaPreparations;
    private bool _built;

    internal QueryIndex(USequence source, FieldScheme[] fields, bool[] descending)
    {
        _source = source;
        _fields = fields;
        _fieldNames = fields.Select(f => f.Name).ToArray();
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
        if (_snapshot != null) return _snapshot;
        var delta = _delta.Values.ToArray();
        Array.Sort(delta, Compare);
        _snapshot = new IndexSnapshot(_static, delta, Compare, ReadEntry, _fieldNames, _removed.Order().ToArray());
        _deltaPreparations++;
        return _snapshot;
    }

    private IndexEntry ReadEntry(long offset) => MakeEntry(_source.GetByOffset(offset), offset);

    internal IndexStorageDiagnostics Diagnostics()
    {
        var snapshot = Snapshot();
        return new(snapshot.StaticCount, snapshot.DynamicCount, _staticBuilds, _deltaPreparations) { CheckpointLoads = _checkpointLoads, ReplayedRows = _replayedRows, RemovedStaticRows = snapshot.RemovedCount };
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
        return snapshot.Bound(entry =>
        {
            int c = 0;
            for (int j = 0; j < prefix.Length && c == 0; j++)
                c = CompareField(entry.Key[j], prefix[j], j);
            return c;
        }, upper);
    }

    public void Build()
    {
        var entries = new List<IndexEntry>();
        _source.Scan((offset, record) => { entries.Add(MakeEntry(record, offset)); return true; });
        entries.Sort(Compare);
        _static = entries.ToArray();
        _snapshot = new IndexSnapshot(_static, Array.Empty<IndexEntry>(), Compare, ReadEntry, _fieldNames);
        _staticBuilds++;
        _delta.Clear();
        _removed.Clear();
        _built = true;
    }

    public void OnAppendElement(object element, long offset)
    {
        if (!_built || _source.IsEmpty(element)) return;
        _delta.Add(offset, MakeEntry(element, offset));
        _snapshot = null;
    }

    internal void RemoveVersion(object oldRecord, long oldOffset)
    {
        if (!_built) return;
        if (!_delta.Remove(oldOffset))
        {
            var entry = MakeEntry(oldRecord, oldOffset);
            int rank = Array.BinarySearch(_static, entry, Comparer<IndexEntry>.Create(Compare));
            if (rank < 0 || !_removed.Add(rank))
                throw new InvalidOperationException("Previous live version missing from query index.");
        }
        _snapshot = null;
    }

    public void Clear() { _snapshot = null; _static = Array.Empty<IndexEntry>(); _delta.Clear(); _removed.Clear(); _built = false; }
    public void Refresh() => Clear();
    public void Flush() { }
    public void Close() => Clear();
    public void Dispose() => Clear();
}
