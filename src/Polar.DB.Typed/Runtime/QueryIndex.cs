using Polar.Universal;

namespace Polar.DB.Typed.Runtime;

// Derived, single-valued index for live DbSet rows. All access is under DbSetGate.
internal sealed partial class QueryIndex : IUIndex
{
    private readonly USequence _source;
    private readonly Type[] _types;
    private readonly Func<object, IComparable[]?> _readKeys;
    private readonly bool _partial;
    private readonly bool[] _descending;
    private readonly string[] _fieldNames;
    private readonly Dictionary<long, IndexEntry> _delta = new();
    private readonly HashSet<long> _removed = new();
    private IReadOnlyList<IndexEntry> _static = Array.Empty<IndexEntry>();
    private IndexSnapshot? _snapshot;
    // Prepared selections can retain an older immutable backing across checkpoint.
    // Track the handle separately: the backing and its decoded keys may be
    // collected, but disposal must not depend on when a file finalizer runs.
    private readonly List<(WeakReference<DiskIndexEntries> Backing, IDisposable Handle)> _diskBackings = new();

    private void SetStatic(IReadOnlyList<IndexEntry> entries)
    {
        for (int i = _diskBackings.Count - 1; i >= 0; i--)
            if (!_diskBackings[i].Backing.TryGetTarget(out _))
            {
                _diskBackings[i].Handle.Dispose();
                _diskBackings.RemoveAt(i);
            }
        if (entries is DiskIndexEntries disk) _diskBackings.Add((new(disk), disk.FileHandle));
        _static = entries;
    }
    private long _staticBuilds, _deltaPreparations;
    private int _externalBuildRuns, _externalBuildMergePasses, _externalBuildPeakRows;
    private bool _built;

    internal QueryIndex(USequence source, string[] fieldNames, Type[] types, bool[] descending,
        Func<object, IComparable[]?> readKeys, bool partial)
    {
        _source = source;
        _types = types;
        _fieldNames = fieldNames;
        _descending = descending;
        _readKeys = readKeys;
        _partial = partial;
    }

    private IndexEntry? MakeEntry(object record, long offset)
    {
        var keys = _readKeys(record);
        return keys == null ? null : new(keys, offset);
    }

    private int CompareField(IComparable a, IComparable b, int field)
    {
        int c = a is string s ? StringComparer.Ordinal.Compare(s, (string)b) : a.CompareTo(b);
        return _descending[field] ? -Math.Sign(c) : Math.Sign(c);
    }

    private int Compare(IndexEntry a, IndexEntry b)
    {
        for (int i = 0; i < _types.Length; i++)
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

    private IndexEntry? ReadEntry(long offset) => MakeEntry(_source.GetByOffset(offset), offset);

    internal IndexStorageDiagnostics Diagnostics()
    {
        var snapshot = Snapshot();
        return new(snapshot.StaticCount, snapshot.DynamicCount, _staticBuilds, _deltaPreparations) { CheckpointLoads = _checkpointLoads, ReplayedRows = _replayedRows, RemovedStaticRows = snapshot.RemovedCount,
            FileBacked = _static is DiskIndexEntries,
            ResidentStaticRows = _static is DiskIndexEntries disk ? disk.ResidentRows : _static.Count,
            DiskBlockReads = (_static as DiskIndexEntries)?.BlockReads ?? 0,
            DiskDecodedRows = (_static as DiskIndexEntries)?.DecodedRows ?? 0,
            DiskDirectoryEntries = (_static as DiskIndexEntries)?.DirectoryEntries ?? 0,
            ExternalBuildRuns = _externalBuildRuns, ExternalBuildMergePasses = _externalBuildMergePasses,
            ExternalBuildPeakRows = _externalBuildPeakRows,
            PersistentDirectoryLoads = _directoryLoads, CheckpointVerifiedRows = _verifiedRows, PersistentRankMapLoads = _rankMapLoads };
    }

    internal void ValidateProjection<TKey>(string key)
    {
        int position = Array.IndexOf(_fieldNames, key);
        if (position < 0 || _types[position] != typeof(TKey))
            throw new ArgumentException("Unknown index key or incompatible key type.");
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
        if (prefix.Length == 0 || prefix.Length > _types.Length) throw new ArgumentException("Invalid key prefix.");
        for (int i = 0; i < prefix.Length; i++)
            if (prefix[i] == null || prefix[i].GetType() != _types[i])
                throw new ArgumentException($"Index key {i} expects {_types[i].Name}.");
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
        void Scan(Action<IndexEntry> emit) => _source.Scan((offset, record) =>
        {
            if (MakeEntry(record, offset) is { } entry) emit(entry);
            return true;
        });
        var builder = _checkpointStore?.ExternalBuilder(Compare);
        if (builder != null)
        {
            SetStatic(builder.Build(Scan));
            _externalBuildRuns = builder.InitialRuns;
            _externalBuildMergePasses = builder.MergePasses;
            _externalBuildPeakRows = builder.PeakBufferedRows;
        }
        else
        {
            var entries = new List<IndexEntry>();
            Scan(entries.Add);
            entries.Sort(Compare);
            SetStatic(entries.ToArray());
        }
        _snapshot = new IndexSnapshot(_static, Array.Empty<IndexEntry>(), Compare, ReadEntry, _fieldNames);
        _staticBuilds++;
        _delta.Clear();
        _removed.Clear();
        _built = true;
    }

    public void OnAppendElement(object element, long offset)
    {
        if (!_built || _source.IsEmpty(element)) return;
        if (MakeEntry(element, offset) is not { } entry) return;
        _delta.Add(offset, entry);
        _snapshot = null;
    }

    internal void RemoveVersion(object oldRecord, long oldOffset)
    {
        if (!_built) return;
        if (!_delta.Remove(oldOffset))
        {
            if (MakeEntry(oldRecord, oldOffset) is not { } entry) return;
            int low = IndexSnapshot.Bound(_static, candidate => Compare(candidate, entry), false);
            int rank = low < _static.Count && Compare(_static[low], entry) == 0 ? low : -1;
            if (rank < 0 || !_removed.Add(rank))
                throw new InvalidOperationException("Previous live version missing from query index.");
        }
        _snapshot = null;
    }

    public void Clear()
    {
        _snapshot = null;
        _static = Array.Empty<IndexEntry>();
        foreach (var reference in _diskBackings)
        {
            if (reference.Backing.TryGetTarget(out var backing)) backing.Dispose();
            else reference.Handle.Dispose();
        }
        _diskBackings.Clear();
        _delta.Clear(); _removed.Clear(); _built = false;
    }
    public void Refresh() => Clear();
    public void Flush() { }
    public void Close() => Clear();
    public void Dispose() => Clear();
}
