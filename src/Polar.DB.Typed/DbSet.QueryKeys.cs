using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    internal int QueryRowCount => _primaryKeyMap.Count;

    internal void ValidateProjectionField<TKey>(string name) =>
        _scheme.GetField(name).EnsureClrType<TKey>();

    internal OffsetSelection ProjectionOffsets(string name)
    {
        var covering = _queryDefinitions.Where(pair => pair.Value.Any(f => f.Name == name))
            .OrderBy(pair => pair.Value.Length).ThenBy(pair => pair.Key, StringComparer.Ordinal).FirstOrDefault();
        if (covering.Key == null) return AllQueryOffsets();
        var snapshot = QueryIndexByName(covering.Key).Snapshot();
        return new OffsetSelection(snapshot, 0, snapshot.Count);
    }

    internal IEnumerable<(long Offset, TKey Key)> ReadQueryKeys<TKey>(
        OffsetSelection selection, string name, out bool covered)
    {
        var field = _scheme.GetField(name);
        field.EnsureClrType<TKey>();
        var entries = selection.CoveringKeys(name);
        covered = entries != null;
        return entries != null
            ? entries.Select(pair => (pair.Offset, (TKey)pair.Key))
            : selection.Offsets().Select(offset => (offset, field.ReadClrValue<TKey>(_owner.Active.GetByOffset(offset))));
    }
}
