using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

/// <summary>A missing key is separate from every concrete value, including default(TKey).</summary>
public readonly struct GroupKey<TKey> : IEquatable<GroupKey<TKey>>
{
    public bool HasValue { get; }
    public TKey? Value { get; }
    private GroupKey(TKey value) { HasValue=true; Value=value; }
    public static GroupKey<TKey> Missing => default;
    public static GroupKey<TKey> Present(TKey value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(value);
    }
    public bool Equals(GroupKey<TKey> other) => HasValue==other.HasValue &&
        (!HasValue || EqualityComparer<TKey>.Default.Equals(Value!,other.Value!));
    public override bool Equals(object? obj) => obj is GroupKey<TKey> key && Equals(key);
    public override int GetHashCode() => HasValue?HashCode.Combine(true,Value):0;
}

public sealed record IndexGroup<TKey>(GroupKey<TKey> Key,long Count);
public sealed record GroupOccurrence<T,TKey>(GroupKey<TKey> Key,T Item);
public sealed record GroupedIndexPage<T,TKey>(long DistinctCount,long OccurrenceCount,long Offset,
    IReadOnlyList<GroupOccurrence<T,TKey>> Items);

/// <summary>Prepared ranks and exact counts; every access validates all table revisions.</summary>
public sealed class PreparedGroups<T,TKey>
{
    private readonly DbSet<T> _table;
    private readonly QueryDependencies _dependencies;
    private readonly long[] _revisions;
    private readonly long _distinct;
    private readonly (GroupKey<TKey> Key,long[] Offsets)[] _groups;
    private readonly long[] _starts;
    private readonly Dictionary<GroupKey<TKey>,int> _lookup;
    private readonly IReadOnlyList<IndexGroup<TKey>> _catalog;

    internal PreparedGroups(DbSet<T> table,QueryDependencies dependencies,long[] revisions,
        long distinct,(GroupKey<TKey>,long[])[] groups)
    {
        _table=table; _dependencies=dependencies; _revisions=revisions; _distinct=distinct;
        _groups=groups;
        _starts=new long[groups.Length+1];
        _lookup=new();
        var catalog=new IndexGroup<TKey>[groups.Length];
        for(int i=0;i<groups.Length;i++)
        {
            _starts[i+1]=checked(_starts[i]+_groups[i].Offsets.LongLength);
            _lookup.Add(_groups[i].Key,i);
            catalog[i]=new(_groups[i].Key,_groups[i].Offsets.LongLength);
        }
        _catalog=Array.AsReadOnly(catalog);
    }

    private TResult Read<TResult>(Func<TResult> read) => _dependencies.Execute(()=>
    { _dependencies.Validate(_revisions); return read(); });

    public long DistinctCount => Read(()=>_distinct);
    public long OccurrenceCount => Read(()=>_starts[^1]);
    public IReadOnlyList<IndexGroup<TKey>> Groups() => Read(()=>_catalog);

    public IReadOnlyList<T> Page(GroupKey<TKey> group,long offset,int limit) => Read(()=>
    {
        ValidatePage(offset,limit);
        return _lookup.TryGetValue(group,out int index)
            ? _table.ReadQueryPage(new OffsetSelection(_groups[index].Offsets),offset,limit)
            : Array.Empty<T>();
    });

    public GroupedIndexPage<T,TKey> Page(long offset,int limit) => Read<GroupedIndexPage<T,TKey>>(()=>
    {
        ValidatePage(offset,limit);
        long total=_starts[^1];
        if(offset>=total || limit==0) return new(_distinct,total,offset,Array.Empty<GroupOccurrence<T,TKey>>());
        int count=(int)Math.Min(limit,total-offset);
        var result=new GroupOccurrence<T,TKey>[count];
        int index=Array.BinarySearch(_starts,offset);
        if(index<0) index=~index-1;
        int written=0;
        long rank=offset;
        while(written<count)
        {
            var group=_groups[index];
            long local=rank-_starts[index];
            int take=(int)Math.Min(count-written,group.Offsets.LongLength-local);
            var rows=_table.ReadQueryPage(new OffsetSelection(group.Offsets),local,take);
            foreach(var row in rows) result[written++]=new(group.Key,row);
            rank+=take; index++;
        }
        return new(_distinct,total,offset,result);
    });

    private static void ValidatePage(long offset,int limit)
    {
        if(offset<0) throw new ArgumentOutOfRangeException(nameof(offset));
        if(limit<0) throw new ArgumentOutOfRangeException(nameof(limit));
    }
}
