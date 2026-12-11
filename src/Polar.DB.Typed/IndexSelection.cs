using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

/// <summary>Immutable query specification. Evaluated under its owning table's gate.</summary>
public sealed class IndexSelection<T>
{
    private readonly DbSet<T> _table;
    private readonly Func<OffsetSelection>? _plan;
    private readonly string? _order;
    internal IndexSelection(DbSet<T> table, Func<OffsetSelection>? plan = null, string? order = null)
    { _table = table; _plan = plan; _order = order; }

    internal OffsetSelection Evaluate() => _plan?.Invoke() ?? _table.AllQueryOffsets();
    internal IndexSelection<T> Add(Func<OffsetSelection> next) =>
        new(_table, _plan == null ? next : () => _plan().Intersect(next()), _order);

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
        return new(_table, () => combine(Evaluate(), other.Evaluate()), _order);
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
        return _plan == null ? new IndexSelection<T>(_table, other.Evaluate, _order) : Intersect(other);
    }

    public IndexSelection<T> OrderByIndex(string name) => new(_table, _plan, name);
    internal OffsetSelection Ordered()
    {
        var order = _order == null ? null : _table.QueryIndexByName(_order).Snapshot();
        if (_plan == null && order != null) return new OffsetSelection(order, 0, order.Entries.Length);
        return Evaluate().Order(order);
    }

    public long Count() => _table.ExecuteQuery(() => (long)Evaluate().Count);

    /// <summary>Describe the evaluated offset selection; may initialize lazy indexes.</summary>
    public IndexQueryPlan Explain() => _table.ExecuteQuery(() =>
    {
        var ordered = Ordered();
        return new IndexQueryPlan(_order, ordered.Snapshot != null ? "contiguous-index-range" : "materialized-offsets",
            ordered.Count);
    });

    public IReadOnlyList<T> GetPage(long offset, int limit) => Page(offset, limit);
    public IReadOnlyList<T> Page(long offset, int limit) =>
        _table.ExecuteQuery(() => _table.ReadQueryPage(Ordered(), offset, limit));
    public IndexPage<T> PageWithTotal(long offset, int limit) => _table.ExecuteQuery(() =>
    {
        var ordered = Ordered();
        return new IndexPage<T>(ordered.Count, offset, _table.ReadQueryPage(ordered, offset, limit));
    });

    public PreparedSelection<T> Prepare() => _table.ExecuteQuery(() => new PreparedSelection<T>(_table, Ordered(), _table.QueryRevision));
}

/// <summary>A prepared selection is valid until the next table mutation.</summary>
public sealed class PreparedSelection<T>
{
    private readonly DbSet<T> _table;
    private readonly OffsetSelection _selection;
    private readonly long _revision;
    internal PreparedSelection(DbSet<T> table, OffsetSelection selection, long revision)
    { _table = table; _selection = selection; _revision = revision; }

    public long Count() => _table.ExecuteQuery(() => { Validate(); return (long)_selection.Count; });
    public IReadOnlyList<T> Page(long offset, int limit) => _table.ExecuteQuery(() =>
    { Validate(); return _table.ReadQueryPage(_selection, offset, limit); });

    public IReadOnlyList<T> GetPage(long offset, int limit) => Page(offset, limit);

    private void Validate()
    {
        if (_table.QueryRevision != _revision) throw new InvalidOperationException("Prepared selection invalidated by table mutation.");
    }
}

public sealed record IndexPage<T>(long Total, long Offset, IReadOnlyList<T> Items);

public sealed record IndexQueryPlan(string? OrderIndex, string Strategy, long MatchingRows);
