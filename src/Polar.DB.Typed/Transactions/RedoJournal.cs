using System.Security.Cryptography;
using System.Text;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed.Transactions;

internal sealed record RedoEntry(string Table, long Tail, long Count, int Rows,
    byte[] SchemaHash, byte[] BoundaryHash, byte[] Payload);

internal sealed record RedoBatch(Guid DatabaseId, long Revision, IReadOnlyList<RedoEntry> Entries);

internal static class RedoJournal
{
    internal const string FileName = "pending-batch.v1";
    internal const int MaxBytes = 64 * 1024 * 1024;
    private const int Magic = 0x50444254;

    internal static void Publish(string root, Guid databaseId, long revision, IReadOnlyList<RedoEntry> entries)
    {
        string path = Path.Combine(root, FileName);
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload, Encoding.UTF8, true);
        writer.Write(Magic); writer.Write(1); writer.Write(databaseId.ToByteArray());
        writer.Write(revision); writer.Write(entries.Count);
        foreach (var e in entries)
        {
            writer.Write(e.Table); writer.Write(e.Tail); writer.Write(e.Count);
            writer.Write(e.Rows); writer.Write(e.SchemaHash); writer.Write(e.BoundaryHash);
            writer.Write(e.Payload.Length); writer.Write(e.Payload);
            if (payload.Length > MaxBytes) throw new InvalidOperationException("Batch journal exceeds 64 MiB.");
        }
        writer.Flush();
        byte[] bytes = payload.ToArray();
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes); stream.Write(SHA256.HashData(bytes)); stream.Flush(true);
        }
        File.Move(path + ".tmp", path);
    }

    internal static RedoBatch Load(string root)
    {
        using var file = new FileStream(Path.Combine(root, FileName), FileMode.Open, FileAccess.Read, FileShare.None);
        if (file.Length < 68 || file.Length > MaxBytes + 32)
            throw new InvalidDataException("Invalid batch journal size.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        int length = bytes.Length - 32;
        if (!SHA256.HashData(bytes.AsSpan(0, length)).AsSpan().SequenceEqual(bytes.AsSpan(length)))
            throw new InvalidDataException("Invalid batch journal checksum.");
        using var stream = new MemoryStream(bytes, 0, length, false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadInt32() != Magic || reader.ReadInt32() != 1)
            throw new InvalidDataException("Unsupported batch journal.");
        Guid databaseId = new(QueryCheckpointCodec.ReadExact(reader, 16));
        long revision = reader.ReadInt64();
        if (databaseId == Guid.Empty || revision <= 0) throw new InvalidDataException("Invalid batch identity.");
        int n = reader.ReadInt32();
        if (n < 1 || n > 1024) throw new InvalidDataException("Invalid batch table count.");
        var entries = new List<RedoEntry>(n);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++)
        {
            string table = reader.ReadString();
            if (!ValidName(table) || !names.Add(table)) throw new InvalidDataException("Invalid batch table name.");
            long tail = reader.ReadInt64(), count = reader.ReadInt64();
            int rows = reader.ReadInt32();
            byte[] schema = QueryCheckpointCodec.ReadExact(reader, 32);
            byte[] boundary = QueryCheckpointCodec.ReadExact(reader, 32);
            int size = reader.ReadInt32();
            if (tail < 8 || count < 0 || rows < 1 || size < 1 || size > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid batch entry.");
            entries.Add(new(table, tail, count, rows, schema, boundary, QueryCheckpointCodec.ReadExact(reader, size)));
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected journal trailing bytes.");
        return new(databaseId, revision, entries);
    }

    internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name)
        && name != "." && name != ".." && name.IndexOfAny(new[] { '/', '\\', ':' }) < 0
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.StartsWith('.')
        && !name.EndsWith('.') && !name.EndsWith(' ')
        && !name.StartsWith("pending-batch.", StringComparison.OrdinalIgnoreCase)
        && !name.StartsWith("batch-revision.", StringComparison.OrdinalIgnoreCase);

    internal static byte[] SchemaHash(string tablePath) =>
        SHA256.HashData(File.ReadAllBytes(Path.Combine(tablePath, "schema.json")));

    internal static byte[] BoundaryHash(Stream stream, long tail)
    {
        long start = Math.Max(8, tail - 65536);
        return QueryCheckpointCodec.HashRange(stream, start, tail - start);
    }

    internal static void Complete(string root) => File.Delete(Path.Combine(root, FileName));
}
