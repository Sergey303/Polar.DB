using System.Runtime.InteropServices;

namespace Polar.DB.Typed.Runtime;

/// <summary>Read a run into a caller-owned buffer reused across merge passes.</summary>
internal sealed class FixedRunReader<T> : IDisposable where T : unmanaged
{
    private readonly FileStream _stream;
    private readonly T[] _buffer;
    private long _remaining;
    private int _index, _loaded;

    internal FixedRunReader(string path, T[] buffer)
    {
        _buffer = buffer;
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.SequentialScan);
        try
        {
            long bytes = _stream.Length;
            if (bytes % FixedSortedRun<T>.RowBytes != 0)
                throw new InvalidDataException("Incomplete fixed sort record.");
            _remaining = bytes / FixedSortedRun<T>.RowBytes;
        }
        catch { _stream.Dispose(); throw; }
    }

    internal bool TryRead(out T row)
    {
        if (_index == _loaded)
        {
            if (_remaining == 0) { row = default; return false; }
            _loaded = (int)Math.Min(_remaining, _buffer.Length);
            _stream.ReadExactly(MemoryMarshal.AsBytes(_buffer.AsSpan(0, _loaded)));
            _remaining -= _loaded;
            _index = 0;
        }
        row = _buffer[_index++];
        return true;
    }

    public void Dispose() => _stream.Dispose();
}
