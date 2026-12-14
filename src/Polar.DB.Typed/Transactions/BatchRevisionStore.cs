using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Polar.DB.Typed.Transactions;

internal static class BatchRevisionStore
{
    internal const string FileName = "batch-revision.v1";
    private const string Prefix = "POLAR-COORDINATED-V1:";

    internal static Guid ReadIdentity(string root)
    {
        string marker = File.ReadAllText(Path.Combine(root, CoordinatedDatabase.MarkerName));
        if (!marker.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(marker[Prefix.Length..].Trim(), "D", out var id) || id == Guid.Empty)
            throw new InvalidDataException("Invalid coordinated database marker.");
        return id;
    }

    internal static Guid Initialize(string root)
    {
        Guid id = Guid.NewGuid();
        Save(root, id, 0);
        using var file = new FileStream(Path.Combine(root, CoordinatedDatabase.MarkerName),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(Encoding.ASCII.GetBytes(Prefix + id.ToString("D") + "\n"));
        file.Flush(true);
        return id;
    }

    internal static long Load(string root, Guid id)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(root, FileName));
        if (bytes.Length != 56 || new Guid(bytes.AsSpan(0,16)) != id ||
            !SHA256.HashData(bytes.AsSpan(0,24)).AsSpan().SequenceEqual(bytes.AsSpan(24)))
            throw new InvalidDataException("Invalid coordinated database revision.");
        long revision = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16,8));
        if (revision < 0) throw new InvalidDataException("Invalid coordinated database revision.");
        return revision;
    }

    internal static void Save(string root, Guid id, long revision)
    {
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        byte[] bytes = new byte[56];
        id.TryWriteBytes(bytes);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16,8), revision);
        SHA256.HashData(bytes.AsSpan(0,24), bytes.AsSpan(24));
        string path = Path.Combine(root, FileName);
        using (var stream = new FileStream(path+".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes); stream.Flush(true);
        }
        File.Move(path+".tmp",path,overwrite:true);
    }
}
