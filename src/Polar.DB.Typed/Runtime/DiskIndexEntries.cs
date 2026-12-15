using System.Collections;
using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Immutable checkpoint postings, accessed through a sparse directory and bounded LRU.
/// All calls are serialized by the owning DbSet gate. The open handle pins the file version.</summary>
internal sealed class DiskIndexEntries : IReadOnlyList<IndexEntry>, IDisposable
{
    internal const int BlockSize = 128;
    internal const int CacheBlocks = 4;
    private readonly BinaryReader _reader;
    private readonly long[] _directory;
    private readonly Type[] _types;
    private readonly Dictionary<int, (IndexEntry[] Entries, long Stamp)> _blocks = new();
    private long _clock;
    internal long BlockReads { get; private set; }
    internal long DecodedRows { get; private set; }
    internal int ResidentRows => _blocks.Values.Sum(b => b.Entries.Length);
    internal int DirectoryEntries => _directory.Length;
    public int Count { get; }

    internal DiskIndexEntries(FileStream file, Type[] types, int count, long[] directory)
    {
        _reader = new BinaryReader(file, Encoding.UTF8, false);
        _types = types;
        Count = count;
        _directory = directory;
    }

    public IndexEntry this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            int block = index / BlockSize;
            if (!_blocks.TryGetValue(block, out var cached))
            {
                if (_blocks.Count == CacheBlocks)
                    _blocks.Remove(_blocks.MinBy(b => b.Value.Stamp).Key);
                _reader.BaseStream.Position = _directory[block];
                var entries = new IndexEntry[Math.Min(BlockSize, Count - block * BlockSize)];
                for (int i = 0; i < entries.Length; i++) entries[i] = ReadEntry(_reader, _types);
                cached = (entries, 0);
                BlockReads++;
                DecodedRows += entries.Length;
            }
            _blocks[block] = (cached.Entries, ++_clock);
            return cached.Entries[index % BlockSize];
        }
    }

    internal static IndexEntry ReadEntry(BinaryReader reader, Type[] types)
    {
        long offset = reader.ReadInt64();
        var keys = new IComparable[types.Length];
        for (int i = 0; i < keys.Length; i++) keys[i] = QueryCheckpointCodec.ReadKey(reader, types[i]);
        return new(keys, offset);
    }

    public IEnumerator<IndexEntry> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        _blocks.Clear();
        _reader.Dispose();
    }
}
