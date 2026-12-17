using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Runtime;
using Polar.DB.Typed.Schema;

namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    private readonly Dictionary<string, IndexField[]> _queryDefinitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IndexPredicate> _queryPredicates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<object, IComparable[]?>> _queryReaders = new(StringComparer.Ordinal);
    private readonly List<Func<object, IComparable[]?>> _extendedReaders = new();
    private readonly Dictionary<string, QueryIndex> _queryIndexes = new(StringComparer.Ordinal);
    private bool _diskBackedQueryIndexes;
    private readonly HashSet<string> _diskBackedQueryIndexNames = new(StringComparer.Ordinal);
    private FieldScheme[] _queryKeyFields = Array.Empty<FieldScheme>();
    internal QueryDependency QueryDependency { get; }
    internal long QueryRevision { get; private set; }

    private void ConfigureQueryIndexes(DbSetOptions<T> options)
    {
        _diskBackedQueryIndexes = options.DiskBackedQueryIndexes;
        foreach (string name in options.DiskBackedQueryIndexNames)
        {
            if (!options.QueryIndexes.ContainsKey(name)) throw new ArgumentException($"Unknown disk-backed query index '{name}'.");
            _diskBackedQueryIndexNames.Add(name);
        }
        foreach (var pair in options.QueryPredicates) _queryPredicates.Add(pair.Key, pair.Value);
        foreach (var pair in options.QueryIndexes)
        {
            foreach (var field in pair.Value)
            {
                if (field.Compute != null)
                {
                    if (_scheme.Fields.Any(f => f.Name == field.Name) || field.Name == Scheme<T>.TombstoneField)
                        throw new ArgumentException($"Index {pair.Key}: computed key shadows a storage field.");
                }
                else if (_scheme.GetField(field.Name).ClrType != field.Type)
                    throw new ArgumentException($"Index {pair.Key}: invalid field type.");
            }
            _queryDefinitions.Add(pair.Key, pair.Value);
            var reader = CreateIndexKeyReader(pair.Value, _queryPredicates.GetValueOrDefault(pair.Key));
            _queryReaders.Add(pair.Key, reader);
            if (IsPartialIndex(pair.Key) || pair.Value.Any(f => f.Compute != null))
                _extendedReaders.Add(reader);
        }
        _queryKeyFields = _queryDefinitions.Where(p => !IsPartialIndex(p.Key) && p.Value.All(f => f.Compute == null))
            .SelectMany(p => p.Value).Select(f => f.Name)
            .Distinct(StringComparer.Ordinal).Select(_scheme.GetField).ToArray();
    }

    private Func<object, IComparable[]?> CreateIndexKeyReader(IndexField[] fields, IndexPredicate? predicate)
    {
        var storage = fields.Select(f => f.Compute == null ? _scheme.GetField(f.Name) : null).ToArray();
        bool hydrate = predicate != null || fields.Any(f => f.Compute != null);
        return record =>
        {
            object? row = hydrate ? _scheme.FromRecord(record) : null;
            if (predicate != null && !predicate.Test(row!)) return null;
            var keys = new IComparable[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                object? key = fields[i].Compute != null ? fields[i].Compute!(row!) :
                    storage[i]!.FromStorageValue(storage[i]!.ReadStorageValue(record));
                if (key is not IComparable comparable || key.GetType() != fields[i].Type)
                    throw new ArgumentException($"Query index key '{fields[i].Name}' requires a non-null {fields[i].Type.Name}.");
                keys[i] = comparable;
            }
            return keys;
        };
    }

    private void ValidateQueryKeys(object record)
    {
        foreach (var field in _queryKeyFields)
        {
            if (field.FromStorageValue(field.ReadStorageValue(record)) is not IComparable)
                throw new ArgumentException($"Query index field '{field.Name}' requires a non-null comparable key.");
        }
        foreach (var reader in _extendedReaders) _ = reader(record);
    }

    internal bool IsPartialIndex(string name) => _queryPredicates.ContainsKey(name);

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
        _queryDefinitions.Where(p => !IsPartialIndex(p.Key) && p.Value[0].Compute == null && p.Value[0].Name == field)
            .OrderBy(p => p.Value.Length).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault().Key;

    internal QueryIndex QueryIndexByName(string name, QueryPrefixVerification? verification = null)
    {
        if (_queryIndexes.TryGetValue(name, out var found)) return found;
        if (!_queryDefinitions.TryGetValue(name, out var definition))
            throw new InvalidOperationException($"Query index '{name}' is not configured.");

        var index = new QueryIndex(_owner.Active, definition.Select(f => f.Name).ToArray(),
            definition.Select(f => f.Type).ToArray(), definition.Select(f => f.Descending).ToArray(),
            _queryReaders[name], IsPartialIndex(name));
        string checkpointName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(name))) + ".qidx";
        var fingerprint = QueryCheckpointCodec.Definition(name,
            _scheme.Fields.Select(f => (f.Name, f.ClrType, (int)f.PolarType.Vid)).Concat(
                _scheme.TombstonesEnabled ? new[] { (Scheme<T>.TombstoneField, typeof(bool), (int)PTypeEnumeration.boolean) }
                    : Array.Empty<(string, Type, int)>()),
            definition.Select(f => (f.Name, f.Descending)));
        if (IsPartialIndex(name) || definition.Any(f => f.Compute != null))
            fingerprint = QueryCheckpointCodec.ExtendedDefinition(fingerprint, _queryPredicates.GetValueOrDefault(name)?.Version, definition);
        index.ConfigureCheckpoint(new QueryCheckpointStore(Path.Combine(_tablePath, checkpointName),
            Path.Combine(_tablePath, "data-00.bin"), fingerprint, definition.Select(f => f.Type).ToArray(), _diskBackedQueryIndexes || _diskBackedQueryIndexNames.Contains(name)));
        if (_hasVersionChangesSinceOpen) index.Build();
        else index.Open(_liveCount, verification);
        _queryIndexes.Add(name, index);
        UpdateActiveExternalKeyIndexes();
        return index;
    }

    internal OffsetSelection AllQueryOffsets()
    {
        string? complete = _queryDefinitions.Keys.FirstOrDefault(name => !IsPartialIndex(name));
        if (complete != null)
        {
            var snapshot = QueryIndexByName(complete).Snapshot();
            return new OffsetSelection(snapshot, 0, snapshot.Count);
        }
        if (OffsetSpillScope.Current is { } spill)
            return spill.StoreScan(emit => _owner.Active.Scan((offset, _) => { emit(offset); return true; }));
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
