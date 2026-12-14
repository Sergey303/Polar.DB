using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;
using Polar.DB.Typed.Concurrency;

namespace Polar.DB.Typed;

public sealed partial class IndexSelection<T>
{
    /// <summary>Build a prepared, stable logical-key ordered view.</summary>
    public IndexView<T> View() => new(_table, Evaluate, _dependencies);

    /// <summary>Aggregate non-null values from the selected rows (ordinal strings).</summary>
    public IndexAggregate<TKey> Aggregate<TKey>(Expression<Func<T,TKey>> field,int maxRows=1_000_000,long maxWork=20_000_000,
        CancellationToken cancellation=default)
        where TKey : IComparable<TKey>, IComparable
    {
        if(maxRows<=0 || maxWork<=0) throw new ArgumentOutOfRangeException("Aggregate limits must be positive.");
        var budget=new ViewBudget(maxRows,maxWork,cancellation);
        budget.Visit(0);
        string name = IndexDefinition<T>.FieldName(field);
        _table.ValidateProjectionField<TKey>(name);
        return _dependencies.Execute(() =>
        {
            var selection = _plan == null ? _table.ProjectionOffsets(name) : Evaluate();
            budget.CheckRows(selection.Count);
            var distinct = new HashSet<TKey>();
            TKey? min = default, max = default;
            long count = 0;
            foreach (var (_, key) in _table.ReadQueryKeys<TKey>(selection,name,out _))
            {
                budget.Visit();
                if (key is null) continue;
                if (count == 0 || ViewKeyComparer.Compare(key,min!) < 0) min = key;
                if (count == 0 || ViewKeyComparer.Compare(key,max!) > 0) max = key;
                distinct.Add(key); count++;
            }
            return new IndexAggregate<TKey>(selection.Count,count,distinct.Count,count != 0,min,max);
        });
    }

    internal QueryDependencies ViewDependencies => _dependencies;
    internal DbSet<T> ViewTable => _table;
    internal OffsetSelection ViewOffsets(string field,string second) => _plan == null ? _table.ProjectionOffsets(field,second) : Evaluate();
}

public sealed record IndexAggregate<TKey>(long RowCount, long ValueCount, long DistinctCount,
    bool HasValues, TKey? Min, TKey? Max);
