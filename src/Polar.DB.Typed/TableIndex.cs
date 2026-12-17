using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

/// <summary>A named index in one typed table. Key arguments match its leading fields.</summary>
public sealed class TableIndex<T>
{
    private readonly DbSet<T> _table;
    private readonly string _name;
    internal TableIndex(DbSet<T> table, string name) { _table = table; _name = name; }
    /// <summary>Consolidate this process-local index explicitly; does not rewrite data.</summary>
    public void Rebuild() => _table.ExecuteQuery(() => { _table.QueryIndexByName(_name).Build(); return true; });
    /// <summary>Persist the current index and its source checkpoint explicitly.</summary>
    public void Checkpoint() => _table.ExecuteQuery(() => { _table.QueryIndexByName(_name).Checkpoint(_table.QueryRowCount); return true; });
    public IndexStorageDiagnostics Diagnostics() => _table.ExecuteQuery(() => _table.QueryIndexByName(_name).Diagnostics());
    public IndexSelection<T> All() => new(_table, () =>
    {
        var snapshot = _table.QueryIndexByName(_name).Snapshot();
        return new OffsetSelection(snapshot, 0, snapshot.Count);
    }, _name);
    public IndexSelection<T> Equal(params IComparable[] prefix) => All().EqualPrefix(_name, prefix);
    public IndexSelection<T> In<TKey>(IEnumerable<TKey> values) where TKey : IComparable
    {
        ArgumentNullException.ThrowIfNull(values);
        var captured = values.ToArray();
        return All().Add(() =>
        {
            var index = _table.QueryIndexByName(_name);
            if (OffsetSpillScope.Current is { } spill)
                return spill.Unique(captured.SelectMany(value => index.Equal(new IComparable[] { value }).Offsets()));
            var offsets = new HashSet<long>();
            foreach (var value in captured)
                offsets.UnionWith(index.Equal(new IComparable[] { value }).Offsets());
            return new OffsetSelection(offsets.ToArray());
        });
    }
    public IndexSelection<T> Between(IComparable low, IComparable high, bool includeLow = true, bool includeHigh = true) =>
        All().Add(() => _table.QueryIndexByName(_name).Between(low, high, includeLow, includeHigh));
    /// <summary>Equality on a leading tuple, followed by a range on the next key. Null bounds are open.</summary>
    public IndexSelection<T> BetweenPrefix(IComparable[] prefix, IComparable? low, IComparable? high,
        bool includeLow = true, bool includeHigh = true)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        var captured = prefix.ToArray();
        return All().Add(() => _table.QueryIndexByName(_name).BetweenPrefix(captured, low, high, includeLow, includeHigh));
    }

    public IndexSelection<T> GreaterThan(IComparable value) =>
        All().Add(() => _table.QueryIndexByName(_name).GreaterThan(value));
    public IndexSelection<T> StartsWith(string prefix) =>
        All().Add(() => _table.QueryIndexByName(_name).StartsWith(prefix));
    public IReadOnlyList<T> GetPage(long offset, int limit) => All().Page(offset, limit);
}

/// <summary>All conditions within an OR group are alternatives.</summary>
public sealed class IndexOrGroup<T>
{
    private readonly DbSet<T> _table;
    internal IndexSelection<T>? Selection { get; private set; }
    internal IndexOrGroup(DbSet<T> table) => _table = table;
    private IndexOrGroup<T> Add(IndexSelection<T> condition)
    {
        Selection = Selection == null ? condition : Selection.Union(condition);
        return this;
    }
    public IndexOrGroup<T> Equal<TKey>(Expression<Func<T, TKey>> field, TKey value)
        where TKey : IComparable<TKey>, IComparable => Add(_table.Query().Equal(field, value));
    public IndexOrGroup<T> In<TKey>(Expression<Func<T, TKey>> field, IEnumerable<TKey> values)
        where TKey : IComparable<TKey>, IComparable => Add(_table.Query().In(field, values));
    public IndexOrGroup<T> Between<TKey>(Expression<Func<T, TKey>> field, TKey low, TKey high)
        where TKey : IComparable<TKey>, IComparable => Add(_table.Query().Between(field, low, high));
}

/// <summary>Process-local static/dynamic index preparation counters.</summary>
public sealed record IndexStorageDiagnostics(int StaticRows, int DynamicRows, long StaticBuilds, long DeltaPreparations)
{
    public long CheckpointLoads { get; init; }
    public long ReplayedRows { get; init; }
    public int RemovedStaticRows { get; init; }
    public bool FileBacked { get; init; }
    public int ResidentStaticRows { get; init; }
    public long DiskBlockReads { get; init; }
    public long DiskDecodedRows { get; init; }
    public int DiskDirectoryEntries { get; init; }
    public int ExternalBuildRuns { get; init; }
    public int ExternalBuildMergePasses { get; init; }
    public int ExternalBuildPeakRows { get; init; }
    public long PersistentDirectoryLoads { get; init; }
    public long CheckpointVerifiedRows { get; init; }
    public long PersistentRankMapLoads { get; init; }
}
