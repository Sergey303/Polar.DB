using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Temporary catalog: fixed-width ordinal directory, variable keys and fixed offsets.</summary>
internal sealed class DiskGroupStore<TKey> : IDisposable where TKey : IComparable<TKey>, IComparable
{
    private const int DirectoryBytes = 3 * sizeof(long);
    private readonly BinaryReader _directory, _keys, _offsets;
    private long _keyEnd;
    private long _start;
    private GroupKey<TKey> _current;
    private readonly bool _descending;
    internal int GroupCount { get; private set; }
    internal int Count { get; private set; }
    internal long Bytes => _directory.BaseStream.Length + _keys.BaseStream.Length + _offsets.BaseStream.Length;

    private static BinaryReader Open(string path) => new(new FileStream(path, FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.DeleteOnClose));

    internal DiskGroupStore(string prefix, bool descending)
    {
        _descending = descending;
        prefix += "." + Guid.NewGuid().ToString("N");
        _directory = Open(prefix + ".groups");
        try
        {
            _keys = Open(prefix + ".keys");
            try { _offsets = Open(prefix + ".members"); }
            catch { _keys.Dispose(); throw; }
        }
        catch { _directory.Dispose(); throw; }
    }

    internal static int Compare(GroupKey<TKey> a, GroupKey<TKey> b, bool descending)
    {
        if (a.HasValue != b.HasValue) return a.HasValue ? -1 : 1;
        if (!a.HasValue) return 0;
        int c = Math.Sign(ViewKeyComparer.Compare(a.Value!, b.Value!));
        return descending ? -c : c;
    }

    internal void Build(Action<Action<IndexEntry>> sorted, CancellationToken cancellation)
    {
        using var directory = new BinaryWriter(_directory.BaseStream, Encoding.UTF8, true);
        using var keys = new BinaryWriter(_keys.BaseStream, Encoding.UTF8, true);
        using var offsets = new BinaryWriter(_offsets.BaseStream, Encoding.UTF8, true);
        long keyPosition = 0;
        void FinishGroup()
        {
            directory.Write(_start);
            directory.Write((long)Count - _start);
            directory.Write(keyPosition);
            keys.Write(_current.HasValue);
            keyPosition++;
            if (_current.HasValue)
            {
                QueryCheckpointCodec.WriteKey(keys, _current.Value!);
                keyPosition = checked(keyPosition + QueryCheckpointCodec.EncodedKeyBytes(_current.Value!));
            }
            GroupCount = checked(GroupCount + 1);
        }
        sorted(entry =>
        {
            cancellation.ThrowIfCancellationRequested();
            var key = (bool)entry.Key[0] ? GroupKey<TKey>.Missing : GroupKey<TKey>.Present((TKey)entry.Key[1]);
            if (Count == 0) _current = key;
            else if (Compare(key, _current, _descending) != 0)
            {
                FinishGroup();
                _start = Count;
                _current = key;
            }
            offsets.Write(entry.Offset);
            Count = checked(Count + 1);
        });
        if (Count != 0) FinishGroup();
        cancellation.ThrowIfCancellationRequested();
        directory.Flush(); keys.Flush(); offsets.Flush();
        if (keys.BaseStream.Position != keyPosition) throw new InvalidDataException("Group key length changed.");
        _keyEnd = keyPosition;
    }

    internal (long Start, long Count, long KeyPosition) DirectoryAt(int index)
    {
        _directory.BaseStream.Position = (long)index * DirectoryBytes;
        return (_directory.ReadInt64(), _directory.ReadInt64(), _directory.ReadInt64());
    }

    internal GroupKey<TKey> KeyAt(long position)
    {
        _keys.BaseStream.Position = position;
        return _keys.ReadBoolean() ? GroupKey<TKey>.Present((TKey)QueryCheckpointCodec.ReadKey(_keys, typeof(TKey), _keyEnd))
            : GroupKey<TKey>.Missing;
    }

    internal int Find(GroupKey<TKey> key)
    {
        int lo = 0, hi = GroupCount;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            int c = Compare(KeyAt(DirectoryAt(mid).KeyPosition), key, _descending);
            if (c < 0) lo = mid + 1; else hi = mid;
        }
        return lo < GroupCount && Compare(KeyAt(DirectoryAt(lo).KeyPosition), key, _descending) == 0 ? lo : -1;
    }

    internal int FindOccurrence(long offset)
    {
        int lo = 0, hi = GroupCount;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            var row = DirectoryAt(mid);
            if (row.Start + row.Count <= offset) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    internal long[] ReadOffsets(long start, int count)
    {
        _offsets.BaseStream.Position = start * sizeof(long);
        var rows = new long[count];
        for (int i = 0; i < count; i++) rows[i] = _offsets.ReadInt64();
        return rows;
    }

    public void Dispose()
    {
        _offsets.Dispose(); _keys.Dispose(); _directory.Dispose();
    }
}
