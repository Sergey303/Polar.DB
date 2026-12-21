using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Sorted distinct (join,value) pairs; disk directory maps join keys to value ranges.</summary>
internal sealed class DiskRelatedLookup : IDisposable
{
    private const int DirectoryBytes = 4 * sizeof(long);
    private readonly BinaryReader _directory, _data;
    private readonly Type _joinType, _valueType;
    private long _groups, _end;
    private IComparable? _cachedKey;
    private (long First, long Last, long End)? _cachedRange;

    private static BinaryReader Open(string path) => new(new FileStream(path, FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.DeleteOnClose));

    private DiskRelatedLookup(string prefix, Type joinType, Type valueType)
    {
        _joinType = joinType; _valueType = valueType;
        prefix += "." + Guid.NewGuid().ToString("N");
        _directory = Open(prefix + ".related-directory");
        try { _data = Open(prefix + ".related-data"); }
        catch { _directory.Dispose(); throw; }
    }

    internal static DiskRelatedLookup Build<TJoin,TKey>(string prefix, IEnumerable<(TJoin Join,TKey Value)> pairs,
        ViewBudget budget, CancellationToken cancellation)
        where TJoin : IComparable<TJoin>, IComparable where TKey : IComparable<TKey>, IComparable
    {
        Type joinType = typeof(TJoin), valueType = typeof(TKey);
        if (!QueryCheckpointCodec.SupportsKeyType(joinType) || !QueryCheckpointCodec.SupportsKeyType(valueType))
            throw new NotSupportedException("Disk related projections require checkpoint-compatible keys.");
        var result = new DiskRelatedLookup(prefix, joinType, valueType);
        try
        {
            int Compare(IndexEntry a, IndexEntry b)
            {
                int c = ViewKeyComparer.Compare(a.Key[0], b.Key[0]);
                return c != 0 ? c : ViewKeyComparer.Compare(a.Key[1], b.Key[1]);
            }
            var sorter = new ExternalIndexBuilder(prefix, new[] { joinType, valueType }, Compare, cancellation);
            using var directory = new BinaryWriter(result._directory.BaseStream, Encoding.UTF8, true);
            using var data = new BinaryWriter(result._data.BaseStream, Encoding.UTF8, true);
            IComparable? key = null, previous = null;
            long pos = 0, keyPos = 0, first = 0, last = 0;
            void Write(IComparable value)
            {
                QueryCheckpointCodec.WriteKey(data, value);
                pos = checked(pos + QueryCheckpointCodec.EncodedKeyBytes(value));
            }
            void Finish()
            {
                directory.Write(keyPos); directory.Write(first); directory.Write(last); directory.Write(pos);
                result._groups++;
            }
            sorter.BuildTo(emit =>
            {
                foreach (var (join,value) in pairs)
                {
                    budget.Visit();
                    if (join is not null && value is not null) emit(new(new IComparable[] { join, value }, 0));
                }
            }, entry =>
            {
                if (key == null || ViewKeyComparer.Compare(key, entry.Key[0]) != 0)
                {
                    if (key != null) Finish();
                    key = entry.Key[0]; keyPos = pos; Write(key); first = pos; previous = null;
                }
                if (previous != null && ViewKeyComparer.Compare(previous, entry.Key[1]) == 0) return;
                previous = entry.Key[1]; last = pos; Write(previous);
            });
            if (key != null) Finish();
            directory.Flush(); data.Flush();
            if (result._data.BaseStream.Position != pos) throw new InvalidDataException("Related value length changed.");
            result._end = pos;
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private (long First,long Last,long End)? Find(IComparable? key)
    {
        if (key == null) return null;
        if (_cachedKey != null && ViewKeyComparer.Compare(_cachedKey, key) == 0) return _cachedRange;
        long lo = 0, hi = _groups;
        (long First,long Last,long End)? range = null;
        while (lo < hi)
        {
            long mid = lo + (hi - lo) / 2;
            _directory.BaseStream.Position = mid * DirectoryBytes;
            long keyPos = _directory.ReadInt64();
            _data.BaseStream.Position = keyPos;
            int c = ViewKeyComparer.Compare(QueryCheckpointCodec.ReadKey(_data, _joinType, _end), key);
            if (c < 0) lo = mid + 1;
            else if (c > 0) hi = mid;
            else { range = (_directory.ReadInt64(), _directory.ReadInt64(), _directory.ReadInt64()); break; }
        }
        _cachedKey = key; _cachedRange = range;
        return range;
    }

    internal IComparable? Reduce(IComparable? key, bool maximum)
    {
        if (Find(key) is not { } range) return null;
        _data.BaseStream.Position = maximum ? range.Last : range.First;
        return QueryCheckpointCodec.ReadKey(_data, _valueType, range.End);
    }

    internal IEnumerable<IComparable?> Values(IComparable? key)
    {
        if (Find(key) is not { } range) { yield return null; yield break; }
        long pos = range.First;
        while (pos < range.End)
        {
            _data.BaseStream.Position = pos;
            var value = QueryCheckpointCodec.ReadKey(_data, _valueType, range.End);
            pos = _data.BaseStream.Position;
            yield return value;
        }
    }

    public void Dispose() { _data.Dispose(); _directory.Dispose(); }
}
