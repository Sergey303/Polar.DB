using System.Linq.Expressions;
using Polar.DB.Typed.Concurrency;

namespace Polar.DB.Typed.Runtime;

internal static class ViewKeyComparer
{
    internal static int Compare(IComparable a, IComparable b) =>
        a is string s ? StringComparer.Ordinal.Compare(s,(string)b) : a.CompareTo(b);
}

internal sealed record ViewKeySource(QueryDependencies Dependencies,
    Func<OffsetSelection,ViewBudget,Dictionary<long,IComparable[]>> Read, string? ScalarField = null,
    string? RelatedField = null, Type? RelatedValueType = null,
    Func<string,ViewBudget,CancellationToken,DiskRelatedLookup>? OpenRelated = null)
{
    internal static ViewKeySource Scalar<T,TKey>(DbSet<T> table, Expression<Func<T,TKey>> field)
        where TKey : IComparable<TKey>, IComparable
    {
        string name = IndexDefinition<T>.FieldName(field);
        table.ValidateProjectionField<TKey>(name);
        return new(new(table.QueryDependency),(selection,budget) =>
        {
            var result = new Dictionary<long,IComparable[]>();
            foreach (var (offset,key) in table.ReadQueryKeys<TKey>(selection,name,out _))
            {
                budget.Visit();
                if (key is not null) result.Add(offset,new IComparable[]{key});
            }
            return result;
        }, name);
    }

    internal static ViewKeySource Related<T,TRight,TJoin,TKey>(DbSet<T> table,
        Expression<Func<T,TJoin>> leftField, IndexSelection<TRight> right,
        Expression<Func<TRight,TJoin>> rightField, Expression<Func<TRight,TKey>> valueField)
        where TJoin : IComparable<TJoin>, IComparable
        where TKey : IComparable<TKey>, IComparable
    {
        ArgumentNullException.ThrowIfNull(right);
        string left = IndexDefinition<T>.FieldName(leftField);
        string join = IndexDefinition<TRight>.FieldName(rightField);
        string value = IndexDefinition<TRight>.FieldName(valueField);
        table.ValidateProjectionField<TJoin>(left);
        right.ViewTable.ValidateProjectionField<TJoin>(join);
        right.ViewTable.ValidateProjectionField<TKey>(value);
        return new(new QueryDependencies(table.QueryDependency).Combine(right.ViewDependencies),(selection,budget) =>
        {
            var leftKeys = new Dictionary<long,TJoin>();
            var needed = new HashSet<TJoin>();
            foreach (var (offset,key) in table.ReadQueryKeys<TJoin>(selection,left,out _))
            {
                budget.Visit();
                if (key is not null) { leftKeys.Add(offset,key); needed.Add(key); }
            }
            var result = new Dictionary<long,IComparable[]>();
            if (needed.Count == 0) return result;
            var values = new Dictionary<TJoin,HashSet<TKey>>();
            var rightRows = right.ViewOffsets(join,value);
            budget.CheckRows(rightRows.Count);
            foreach (var (key,item) in right.ViewTable.ReadViewPairs<TJoin,TKey>(rightRows,join,value))
            {
                budget.Visit();
                if (key is null || item is null || !needed.Contains(key)) continue;
                if (!values.TryGetValue(key,out var set)) values.Add(key,set=new());
                set.Add(item);
            }
            // Share each distinct value array across left rows with the same join key.
            var arrays = values.ToDictionary(p=>p.Key,p=>p.Value.Cast<IComparable>().ToArray());
            foreach (var (offset,key) in leftKeys)
            {
                budget.Visit();
                if (arrays.TryGetValue(key,out var array)) result.Add(offset,array);
            }
            return result;
        }, RelatedField: left, RelatedValueType: typeof(TKey), OpenRelated: (prefix,budget,cancellation) =>
        {
            var rows = right.ViewOffsets(join,value);
            budget.CheckRows(rows.Count);
            return DiskRelatedLookup.Build(prefix, right.ViewTable.ReadViewPairs<TJoin,TKey>(rows,join,value), budget, cancellation);
        });
    }
}

internal sealed class ViewBudget(int maxRows, long maxWork, CancellationToken cancellation)
{
    private long _work;
    internal void CheckRows(long rows)
    {
        cancellation.ThrowIfCancellationRequested();
        if (rows > maxRows) throw new InvalidOperationException("Prepared view row limit exceeded.");
    }
    internal void Visit(long count = 1)
    {
        cancellation.ThrowIfCancellationRequested();
        _work = checked(_work + count);
        if (_work > maxWork) throw new InvalidOperationException("Prepared view work limit exceeded.");
    }
}
