using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;
using Polar.DB.Typed.Concurrency;

namespace Polar.DB.Typed;

/// <summary>Immutable query specification. Evaluated under all participating table gates.</summary>
public sealed partial class IndexSelection<T>
{
    private readonly DbSet<T> _table;
    private readonly Func<OffsetSelection>? _plan;
    private readonly string? _order;
    private readonly QueryDependencies _dependencies;
    internal IndexSelection(DbSet<T> table, Func<OffsetSelection>? plan = null, string? order = null,
        QueryDependencies? dependencies = null)
    { _table = table; _plan = plan; _order = order; _dependencies = dependencies ?? new(table.QueryDependency); }

    internal OffsetSelection Evaluate() => _plan?.Invoke() ?? _table.AllQueryOffsets();
    internal IndexSelection<T> Add(Func<OffsetSelection> next) =>
        new(_table, _plan == null ? next : () => _plan().Intersect(next()), _order, _dependencies);

    public IndexSelection<T> Equal<TKey>(Expression<Func<T, TKey>> field, TKey value)
        where TKey : IComparable<TKey>, IComparable =>
        Add(() => _table.LeadingQueryIndex(IndexDefinition<T>.FieldName(field)).Equal(new IComparable[] { value }));

    public IndexSelection<T> In<TKey>(Expression<Func<T, TKey>> field, IEnumerable<TKey> values)
        where TKey : IComparable<TKey>, IComparable
    {
        ArgumentNullException.ThrowIfNull(values);
        var captured = values.ToArray();
        return Add(() => UnionValues(_table.LeadingQueryIndex(IndexDefinition<T>.FieldName(field)), captured));
    }

    private static OffsetSelection UnionValues<TKey>(QueryIndex index, TKey[] values) where TKey : IComparable
    {
        if (OffsetSpillScope.Current is { } spill)
            return spill.Unique(values.SelectMany(value => index.Equal(new IComparable[] { value }).Offsets()));
        var offsets = new HashSet<long>();
        foreach (TKey value in values)
            offsets.UnionWith(index.Equal(new IComparable[] { value }).Offsets());
        return new OffsetSelection(offsets.ToArray());
    }

    public IndexSelection<T> Between<TKey>(Expression<Func<T, TKey>> field, TKey low, TKey high,
        bool includeLow = true, bool includeHigh = true)
        where TKey : IComparable<TKey>, IComparable =>
        Add(() => _table.LeadingQueryIndex(IndexDefinition<T>.FieldName(field)).Between(low, high, includeLow, includeHigh));

    /// <summary>Match the leading fields of an explicitly named index.</summary>
    public IndexSelection<T> EqualPrefix(string index, params IComparable[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var captured = values.ToArray();
        return Add(() => _table.QueryIndexByName(index).Equal(captured));
    }

    public IndexSelection<T> Intersect(IndexSelection<T> other) => Combine(other, (a, b) => a.Intersect(b));
    public IndexSelection<T> Union(IndexSelection<T> other) => Combine(other, (a, b) => a.Union(b));
    public IndexSelection<T> Except(IndexSelection<T> other) => Combine(other, (a, b) => a.Except(b));

    private IndexSelection<T> Combine(IndexSelection<T> other, Func<OffsetSelection, OffsetSelection, OffsetSelection> combine)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (!ReferenceEquals(_table, other._table)) throw new ArgumentException("Selections belong to different tables.");
        return new(_table, () => combine(Evaluate(), other.Evaluate()), _order, _dependencies.Combine(other._dependencies));
    }

    public IndexSelection<T> GreaterThan<TKey>(Expression<Func<T, TKey>> field, TKey value)
        where TKey : IComparable<TKey>, IComparable =>
        Add(() => _table.LeadingQueryIndex(IndexDefinition<T>.FieldName(field)).GreaterThan(value));

    public IndexSelection<T> StartsWith(Expression<Func<T, string>> field, string prefix) =>
        Add(() => _table.LeadingQueryIndex(IndexDefinition<T>.FieldName(field)).StartsWith(prefix));

    public IndexSelection<T> OrGroup(Func<IndexOrGroup<T>, IndexOrGroup<T>> group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var other = group(new IndexOrGroup<T>(_table)).Selection
            ?? throw new ArgumentException("OR group must contain conditions.");
        return _plan == null ? new IndexSelection<T>(_table, other.Evaluate, _order, _dependencies.Combine(other._dependencies)) : Intersect(other);
    }

    public IndexSelection<T> OrderByIndex(string name)
    {
        if (_plan == null && _table.IsPartialIndex(name))
            throw new InvalidOperationException("Use Index(name).All() to select a partial index explicitly.");
        return new(_table, _plan, name, _dependencies);
    }
    internal OffsetSelection Ordered()
    {
        var order = _order == null ? null : _table.QueryIndexByName(_order).Snapshot();
        if (_plan == null && order != null) return new OffsetSelection(order, 0, order.Count);
        return Evaluate().Order(order);
    }

    public long Count() => _dependencies.Execute(() => (long)Evaluate().Count);

    /// <summary>Describe the evaluated offset selection; may initialize lazy indexes.</summary>
    public IndexQueryPlan Explain() => _dependencies.Execute(() =>
    {
        var ordered = Ordered();
        return new IndexQueryPlan(_order, ordered.Snapshot != null ? "contiguous-index-range" : "materialized-offsets",
            ordered.Count);
    });

    public IReadOnlyList<T> GetPage(long offset, int limit) => Page(offset, limit);
    public IReadOnlyList<T> Page(long offset, int limit) =>
        _dependencies.Execute(() => _table.ReadQueryPage(Ordered(), offset, limit));
    public IndexPage<T> PageWithTotal(long offset, int limit) => _dependencies.Execute(() =>
    {
        var ordered = Ordered();
        return new IndexPage<T>(ordered.Count, offset, _table.ReadQueryPage(ordered, offset, limit));
    });

    public PreparedSelection<T> Prepare() => _dependencies.Execute(() => new PreparedSelection<T>(_table, Ordered(), _dependencies, _dependencies.Capture()));
}

/// <summary>A prepared selection is valid until a participating table mutates.</summary>
public sealed class PreparedSelection<T>
{
    private readonly DbSet<T> _table;
    private readonly OffsetSelection _selection;
    private readonly QueryDependencies _dependencies;
    private readonly long[] _revisions;
    internal PreparedSelection(DbSet<T> table, OffsetSelection selection, QueryDependencies dependencies, long[] revisions)
    { _table = table; _selection = selection; _dependencies = dependencies; _revisions = revisions; }

    public long Count() => _dependencies.Execute(() => { Validate(); return (long)_selection.Count; });
    public IReadOnlyList<T> Page(long offset, int limit) => _dependencies.Execute(() =>
    { Validate(); return _table.ReadQueryPage(_selection, offset, limit); });

    public IReadOnlyList<T> GetPage(long offset, int limit) => Page(offset, limit);

    private void Validate()
    {
        _dependencies.Validate(_revisions);
    }
}

public sealed record IndexPage<T>(long Total, long Offset, IReadOnlyList<T> Items);

public sealed record IndexQueryPlan(string? OrderIndex, string Strategy, long MatchingRows);
