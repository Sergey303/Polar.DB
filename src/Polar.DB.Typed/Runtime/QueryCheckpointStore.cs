using System.Text;

namespace Polar.DB.Typed.Runtime;

internal sealed record QueryCheckpoint(IReadOnlyList<IndexEntry> Entries, long Tail, long PhysicalCount, long[] RemovedRanks, bool DirectoryLoaded = false, int VerifiedRows = 0);

internal sealed class QueryCheckpointStore(string path, string dataPath, byte[] definition, Type[] keyTypes,
    bool diskBacked = false)
{
    internal ExternalIndexBuilder? ExternalBuilder(Comparison<IndexEntry> compare) =>
        diskBacked ? new(path, keyTypes, compare) : null;

    private const int Magic = 0x50445149; // PDQI
    private const int Version = 2;
    private const int HeaderBytes = 4 + 4 + 32 + 8 + 8 + 32; // v1 minimum

    internal QueryCheckpoint? Load(long count, long tail, Comparison<IndexEntry> compare, IReadOnlySet<long> stale)
    {
        if (!File.Exists(path)) return null;
        FileStream? file = null;
        bool transferred = false;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length < HeaderBytes + QueryCheckpointCodec.DigestSize) return null;
            long payloadEnd = file.Length - QueryCheckpointCodec.DigestSize;
            byte[] hash = QueryCheckpointCodec.HashRange(file, 0, payloadEnd);
            using var reader = new BinaryReader(file, Encoding.UTF8, true);
            if (!hash.AsSpan().SequenceEqual(QueryCheckpointCodec.ReadExact(reader, 32))) return null;
            file.Position = 0;
            if (reader.ReadInt32() != Magic) return null;
            int version = reader.ReadInt32();
            if ((version != 1 && version != Version) ||
                !definition.AsSpan().SequenceEqual(QueryCheckpointCodec.ReadExact(reader, 32))) return null;
            long rows = reader.ReadInt64(), checkpointTail = reader.ReadInt64();
            long physical = version == 1 ? rows : reader.ReadInt64();
            if (rows < 0 || rows > physical || physical > count || rows > int.MaxValue ||
                rows > (payloadEnd - HeaderBytes - (version == 1 ? 0 : 8)) / (8 + keyTypes.Length) ||
                checkpointTail < 8 || checkpointTail > tail ||
                (physical == 0 && checkpointTail != 8) ||
                ((physical == count) != (checkpointTail == tail))) return null;
            byte[] dataHash = QueryCheckpointCodec.ReadExact(reader, 32);
            if (!dataHash.AsSpan().SequenceEqual(QueryCheckpointCodec.HashDataPrefix(dataPath, checkpointTail)))
                return null;
            // Reuse a previously validated directory only for the exact hashed payload.
            if (diskBacked && !stale.Any(offset => offset < checkpointTail) &&
                QueryBlockDirectory.Load(path + ".blocks", hash, (int)rows, file.Position,
                    payloadEnd, checkpointTail, keyTypes, compare) is { } saved)
            {
                var cached = new DiskIndexEntries(file, keyTypes, (int)rows, saved.Positions, saved.Fences);
                transferred = true;
                return new(cached, checkpointTail, physical, [], DirectoryLoaded: true);
            }
            var entries = diskBacked ? null : new IndexEntry[(int)rows];
            var directory = diskBacked ? new List<long>() : null;
            var fences = diskBacked ? new List<IndexEntry>() : null;
            var offsets = new HashSet<long>();
            var removed = new List<long>();
            IndexEntry? previous = null;
            for (int i = 0; i < (int)rows; i++)
            {
                if (directory != null && i % DiskIndexEntries.BlockSize == 0) directory.Add(file.Position);
                var entry = DiskIndexEntries.ReadEntry(reader, keyTypes);
                if (entry.Offset < 8 || entry.Offset >= checkpointTail || !offsets.Add(entry.Offset)) return null;
                if (previous != null && compare(previous, entry) >= 0) return null;
                if (fences != null && i % DiskIndexEntries.BlockSize == 0) fences.Add(entry);
                if (stale.Contains(entry.Offset)) removed.Add(i);
                previous = entry;
                if (entries != null) entries[i] = entry;
            }
            if (file.Position != payloadEnd) return null;
            if (entries != null) return new(entries, checkpointTail, physical, removed.ToArray(), VerifiedRows: (int)rows);
            var blocks = new QueryBlockDirectory(directory!.ToArray(), fences!.ToArray());
            blocks.TrySave(path + ".blocks", hash, (int)rows);
            var backing = new DiskIndexEntries(file, keyTypes, (int)rows, blocks.Positions, blocks.Fences);
            transferred = true;
            return new(backing, checkpointTail, physical, removed.ToArray(), VerifiedRows: (int)rows);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
        finally
        {
            if (!transferred) file?.Dispose();
        }
    }

    internal IReadOnlyList<IndexEntry> Save(IEnumerable<IndexEntry> source, int count, long tail, long physicalCount)
    {
        var entries = diskBacked ? null : source.ToArray();
        var directory = diskBacked ? new List<long>() : null;
        var fences = diskBacked ? new List<IndexEntry>() : null;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] dataHash = QueryCheckpointCodec.HashDataPrefix(dataPath, tail);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var writer = new BinaryWriter(file, Encoding.UTF8, true))
            {
                writer.Write(Magic); writer.Write(Version); writer.Write(definition);
                writer.Write((long)count); writer.Write(tail); writer.Write(physicalCount); writer.Write(dataHash);
                int i = 0;
                foreach (var entry in entries ?? source)
                {
                    if (directory != null && i % DiskIndexEntries.BlockSize == 0)
                    {
                        directory.Add(file.Position);
                        fences!.Add(entry);
                    }
                    i++;
                    writer.Write(entry.Offset);
                    foreach (var key in entry.Key) QueryCheckpointCodec.WriteKey(writer, key);
                }
                if (i != count) throw new InvalidOperationException("Checkpoint count changed.");
                writer.Flush();
                byte[] digest = QueryCheckpointCodec.HashRange(file, 0, file.Length);
                writer.Write(digest); writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            if (entries != null) return entries;
            var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            try { return new DiskIndexEntries(handle, keyTypes, count, directory!.ToArray(), fences!.ToArray()); }
            catch { handle.Dispose(); throw; }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
