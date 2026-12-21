using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

/// <summary>Revision-bound disk-backed group catalog and membership pages.</summary>
public sealed class DiskPreparedGroups<T,TKey> : IDisposable where TKey : IComparable<TKey>, IComparable
{
    private readonly DbSet<T> _table;
    private readonly QueryDependencies _dependencies;
    private readonly long[] _revisions;
    private readonly DiskGroupStore<TKey> _store;
    private readonly long _distinct;
    private readonly object _lifetime = new();
    private bool _disposed;

    internal DiskPreparedGroups(DbSet<T> table, QueryDependencies dependencies, long[] revisions, DiskGroupStore<TKey> store, long distinct)
    { _table = table; _dependencies = dependencies; _revisions = revisions; _store = store; _distinct = distinct; }

    private TResult Read<TResult>(Func<TResult> read) => _dependencies.Execute(() =>
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _dependencies.Validate(_revisions);
            return read();
        }
    });

    public long DistinctCount => Read(() => _distinct);
    public long OccurrenceCount => Read(() => (long)_store.Count);
    public long GroupCount => Read(() => (long)_store.GroupCount);
    public long ScratchBytes => Read(() => _store.Bytes);

    public IReadOnlyList<IndexGroup<TKey>> Groups(long offset, int limit) => Read(() =>
    {
        ValidatePage(offset, limit);
        int count = (int)Math.Min(limit, Math.Max(0, _store.GroupCount - offset));
        var result = new IndexGroup<TKey>[count];
        for (int i = 0; i < count; i++)
        {
            var group = _store.DirectoryAt((int)offset + i);
            result[i] = new(_store.KeyAt(group.KeyPosition), group.Count);
        }
        return result;
    });

    public IReadOnlyList<T> Page(GroupKey<TKey> key, long offset, int limit) => Read(() =>
    {
        ValidatePage(offset, limit);
        if (limit == 0) return Array.Empty<T>();
        int index = _store.Find(key);
        if (index < 0) return Array.Empty<T>();
        var group = _store.DirectoryAt(index);
        if (offset >= group.Count) return Array.Empty<T>();
        return ReadRows(group.Start + offset, (int)Math.Min(limit, group.Count - offset));
    });

    public GroupedIndexPage<T,TKey> Page(long offset, int limit) => Read(() =>
    {
        ValidatePage(offset, limit);
        int count = (int)Math.Min(limit, Math.Max(0, _store.Count - offset));
        var result = new GroupOccurrence<T,TKey>[count];
        if (count != 0)
        {
            int index = _store.FindOccurrence(offset), written = 0;
            var rows = ReadRows(offset, count);
            while (written < count)
            {
                var group = _store.DirectoryAt(index++);
                var key = _store.KeyAt(group.KeyPosition);
                int take = (int)Math.Min(count - written, group.Start + group.Count - offset - written);
                for (int i = 0; i < take; i++, written++) result[written] = new(key, rows[written]);
            }
        }
        return new GroupedIndexPage<T,TKey>(_distinct, _store.Count, offset, result);
    });

    private IReadOnlyList<T> ReadRows(long start, int count) =>
        _table.ReadQueryPage(new OffsetSelection(_store.ReadOffsets(start, count)), 0, count);

    private static void ValidatePage(long offset, int limit)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
            _store.Dispose();
        }
    }
}
