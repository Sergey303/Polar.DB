using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Runtime;
using Polar.DB.Typed.Schema;

namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    private readonly Dictionary<string, IndexField[]> _queryDefinitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueryIndex> _queryIndexes = new(StringComparer.Ordinal);
    private FieldScheme[] _queryKeyFields = Array.Empty<FieldScheme>();
    internal QueryDependency QueryDependency { get; }
    internal long QueryRevision { get; private set; }

    private void ConfigureQueryIndexes(DbSetOptions<T> options)
    {
        foreach (var pair in options.QueryIndexes)
        {
            foreach (var field in pair.Value)
            {
                if (_scheme.GetField(field.Name).ClrType != field.Type)
                    throw new ArgumentException($"Index {pair.Key}: invalid field type.");
            }
            _queryDefinitions.Add(pair.Key, pair.Value);
        }
        _queryKeyFields = _queryDefinitions.Values.SelectMany(x => x).Select(x => x.Name)
            .Distinct(StringComparer.Ordinal).Select(_scheme.GetField).ToArray();
    }

    private void ValidateQueryKeys(object record)
    {
        foreach (var field in _queryKeyFields)
        {
            if (field.FromStorageValue(field.ReadStorageValue(record)) is not IComparable)
                throw new ArgumentException($"Query index field '{field.Name}' requires a non-null comparable key.");
        }
    }

    public IndexSelection<T> Query()
    {
        ThrowIfDisposed();
        return new IndexSelection<T>(this);
    }

    public TableIndex<T> Index(string name)
    {
        ThrowIfDisposed();
        if (!_queryDefinitions.ContainsKey(name))
            throw new InvalidOperationException($"Query index '{name}' is not configured.");
        return new TableIndex<T>(this, name);
    }

    internal QueryIndex LeadingQueryIndex(string field)
    {
        string name = FindLeadingQueryIndex(field)
            ?? throw new InvalidOperationException($"No query index starts with '{field}'.");
        return QueryIndexByName(name);
    }

    internal string? FindLeadingQueryIndex(string field) =>
        _queryDefinitions.Where(p => p.Value[0].Name == field)
            .OrderBy(p => p.Value.Length).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault().Key;

    internal QueryIndex QueryIndexByName(string name)
    {
        if (_queryIndexes.TryGetValue(name, out var found)) return found;
        if (!_queryDefinitions.TryGetValue(name, out var definition))
            throw new InvalidOperationException($"Query index '{name}' is not configured.");

        var index = new QueryIndex(_owner.Active, definition.Select(f => _scheme.GetField(f.Name)).ToArray(),
            definition.Select(f => f.Descending).ToArray());
        string checkpointName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(name))) + ".qidx";
        var fingerprint = QueryCheckpointCodec.Definition(name,
            _scheme.Fields.Select(f => (f.Name, f.ClrType, (int)f.PolarType.Vid)).Concat(
                _scheme.TombstonesEnabled ? new[] { (Scheme<T>.TombstoneField, typeof(bool), (int)PTypeEnumeration.boolean) }
                    : Array.Empty<(string, Type, int)>()),
            definition.Select(f => (f.Name, f.Descending)));
        index.ConfigureCheckpoint(new QueryCheckpointStore(Path.Combine(_tablePath, checkpointName),
            Path.Combine(_tablePath, "data-00.bin"), fingerprint, definition.Select(f => f.Type).ToArray()));
        if (_hasVersionChangesSinceOpen) index.Build();
        else index.Open(_liveCount);
        _queryIndexes.Add(name, index);
        UpdateActiveExternalKeyIndexes();
        return index;
    }

    internal OffsetSelection AllQueryOffsets()
    {
        if (_queryDefinitions.Count != 0)
        {
            var snapshot = QueryIndexByName(_queryDefinitions.Keys.First()).Snapshot();
            return new OffsetSelection(snapshot, 0, snapshot.Count);
        }
        var offsets = new List<long>();
        _owner.Active.Scan((offset, _) => { offsets.Add(offset); return true; });
        return new OffsetSelection(offsets.ToArray());
    }

    internal TResult ExecuteQuery<TResult>(Func<TResult> execute)
    {
        ThrowIfDisposed();
        TResult result = default!;
        // Lazy index build and delta publication are writes to derived state.
        // Materialize the bounded result inside the gate; no shared cursor escapes.
        _gate.Write(() => result = execute());
        return result;
    }

    internal IReadOnlyList<T> ReadQueryPage(OffsetSelection selection, long offset, int limit)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset >= selection.Count || limit == 0) return Array.Empty<T>();
        int count = (int)Math.Min(limit, selection.Count - offset);
        var result = new T[count];
        int i = 0;
        foreach (long rowOffset in selection.Offsets((int)offset, count))
            result[i++] = _scheme.FromRecord(_owner.Active.GetByOffset(rowOffset));
        return result;
    }
}
