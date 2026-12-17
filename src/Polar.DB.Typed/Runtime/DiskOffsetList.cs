using System.Collections;
using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Fixed-width temporary offsets; one bounded read block, owned by a query or prepared selection.</summary>
internal sealed class DiskOffsetList : IReadOnlyList<long>, IDisposable
{
    private const int BlockRows = 512;
    private readonly BinaryReader _reader;
    private readonly long[] _block = new long[BlockRows];
    private int _blockStart = -1;
    public int Count { get; }
    internal bool Sorted { get; }
    internal long Bytes => (long)Count * sizeof(long);

    private DiskOffsetList(FileStream stream, int count, bool sorted)
    {
        _reader = new BinaryReader(stream, Encoding.UTF8, false);
        Count = count;
        Sorted = sorted;
    }

    internal static DiskOffsetList Create(string prefix, IEnumerable<long> offsets, bool sorted,
        CancellationToken cancellation) =>
        Create(prefix, emit => { foreach (long offset in offsets) emit(offset); }, sorted, cancellation);

    internal static DiskOffsetList Create(string prefix, Action<Action<long>> scan, bool sorted,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var stream = new FileStream(prefix + "." + Guid.NewGuid().ToString("N") + ".offsets",
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.DeleteOnClose);
        try
        {
            int count = 0;
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                scan(offset =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    writer.Write(offset);
                    count = checked(count + 1);
                });
                cancellation.ThrowIfCancellationRequested();
                writer.Flush();
            }
            return new(stream, count, sorted);
        }
        catch { stream.Dispose(); throw; }
    }

    public long this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            int start = index / BlockRows * BlockRows;
            if (_blockStart != start)
            {
                _reader.BaseStream.Position = (long)start * sizeof(long);
                for (int i = 0; i < Math.Min(BlockRows, Count - start); i++) _block[i] = _reader.ReadInt64();
                _blockStart = start;
            }
            return _block[index - start];
        }
    }

    public IEnumerator<long> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() => _reader.Dispose();
}
