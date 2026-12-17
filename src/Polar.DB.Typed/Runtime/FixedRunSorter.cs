using System.Runtime.InteropServices;

namespace Polar.DB.Typed.Runtime;

/// <summary>Fixed-width scratch sorting with bounded run metadata and merge fan-in.</summary>
internal sealed class FixedRunSorter<T>(string prefix, Comparison<T> compare, CancellationToken cancellation)
    where T : unmanaged
{
    internal const int RunRows = 4096;
    internal const int FanIn = 16;
    private readonly T[] _buffer = new T[RunRows];
    private readonly T[]?[] _readBuffers = new T[FanIn][];
    private readonly string _scratch = prefix + ".fixed-" + Guid.NewGuid().ToString("N");
    private int _buffered, _runs, _count;
    internal int InitialRuns { get; private set; }
    internal int MergePasses { get; private set; }
    internal int PeakBufferedRows { get; private set; }
    internal int PeakMergeReaders { get; private set; }

    internal FixedSortedRun<T> Build(Action<Action<T>> scan)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_scratch);
        FixedSortedRun<T>? result = null;
        try
        {
            scan(Add);
            cancellation.ThrowIfCancellationRequested();
            Flush();
            InitialRuns = _runs;
            int pass = 0, runs = _runs;
            while (runs > FanIn)
            {
                int next = 0;
                for (int start = 0; start < runs; start += FanIn)
                {
                    int count = Math.Min(FanIn, runs - start);
                    using (var output = Create(RunPath(pass + 1, next++)))
                        Merge(pass, start, count, output);
                    for (int i = 0; i < count; i++) File.Delete(RunPath(pass, start + i));
                }
                runs = next;
                pass++;
                MergePasses++;
            }
            var stream = Create(_scratch + ".result", deleteOnClose: true);
            try
            {
                Merge(pass, 0, runs, stream);
                stream.Flush();
                if (stream.Length != (long)_count * FixedSortedRun<T>.RowBytes)
                    throw new InvalidDataException("Fixed sort row count changed.");
                if (runs > 0) MergePasses++;
                result = new FixedSortedRun<T>(stream, _count);
                return result;
            }
            catch { stream.Dispose(); throw; }
        }
        finally
        {
            // Stream directory entries even on failure; never collect all run paths.
            try
            {
                foreach (string file in Directory.EnumerateFiles(_scratch)) File.Delete(file);
                Directory.Delete(_scratch);
            }
            catch { result?.Dispose(); throw; }
        }
    }

    private string RunPath(int pass, int run) => Path.Combine(_scratch, $"{pass:D2}-{run:D8}");
    private static FileStream Create(string path, bool deleteOnClose = false) =>
        new(path, FileMode.CreateNew, deleteOnClose ? FileAccess.ReadWrite : FileAccess.Write,
            deleteOnClose ? FileShare.Read | FileShare.Delete : FileShare.None, 1,
            FileOptions.SequentialScan | (deleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None));

    private void Add(T row)
    {
        cancellation.ThrowIfCancellationRequested();
        _count = checked(_count + 1);
        _buffer[_buffered++] = row;
        PeakBufferedRows = Math.Max(PeakBufferedRows, _buffered);
        if (_buffered == RunRows) Flush();
    }

    private void Flush()
    {
        if (_buffered == 0) return;
        Array.Sort(_buffer, 0, _buffered, Comparer<T>.Create(compare));
        cancellation.ThrowIfCancellationRequested();
        using var stream = Create(RunPath(0, _runs++));
        stream.Write(MemoryMarshal.AsBytes(_buffer.AsSpan(0, _buffered)));
        _buffered = 0;
    }

    private void Merge(int pass, int start, int count, FileStream output)
    {
        cancellation.ThrowIfCancellationRequested();
        PeakMergeReaders = Math.Max(PeakMergeReaders, count);
        var readers = new FixedRunReader<T>?[count];
        var queue = new PriorityQueue<int, T>(count, Comparer<T>.Create(compare));
        void Advance(int index)
        {
            if (readers[index]!.TryRead(out T row)) queue.Enqueue(index, row);
        }
        try
        {
            for (int i = 0; i < count; i++)
            {
                readers[i] = new FixedRunReader<T>(RunPath(pass, start + i),
                    _readBuffers[i] ??= new T[RunRows]);
                Advance(i);
            }
            int buffered = 0;
            while (queue.TryDequeue(out int index, out T row))
            {
                cancellation.ThrowIfCancellationRequested();
                _buffer[buffered++] = row;
                if (buffered == RunRows)
                {
                    output.Write(MemoryMarshal.AsBytes(_buffer.AsSpan()));
                    buffered = 0;
                }
                Advance(index);
            }
            if (buffered != 0) output.Write(MemoryMarshal.AsBytes(_buffer.AsSpan(0, buffered)));
        }
        finally { foreach (var reader in readers) reader?.Dispose(); }
    }
}
