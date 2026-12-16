using System.Security.Cryptography;

namespace Polar.DB.Typed.Runtime;

/// <summary>One table, one gate-held batch. Never retain verification across calls.</summary>
internal sealed class QueryPrefixVerification : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly Dictionary<long, byte[]> _digests = new();
    private readonly byte[] _buffer = new byte[64 * 1024];
    private long _position = sizeof(long);
    private string? _path;
    internal long BytesRead { get; private set; }
    internal int PrefixReads { get; private set; }
    internal int ReusedDigests { get; private set; }

    internal byte[] Hash(string path, long tail)
    {
        if (tail < sizeof(long)) throw new InvalidDataException("Invalid source prefix.");
        if (_path != null && !StringComparer.Ordinal.Equals(_path, path))
            throw new InvalidOperationException("Verification batch cannot span tables.");
        _path = path;
        if (_digests.TryGetValue(tail, out var found))
        {
            ReusedDigests++;
            return found;
        }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (tail > file.Length) throw new InvalidDataException("Invalid source prefix.");
        if (tail < _position)
        {
            // Out-of-order checkpoints: restart the streaming hash, never
            // combine ordinary SHA-256 digests as if they were a Merkle tree.
            _hash.GetHashAndReset();
            _position = sizeof(long);
        }
        file.Position = _position;
        PrefixReads++;
        try
        {
            while (_position < tail)
            {
                int count = file.Read(_buffer, 0, (int)Math.Min(_buffer.Length, tail - _position));
                if (count == 0) throw new EndOfStreamException();
                _hash.AppendData(_buffer, 0, count);
                _position += count;
                BytesRead += count;
            }
            byte[] digest = _hash.GetCurrentHash();
            _digests.Add(tail, digest);
            return digest;
        }
        catch
        {
            _hash.GetHashAndReset();
            _position = sizeof(long);
            throw;
        }
    }

    public void Dispose() => _hash.Dispose();
}
