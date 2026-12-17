using System.Collections;
using System.Runtime.InteropServices;

namespace Polar.DB.Typed.Runtime;

/// <summary>Single-use-at-a-time sequential reader over a temporary fixed-width sorted run.</summary>
internal sealed class FixedSortedRun<T>(FileStream stream, int count) : IEnumerable<T>, IDisposable
    where T : unmanaged
{
    internal static int RowBytes => System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
    internal int Count => count;

    private static void ReadBlock(Stream source, T[] buffer, int rows) =>
        source.ReadExactly(MemoryMarshal.AsBytes(buffer.AsSpan(0, rows)));

    public IEnumerator<T> GetEnumerator()
    {
        stream.Position = 0;
        var buffer = new T[1024];
        for (int start = 0; start < count;)
        {
            int rows = Math.Min(buffer.Length, count - start);
            ReadBlock(stream, buffer, rows);
            for (int i = 0; i < rows; i++) yield return buffer[i];
            start += rows;
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() => stream.Dispose();
}

// Two longs avoid padding/boxing and keep scratch records exactly 16 bytes.
internal readonly record struct OffsetRank(long Offset, long Rank);
