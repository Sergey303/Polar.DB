using System.Linq.Expressions;
using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public enum RelatedReduction { Min, Max }

/// <summary>Immutable view builder. OrderBy calls append lexicographic keys.</summary>
public sealed partial class IndexView<T>
{
    private readonly DbSet<T> _table;
    private readonly Func<OffsetSelection> _evaluate;
    private readonly QueryDependencies _dependencies;
    private readonly ViewSort[] _sorts;
    private sealed record ViewSort(ViewKeySource Source, RelatedReduction Reduction, bool Descending);

    internal IndexView(DbSet<T> table,Func<OffsetSelection> evaluate,QueryDependencies dependencies)
        : this(table,evaluate,dependencies,Array.Empty<ViewSort>()) { }

    private IndexView(DbSet<T> table,Func<OffsetSelection> evaluate,QueryDependencies dependencies,ViewSort[] sorts)
    { _table=table; _evaluate=evaluate; _dependencies=dependencies; _sorts=sorts; }

    public IndexView<T> OrderBy<TKey>(Expression<Func<T,TKey>> field,bool descending=false)
        where TKey : IComparable<TKey>, IComparable =>
        Add(ViewKeySource.Scalar(_table,field),RelatedReduction.Min,descending);

    public IndexView<T> OrderByRelated<TRight,TJoin,TKey>(Expression<Func<T,TJoin>> leftField,
        IndexSelection<TRight> right,Expression<Func<TRight,TJoin>> rightField,
        Expression<Func<TRight,TKey>> valueField,RelatedReduction reduction,bool descending=false)
        where TJoin : IComparable<TJoin>, IComparable
        where TKey : IComparable<TKey>, IComparable =>
        Add(ViewKeySource.Related(_table,leftField,right,rightField,valueField),reduction,descending);

    private IndexView<T> Add(ViewKeySource source,RelatedReduction reduction,bool descending)
    {
        if (!Enum.IsDefined(reduction)) throw new ArgumentOutOfRangeException(nameof(reduction));
        if (_sorts.Length >= 8) throw new InvalidOperationException("At most eight sort keys are supported.");
        return new(_table,_evaluate,_dependencies.Combine(source.Dependencies),
            _sorts.Append(new ViewSort(source,reduction,descending)).ToArray());
    }

    public PreparedSelection<T> Prepare(int maxRows=1_000_000,long maxWork=20_000_000,
        CancellationToken cancellation=default)
    {
        var budget=NewBudget(maxRows,maxWork,cancellation);
        return _dependencies.Execute(() =>
        {
            var selection=_evaluate();
            var ordered=Order(selection,budget);
            return new PreparedSelection<T>(_table,ordered,_dependencies,_dependencies.Capture());
        });
    }

    private static ViewBudget NewBudget(int maxRows,long maxWork,CancellationToken cancellation)
    {
        if (maxRows<=0 || maxWork<=0) throw new ArgumentOutOfRangeException("View limits must be positive.");
        cancellation.ThrowIfCancellationRequested();
        return new(maxRows,maxWork,cancellation);
    }

    private OffsetSelection Order(OffsetSelection selection,ViewBudget budget)
    {
        budget.CheckRows(selection.Count);
        var identities=new Dictionary<long,IComparable>();
        foreach(var (offset,key) in _table.ReadViewIdentity(selection))
        { budget.Visit(); identities.Add(offset,key); }
        var keys=new Dictionary<long,IComparable>[_sorts.Length];
        for(int i=0;i<_sorts.Length;i++)
        {
            var sort=_sorts[i];
            var map=new Dictionary<long,IComparable>();
            var reductions=new Dictionary<IComparable[],IComparable>(ReferenceEqualityComparer.Instance);
            foreach(var (offset,values) in sort.Source.Read(selection,budget))
            {
                budget.Visit();
                if(!reductions.TryGetValue(values,out var best))
                {
                    budget.Visit(values.Length);
                    best=values[0];
                    foreach(var value in values)
                    {
                        int c=ViewKeyComparer.Compare(value,best);
                        if(sort.Reduction==RelatedReduction.Min?c<0:c>0) best=value;
                    }
                    reductions.Add(values,best);
                }
                map.Add(offset,best);
            }
            keys[i]=map;
        }
        long[] offsets=selection.Offsets().ToArray();
        Array.Sort(offsets,(a,b)=>
        {
            for(int i=0;i<keys.Length;i++)
            {
                bool hasA=keys[i].TryGetValue(a,out var x),hasB=keys[i].TryGetValue(b,out var y);
                if(hasA!=hasB) return hasA?-1:1;
                if(!hasA) continue;
                int c=ViewKeyComparer.Compare(x!,y!);
                if(c!=0) return _sorts[i].Descending?-Math.Sign(c):Math.Sign(c);
            }
            return ViewKeyComparer.Compare(identities[a],identities[b]);
        });
        budget.Visit(0);
        return new(offsets);
    }
}
