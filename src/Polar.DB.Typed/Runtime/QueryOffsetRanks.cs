using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Derived, fixed-width offset-to-rank map for sparse checkpoint replay.</summary>
internal static class QueryOffsetRanks
{
    private const int Magic = 0x5044524B; // PDRK
    private const int Version = 1;
    private const int HeaderBytes = 44;
    private const int EntryBytes = 12;
    internal const int MaxProbes = 4096;

    internal static long[]? LoadRemoved(string path, byte[] checkpointHash, int rows,
        long tail, IReadOnlyList<long> stale)
    {
        if (stale.Count > MaxProbes) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long payloadEnd = HeaderBytes + (long)rows * EntryBytes;
            if (file.Length != payloadEnd + QueryCheckpointCodec.DigestSize) return null;
            byte[] hash = QueryCheckpointCodec.HashRange(file, 0, payloadEnd);
            using var reader = new BinaryReader(file, Encoding.UTF8, true);
            if (!hash.AsSpan().SequenceEqual(QueryCheckpointCodec.ReadExact(reader, QueryCheckpointCodec.DigestSize)))
                return null;
            file.Position = 0;
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version ||
                !checkpointHash.AsSpan().SequenceEqual(QueryCheckpointCodec.ReadExact(reader, 32)) ||
                reader.ReadInt32() != rows) return null;
            var removed = new HashSet<long>();
            foreach (long offset in stale)
            {
                if (offset < 8 || offset >= tail) return null;
                int low = 0, high = rows;
                while (low < high)
                {
                    int middle = low + (high - low) / 2;
                    file.Position = HeaderBytes + (long)middle * EntryBytes;
                    long candidate = reader.ReadInt64();
                    if (candidate < offset) low = middle + 1;
                    else high = middle;
                }
                if (low == rows) continue;
                file.Position = HeaderBytes + (long)low * EntryBytes;
                if (reader.ReadInt64() != offset) continue;
                int rank = reader.ReadInt32();
                if ((uint)rank >= (uint)rows || !removed.Add(rank)) return null;
            }
            return removed.Order().ToArray();
        }
        catch (Exception ex) when (OptionalError(ex)) { return null; }
    }

    // Verify each hit against its actual posting. Read each touched block
    // at most once; missing offsets are legitimate in a partial index.
    internal static bool ValidateRemoved(BinaryReader reader, long[] positions, Type[] types,
        long[] ranks, IReadOnlySet<long> stale, long payloadEnd)
    {
        try
        {
            int block = -1, next = 0;
            foreach (long rank in ranks)
            {
                int targetBlock = (int)(rank / DiskIndexEntries.BlockSize);
                int target = (int)(rank % DiskIndexEntries.BlockSize);
                if (block != targetBlock)
                {
                    reader.BaseStream.Position = positions[targetBlock];
                    block = targetBlock;
                    next = 0;
                }
                while (next <= target)
                {
                    var entry = DiskIndexEntries.ReadEntry(reader, types, block + 1 < positions.Length ? positions[block + 1] : payloadEnd);
                    if (next == target && !stale.Contains(entry.Offset)) return false;
                    next++;
                }
            }
            return true;
        }
        catch (Exception ex) when (OptionalError(ex)) { return false; }
    }

    // Input arrays are sorted and checked for uniqueness by the full checkpoint validator.
    internal static void TrySave(string path, byte[] checkpointHash, long[] offsets, int[] ranks)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var writer = new BinaryWriter(file, Encoding.UTF8, true))
            {
                writer.Write(Magic); writer.Write(Version); writer.Write(checkpointHash); writer.Write(offsets.Length);
                for (int i = 0; i < offsets.Length; i++)
                {
                    writer.Write(offsets[i]);
                    writer.Write(ranks[i]);
                }
                writer.Flush();
                writer.Write(QueryCheckpointCodec.HashRange(file, 0, file.Length));
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (OptionalError(ex)) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (OptionalError(ex)) { }
        }
    }

    private static bool OptionalError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or
            FormatException or ArgumentException or OverflowException;
}
