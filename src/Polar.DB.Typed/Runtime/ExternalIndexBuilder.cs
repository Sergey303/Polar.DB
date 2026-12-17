using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Bounded posting batches and multi-pass merge. Only this build's scratch files are removed.</summary>
internal sealed class ExternalIndexBuilder(string prefix, Type[] types, Comparison<IndexEntry> compare,
    CancellationToken cancellation = default)
{
    internal const int RunRows = 4096;
    internal const int FanIn = 16;
    private readonly List<IndexEntry> _buffer = new(RunRows);
    private readonly List<string> _runs = new();
    private readonly string _scratch = prefix + ".sort-" + Guid.NewGuid().ToString("N");
    private int _next;
    private int _count;
    internal int InitialRuns { get; private set; }
    internal int MergePasses { get; private set; }
    internal int PeakBufferedRows { get; private set; }

    internal DiskIndexEntries Build(Action<Action<IndexEntry>> scan)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_scratch);
        DiskIndexEntries? result = null;
        try
        {
            scan(Add);
            cancellation.ThrowIfCancellationRequested();
            FlushRun();
            InitialRuns = _runs.Count;
            while (_runs.Count > FanIn)
            {
                var next = new List<string>();
                foreach (var batch in _runs.Chunk(FanIn))
                {
                    string path = NextPath();
                    using (var stream = Create(path))
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8, false))
                        Merge(batch, entry => Write(writer, entry));
                    next.Add(path);
                    foreach (string old in batch) File.Delete(old);
                }
                _runs.Clear();
                _runs.AddRange(next);
                MergePasses++;
            }
            result = Finish();
            return result;
        }
        finally
        {
            _buffer.Clear();
            try { Directory.Delete(_scratch, true); }
            catch { result?.Dispose(); throw; }
        }
    }

    private void Add(IndexEntry entry)
    {
        cancellation.ThrowIfCancellationRequested();
        _count = checked(_count + 1);
        _buffer.Add(entry);
        PeakBufferedRows = Math.Max(PeakBufferedRows, _buffer.Count);
        if (_buffer.Count == RunRows) FlushRun();
    }

    private string NextPath() => Path.Combine(_scratch, (_next++).ToString("D8"));
    private static FileStream Create(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);

    private void FlushRun()
    {
        if (_buffer.Count == 0) return;
        _buffer.Sort(compare);
        string path = NextPath();
        using (var stream = Create(path))
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, false))
            foreach (var entry in _buffer) Write(writer, entry);
        _runs.Add(path);
        _buffer.Clear();
    }

    private static void Write(BinaryWriter writer, IndexEntry entry)
    {
        writer.Write(entry.Offset);
        foreach (var key in entry.Key) QueryCheckpointCodec.WriteKey(writer, key);
    }

    private void Merge(IReadOnlyList<string> paths, Action<IndexEntry> emit)
    {
        var readers = new List<BinaryReader>(paths.Count);
        var queue = new PriorityQueue<int, IndexEntry>(Comparer<IndexEntry>.Create(compare));
        void Advance(int i)
        {
            var reader = readers[i];
            if (reader.BaseStream.Position < reader.BaseStream.Length)
                queue.Enqueue(i, DiskIndexEntries.ReadEntry(reader, types));
        }
        try
        {
            foreach (string path in paths)
            {
                readers.Add(new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 64 * 1024, FileOptions.SequentialScan)));
                Advance(readers.Count - 1);
            }
            while (queue.TryDequeue(out int i, out var entry))
            {
                cancellation.ThrowIfCancellationRequested();
                emit(entry);
                Advance(i);
            }
        }
        finally { foreach (var reader in readers) reader.Dispose(); }
    }

    private DiskIndexEntries Finish()
    {
        string path = _scratch + ".postings";
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.DeleteOnClose);
        try
        {
            var directory = new List<long>();
            var fences = new List<IndexEntry>();
            int count = 0;
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                Merge(_runs, entry =>
                {
                    if (count % DiskIndexEntries.BlockSize == 0)
                    {
                        directory.Add(stream.Position);
                        fences.Add(entry);
                    }
                    Write(writer, entry);
                    count++;
                });
                writer.Flush();
            }
            if (count != _count) throw new InvalidDataException("External sort posting count changed.");
            if (_runs.Count != 0) MergePasses++;
            return new DiskIndexEntries(stream, types, count, directory.ToArray(), fences.ToArray());
        }
        catch { stream.Dispose(); throw; }
    }
}
