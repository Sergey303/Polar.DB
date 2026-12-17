using System.Text;

namespace Polar.DB.Typed.Runtime;

/// <summary>Optional derived directory of an already fully validated checkpoint.</summary>
internal sealed record QueryBlockDirectory(long[] Positions, IndexEntry[] Fences)
{
    private const int Magic = 0x50444244; // PDBD
    private const int Version = 1;
    private const int DigestBytes = QueryCheckpointCodec.DigestSize;

    internal static QueryBlockDirectory? Load(string path, byte[] checkpointHash, int rows,
        long start, long end, long tail, Type[] types, Comparison<IndexEntry> compare)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long payloadEnd = file.Length - DigestBytes;
            if (payloadEnd < 52) return null;
            byte[] hash = QueryCheckpointCodec.HashRange(file, 0, payloadEnd);
            using var reader = new BinaryReader(file, Encoding.UTF8, true);
            if (!hash.AsSpan().SequenceEqual(QueryCheckpointCodec.ReadExact(reader, DigestBytes))) return null;
            file.Position = 0;
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version ||
                !checkpointHash.AsSpan().SequenceEqual(QueryCheckpointCodec.ReadExact(reader, DigestBytes)) ||
                reader.ReadInt32() != rows || reader.ReadInt32() != DiskIndexEntries.BlockSize) return null;
            int count = reader.ReadInt32();
            int expected = rows == 0 ? 0 : (rows - 1) / DiskIndexEntries.BlockSize + 1;
            if (count != expected || count > (payloadEnd - file.Position) / (16 + types.Length)) return null;
            var positions = new long[count];
            var fences = new IndexEntry[count];
            for (int i = 0; i < count; i++)
            {
                long position = reader.ReadInt64();
                if (position < start || position >= end ||
                    (i == 0 ? position != start : position <= positions[i - 1])) return null;
                var fence = DiskIndexEntries.ReadEntry(reader, types, payloadEnd);
                if (fence.Offset < 8 || fence.Offset >= tail ||
                    (i > 0 && compare(fences[i - 1], fence) >= 0)) return null;
                positions[i] = position;
                fences[i] = fence;
            }
            if (file.Position != payloadEnd) return null;
            return new(positions, fences);
        }
        catch (Exception ex) when (IsOptionalFileError(ex))
        {
            return null;
        }
    }

    internal void TrySave(string path, byte[] checkpointHash, int rows)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var writer = new BinaryWriter(file, Encoding.UTF8, true))
            {
                writer.Write(Magic); writer.Write(Version); writer.Write(checkpointHash);
                writer.Write(rows); writer.Write(DiskIndexEntries.BlockSize); writer.Write(Positions.Length);
                for (int i = 0; i < Positions.Length; i++)
                {
                    writer.Write(Positions[i]);
                    writer.Write(Fences[i].Offset);
                    foreach (var key in Fences[i].Key) QueryCheckpointCodec.WriteKey(writer, key);
                }
                writer.Flush();
                writer.Write(QueryCheckpointCodec.HashRange(file, 0, file.Length));
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (IsOptionalFileError(ex))
        {
            // Read-only archives and failed optional writes remain queryable.
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (IsOptionalFileError(ex)) { }
        }
    }

    private static bool IsOptionalFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or
            FormatException or ArgumentException or OverflowException;
}
