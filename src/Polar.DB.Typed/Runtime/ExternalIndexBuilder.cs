using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Bounded posting batches and multi-pass merge. Only this build's scratch files are removed.</summary>
internal sealed class ExternalIndexBuilder(string prefix, Type[] types, Comparison<IndexEntry> compare,
    CancellationToken cancellation = default)
{
    internal const int RunRows = 4096;
    internal const int FanIn = 16;
    private readonly List<IndexEntry> _buffer = new(RunRows);
    private readonly string _scratch = prefix + ".sort-" + Guid.NewGuid().ToString("N");
    private int _runs;
    private int _count;
    internal int InitialRuns { get; private set; }
    internal int MergePasses { get; private set; }
    internal int PeakBufferedRows { get; private set; }

    internal DiskIndexEntries Build(Action<Action<IndexEntry>> scan) => BuildCore(scan, null)!;
    internal void BuildTo(Action<Action<IndexEntry>> scan, Action<IndexEntry> emit) => BuildCore(scan, emit);

    private DiskIndexEntries? BuildCore(Action<Action<IndexEntry>> scan, Action<IndexEntry>? emit)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_scratch);
        DiskIndexEntries? result = null;
        try
        {
            scan(Add);
            cancellation.ThrowIfCancellationRequested();
            FlushRun();
            InitialRuns = _runs;
            int pass = 0, runs = _runs;
            while (runs > FanIn)
            {
                int next = 0;
                for (int start = 0; start < runs; start += FanIn)
                {
                    int count = Math.Min(FanIn, runs - start);
                    using (var stream = Create(RunPath(pass + 1, next++)))
                    using (var writer = new BinaryWriter(stream, Encoding.UTF8, false))
                        Merge(pass, start, count, entry => Write(writer, entry));
                    for (int i = 0; i < count; i++) File.Delete(RunPath(pass, start + i));
                }
                runs = next;
                pass++;
                MergePasses++;
            }
            if (emit == null) result = Finish(pass, runs);
            else
            {
                int count = 0;
                Merge(pass, 0, runs, entry => { emit(entry); count++; });
                if (count != _count) throw new InvalidDataException("External sort posting count changed.");
                if (runs != 0) MergePasses++;
            }
            return result;
        }
        finally
        {
            _buffer.Clear();
            try
            {
                foreach (string file in Directory.EnumerateFiles(_scratch)) File.Delete(file);
                Directory.Delete(_scratch);
            }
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

    private string RunPath(int pass, int run) => Path.Combine(_scratch, $"{pass:D2}-{run:D8}");
    private static FileStream Create(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);

    private void FlushRun()
    {
        if (_buffer.Count == 0) return;
        _buffer.Sort(compare);
        string path = RunPath(0, _runs++);
        using (var stream = Create(path))
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, false))
            foreach (var entry in _buffer) Write(writer, entry);
        _buffer.Clear();
    }

    private static void Write(BinaryWriter writer, IndexEntry entry)
    {
        writer.Write(entry.Offset);
        foreach (var key in entry.Key) QueryCheckpointCodec.WriteKey(writer, key);
    }

    private void Merge(int pass, int start, int count, Action<IndexEntry> emit)
    {
        var readers = new BinaryReader?[count];
        var ends = new long[count];
        var queue = new PriorityQueue<int, IndexEntry>(Comparer<IndexEntry>.Create(compare));
        void Advance(int i)
        {
            var reader = readers[i]!;
            // Runs are immutable and exclusively owned by this build.
            if (reader.BaseStream.Position < ends[i])
                queue.Enqueue(i, DiskIndexEntries.ReadEntry(reader, types, ends[i]));
        }
        try
        {
            for (int i = 0; i < count; i++)
            {
                var stream = new FileStream(RunPath(pass, start + i), FileMode.Open, FileAccess.Read,
                    FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
                readers[i] = new BinaryReader(stream);
                ends[i] = stream.Length;
                Advance(i);
            }
            while (queue.TryDequeue(out int i, out var entry))
            {
                cancellation.ThrowIfCancellationRequested();
                emit(entry);
                Advance(i);
            }
        }
        finally { foreach (var reader in readers) reader?.Dispose(); }
    }

    private DiskIndexEntries Finish(int pass, int runs)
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
                Merge(pass, 0, runs, entry =>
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
            if (runs != 0) MergePasses++;
            return new DiskIndexEntries(stream, types, count, directory.ToArray(), fences.ToArray());
        }
        catch { stream.Dispose(); throw; }
    }
}
