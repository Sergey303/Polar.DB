using System.Text;

namespace Polar.DB.Typed.Runtime;

internal sealed record QueryCheckpoint(IndexEntry[] Entries, long Tail, long PhysicalCount);

internal sealed class QueryCheckpointStore(string path, string dataPath, byte[] definition, Type[] keyTypes)
{
    private const int Magic = 0x50445149; // PDQI
    private const int Version = 2;
    private const int HeaderBytes = 4 + 4 + 32 + 8 + 8 + 32; // v1 minimum

    internal QueryCheckpoint? Load(long count, long tail, Comparison<IndexEntry> compare)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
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
            var entries = new IndexEntry[(int)rows];
            var offsets = new HashSet<long>();
            for (int i = 0; i < entries.Length; i++)
            {
                long offset = reader.ReadInt64();
                if (offset < 8 || offset >= checkpointTail || !offsets.Add(offset)) return null;
                var key = keyTypes.Select(type => QueryCheckpointCodec.ReadKey(reader, type)).ToArray();
                var entry = new IndexEntry(key, offset);
                if (i != 0 && compare(entries[i - 1], entry) >= 0) return null;
                entries[i] = entry;
            }
            if (file.Position != payloadEnd) return null;
            return new(entries, checkpointTail, physical);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    internal void Save(IndexEntry[] entries, long tail, long physicalCount)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] dataHash = QueryCheckpointCodec.HashDataPrefix(dataPath, tail);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var writer = new BinaryWriter(file, Encoding.UTF8, true))
            {
                writer.Write(Magic); writer.Write(Version); writer.Write(definition);
                writer.Write((long)entries.Length); writer.Write(tail); writer.Write(physicalCount); writer.Write(dataHash);
                foreach (var entry in entries)
                {
                    writer.Write(entry.Offset);
                    foreach (var key in entry.Key) QueryCheckpointCodec.WriteKey(writer, key);
                }
                writer.Flush();
                byte[] digest = QueryCheckpointCodec.HashRange(file, 0, file.Length);
                writer.Write(digest); writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
