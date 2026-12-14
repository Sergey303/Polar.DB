using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexView<T>
{
    public PreparedGroups<T,TKey> GroupBy<TKey>(Expression<Func<T,TKey>> field,
        bool descending=false,int maxRows=1_000_000,long maxWork=20_000_000,
        CancellationToken cancellation=default)
        where TKey : IComparable<TKey>, IComparable =>
        Group<TKey>(ViewKeySource.Scalar(_table,field),descending,maxRows,maxWork,cancellation);

    public PreparedGroups<T,TKey> GroupByRelated<TRight,TJoin,TKey>(Expression<Func<T,TJoin>> leftField,
        IndexSelection<TRight> right,Expression<Func<TRight,TJoin>> rightField,
        Expression<Func<TRight,TKey>> valueField,bool descending=false,
        int maxRows=1_000_000,long maxWork=20_000_000,CancellationToken cancellation=default)
        where TJoin : IComparable<TJoin>, IComparable
        where TKey : IComparable<TKey>, IComparable =>
        Group<TKey>(ViewKeySource.Related(_table,leftField,right,rightField,valueField),
            descending,maxRows,maxWork,cancellation);

    private PreparedGroups<T,TKey> Group<TKey>(ViewKeySource source,bool descending,int maxRows,
        long maxWork,CancellationToken cancellation) where TKey : IComparable<TKey>, IComparable
    {
        var dependencies=_dependencies.Combine(source.Dependencies);
        var budget=NewBudget(maxRows,maxWork,cancellation);
        return dependencies.Execute(() =>
        {
            var selection=_evaluate();
            var ordered=Order(selection,budget);
            var values=source.Read(selection,budget);
            var groups=new Dictionary<GroupKey<TKey>,List<long>>();
            void Add(GroupKey<TKey> key,long offset)
            {
                budget.Visit();
                if(!groups.TryGetValue(key,out var list)) groups.Add(key,list=new());
                list.Add(offset);
            }
            foreach(long offset in ordered.Offsets())
            {
                if(!values.TryGetValue(offset,out var keys))
                    Add(GroupKey<TKey>.Missing,offset);
                else foreach(var key in keys)
                    Add(GroupKey<TKey>.Present((TKey)key),offset);
            }
            var sorted=groups.Keys.ToArray();
            Array.Sort(sorted,(a,b)=>
            {
                if(a.HasValue!=b.HasValue) return a.HasValue?-1:1;
                if(!a.HasValue) return 0;
                int c=ViewKeyComparer.Compare(a.Value!,b.Value!);
                return descending?-Math.Sign(c):Math.Sign(c);
            });
            budget.Visit(0);
            return new PreparedGroups<T,TKey>(_table,dependencies,dependencies.Capture(),
                selection.Count,sorted.Select(key=>(key,groups[key].ToArray())).ToArray());
        });
    }
}
