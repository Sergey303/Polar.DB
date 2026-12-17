using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    internal string ViewIdentityField => _scheme.KeyName;
    internal Type ViewFieldType(string name) => _scheme.GetField(name).ClrType;

    // Cover all fields from a single index traversal when possible; otherwise
    // decode each selected raw row once, without constructing a CLR entity.
    internal IEnumerable<IndexEntry> ReadDiskViewKeys(OffsetSelection selection, string[] names)
    {
        var fields = names.Select(_scheme.GetField).ToArray();
        var positions = names.Select(name => selection.Snapshot?.FieldPosition(name) ?? -1).ToArray();
        if (positions.All(p => p >= 0))
        {
            foreach (var entry in selection.CoveringEntries()!)
                yield return new(positions.Select(p => entry.Key[p]).ToArray(), entry.Offset);
            yield break;
        }
        foreach (long offset in selection.Offsets())
        {
            var row = _owner.Active.GetByOffset(offset);
            var keys = fields.Select(f => (IComparable)f.FromStorageValue(f.ReadStorageValue(row))!).ToArray();
            yield return new(keys, offset);
        }
    }
}
