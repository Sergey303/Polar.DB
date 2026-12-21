using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexSelection<T>
{
    /// <summary>Distinct non-null keys, with ordinal string equality and native typed equality.</summary>
    public IReadOnlyList<TKey> ProjectKeys<TKey>(Expression<Func<T, TKey>> field)
        where TKey : IComparable<TKey>, IComparable =>
        ProjectKeysWithDiagnostics(field).Keys;

    /// <summary>Counts key extraction reads, excluding lazy index construction.</summary>
    public IndexKeyProjection<TKey> ProjectKeysWithDiagnostics<TKey>(Expression<Func<T, TKey>> field)
        where TKey : IComparable<TKey>, IComparable
    {
        string name = IndexDefinition<T>.FieldName(field);
        _table.ValidateProjectionField<TKey>(name);
        return _dependencies.Execute(() => ProjectCore<TKey>(name));
    }

    private IndexKeyProjection<TKey> ProjectCore<TKey>(string field)
        where TKey : IComparable<TKey>, IComparable
    {
        var selection = _plan == null ? _table.ProjectionOffsets(field) : Evaluate();
        var keys = _table.ReadQueryKeys<TKey>(selection, field, out bool covered)
            .Select(pair => pair.Key).Where(key => key is not null).Distinct().ToArray();
        return new(keys, covered ? selection.Count : 0, covered ? 0 : selection.Count);
    }

    /// <summary>Keep left rows with at least one matching right key. Right duplicates do not multiply rows.</summary>
    public IndexSelection<T> SemiJoin<TRight, TKey>(Expression<Func<T, TKey>> leftField,
        IndexSelection<TRight> right, Expression<Func<TRight, TKey>> rightField)
        where TKey : IComparable<TKey>, IComparable =>
        Join(leftField, right, rightField, false);

    /// <summary>Keep left rows without a matching right key, relative to this selection.</summary>
    public IndexSelection<T> AntiJoin<TRight, TKey>(Expression<Func<T, TKey>> leftField,
        IndexSelection<TRight> right, Expression<Func<TRight, TKey>> rightField)
        where TKey : IComparable<TKey>, IComparable =>
        Join(leftField, right, rightField, true);

    private IndexSelection<T> Join<TRight, TKey>(Expression<Func<T, TKey>> leftField,
        IndexSelection<TRight> right, Expression<Func<TRight, TKey>> rightField, bool anti)
        where TKey : IComparable<TKey>, IComparable
    {
        ArgumentNullException.ThrowIfNull(right);
        string leftName = IndexDefinition<T>.FieldName(leftField);
        string rightName = IndexDefinition<TRight>.FieldName(rightField);
        _table.ValidateProjectionField<TKey>(leftName);
        right._table.ValidateProjectionField<TKey>(rightName);
        return new(_table, () =>
        {
            if (OffsetSpillScope.Current is { } spill)
            {
                var lhs = _plan == null ? _table.ProjectionOffsets(leftName) : Evaluate();
                var rhs = right._plan == null ? right._table.ProjectionOffsets(rightName) : right.Evaluate();
                return spill.Join(lhs, rhs, _table.ReadQueryKeys<TKey>(lhs, leftName, out _),
                    right._table.ReadQueryKeys<TKey>(rhs, rightName, out _), anti);
            }
            var keys = right.ProjectCore<TKey>(rightName).Keys.ToHashSet();
            if (keys.Count == 0)
                return anti ? Evaluate() : new OffsetSelection(Array.Empty<long>());

            // When right keys are sparse, probe a matching leading index on the
            // left rather than decoding all left candidates.
            string? index = _table.FindLeadingQueryIndex(leftName);
            if (!anti && index != null && (long)keys.Count * 64 <= _table.QueryRowCount)
            {
                var matches = UnionValues(_table.QueryIndexByName(index), keys.ToArray());
                return _plan == null ? matches : Evaluate().Intersect(matches);
            }

            var selection = _plan == null ? _table.ProjectionOffsets(leftName) : Evaluate();
            return new OffsetSelection(_table.ReadQueryKeys<TKey>(selection, leftName, out _)
                .Where(pair => (pair.Key is not null && keys.Contains(pair.Key)) != anti)
                .Select(pair => pair.Offset).ToArray());
        }, _order, _dependencies.Combine(right._dependencies));
    }
}

public sealed record IndexKeyProjection<TKey>(IReadOnlyList<TKey> Keys, long IndexKeyReads, long RawRowReads);
