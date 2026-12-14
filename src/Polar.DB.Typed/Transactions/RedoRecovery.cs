using System.Buffers.Binary;

namespace Polar.DB.Typed.Transactions;

internal static class RedoRecovery
{
    internal static long Recover(string root, Guid databaseId, long currentRevision)
    {
        if (!File.Exists(Path.Combine(root, RedoJournal.FileName))) return currentRevision;
        var batch = RedoJournal.Load(root);
        if (batch.DatabaseId != databaseId ||
            (batch.Revision != currentRevision && batch.Revision - 1 != currentRevision))
            throw new InvalidDataException("Batch journal does not belong to the current database revision.");
        foreach (var entry in batch.Entries) Validate(root, entry);
        foreach (var entry in batch.Entries) Replay(root, entry);
        BatchRevisionStore.Save(root, databaseId, batch.Revision);
        RedoJournal.Complete(root);
        return batch.Revision;
    }

    private static string TablePath(string root, RedoEntry entry)
    {
        string path = Path.Combine(root, entry.Table);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(Path.Combine(path, "data-00.bin")) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked storage is not supported by recovery.");
        return path;
    }

    private static void Validate(string root, RedoEntry entry)
    {
        string path = TablePath(root, entry);
        if (!RedoJournal.SchemaHash(path).AsSpan().SequenceEqual(entry.SchemaHash))
            throw new InvalidDataException("Batch table schema changed.");
        using var file = File.Open(Path.Combine(path, "data-00.bin"), FileMode.Open, FileAccess.Read, FileShare.None);
        long end = checked(entry.Tail + entry.Payload.Length);
        if (file.Length < entry.Tail || file.Length > end ||
            !RedoJournal.BoundaryHash(file, entry.Tail).AsSpan().SequenceEqual(entry.BoundaryHash))
            throw new InvalidDataException("Batch source boundary changed.");
        file.Position = entry.Tail;
        int existing = checked((int)(file.Length - entry.Tail));
        byte[] suffix = new byte[existing];
        file.ReadExactly(suffix);
        if (!suffix.AsSpan().SequenceEqual(entry.Payload.AsSpan(0, existing)))
            throw new InvalidDataException("Unexpected bytes in batch tail.");
        _ = checked(entry.Count + entry.Rows);
    }

    private static void Replay(string root, RedoEntry entry)
    {
        using var file = File.Open(Path.Combine(TablePath(root, entry), "data-00.bin"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        int existing = checked((int)(file.Length - entry.Tail));
        file.Position = file.Length;
        file.Write(entry.Payload.AsSpan(existing));
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(header, checked(entry.Count + entry.Rows));
        file.Position = 0; file.Write(header); file.Flush(true);
    }
}
