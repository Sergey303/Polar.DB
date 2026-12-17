using System.Security.Cryptography;
using System.Text;

namespace Polar.DB.Typed.Runtime;

internal static class QueryCheckpointCodec
{
    internal const int DigestSize = 32;

    internal static byte[] HashRange(Stream stream, long start, long length)
    {
        if (start < 0 || length < 0 || start > stream.Length || length > stream.Length - start)
            throw new InvalidDataException("Invalid checkpoint hash range.");
        stream.Position = start;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (length != 0)
        {
            int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read == 0) throw new EndOfStreamException();
            hash.AppendData(buffer, 0, read);
            length -= read;
        }
        return hash.GetHashAndReset();
    }

    internal static byte[] HashDataPrefix(string dataPath, long tail)
    {
        using var data = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // The sequence header count changes on append; the existing payload does not.
        return HashRange(data, sizeof(long), tail - sizeof(long));
    }

    internal static byte[] Definition(string name, IEnumerable<(string Name, Type Type, int Storage)> schema,
        IEnumerable<(string Name, bool Descending)> fields)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, true);
        writer.Write("ordinal-clr-offset-v1");
        writer.Write(name);
        var all = schema.ToArray();
        writer.Write(all.Length);
        foreach (var field in all)
        {
            writer.Write(field.Name); writer.Write(field.Type.FullName!); writer.Write(field.Storage);
        }
        var keys = fields.ToArray();
        writer.Write(keys.Length);
        foreach (var field in keys) { writer.Write(field.Name); writer.Write(field.Descending); }
        writer.Flush();
        return SHA256.HashData(bytes.ToArray());
    }

    internal static bool SupportsKeyType(Type type) => type == typeof(int) || type == typeof(long) ||
        type == typeof(bool) || type == typeof(Guid) || type == typeof(string);

    internal static byte[] ExtendedDefinition(byte[] original, string? predicateVersion, IndexField[] fields)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, true);
        writer.Write("computed-partial-v1"); writer.Write(original);
        writer.Write(predicateVersion != null);
        if (predicateVersion != null) writer.Write(predicateVersion);
        foreach (var field in fields)
        {
            writer.Write(field.Type.FullName!);
            writer.Write(field.Version != null);
            if (field.Version != null) writer.Write(field.Version);
        }
        writer.Flush();
        return SHA256.HashData(bytes.ToArray());
    }

    internal static void WriteKey(BinaryWriter writer, IComparable key)
    {
        switch (key)
        {
            case int n: writer.Write(n); break;
            case long n: writer.Write(n); break;
            case bool b: writer.Write(b); break;
            case Guid g: writer.Write(g.ToByteArray()); break;
            case string s: writer.Write(s); break;
            default: throw new InvalidDataException("Unsupported checkpoint key type.");
        }
    }

    internal static long EncodedKeyBytes(IComparable key)
    {
        if (key is string s)
        {
            int size = Encoding.UTF8.GetByteCount(s);
            int prefix = 1;
            for (uint remaining = (uint)size; remaining >= 128; remaining >>= 7) prefix++;
            return (long)size + prefix;
        }
        return key switch
        {
            int => sizeof(int), long => sizeof(long), bool => sizeof(byte), Guid => 16,
            _ => throw new InvalidDataException("Unsupported checkpoint key type.")
        };
    }

    internal static IComparable ReadKey(BinaryReader reader, Type type, long end)
    {
        if (type == typeof(int)) return reader.ReadInt32();
        if (type == typeof(long)) return reader.ReadInt64();
        if (type == typeof(bool)) return reader.ReadBoolean();
        if (type == typeof(Guid)) return new Guid(ReadExact(reader, 16));
        if (type == typeof(string))
        {
            int size = reader.Read7BitEncodedInt();
            if (size < 0 || size > end - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid checkpoint string length.");
            return Encoding.UTF8.GetString(ReadExact(reader, size));
        }
        throw new InvalidDataException("Unsupported checkpoint key type.");
    }

    internal static byte[] ReadExact(BinaryReader reader, int count)
    {
        byte[] bytes = new byte[count];
        reader.BaseStream.ReadExactly(bytes);
        return bytes;
    }
}
