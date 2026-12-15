using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexSelection<T>
{
    /// <summary>Project distinct persisted keys of an explicitly named index.</summary>
    public IReadOnlyList<TKey> ProjectIndexKeys<TKey>(string index, string key)
        where TKey : IComparable<TKey>, IComparable =>
        ProjectIndexKeysWithDiagnostics<TKey>(index, key).Keys;

    /// <summary>Does not hydrate source rows. The named index must cover the entire selection.</summary>
    public IndexKeyProjection<TKey> ProjectIndexKeysWithDiagnostics<TKey>(string index, string key)
        where TKey : IComparable<TKey>, IComparable => _dependencies.Execute(() =>
    {
        var source = _table.QueryIndexByName(index);
        source.ValidateProjection<TKey>(key);
        var snapshot = source.Snapshot();
        var selected = Evaluate();
        if (ReferenceEquals(selected.Snapshot, snapshot))
        {
            var values = selected.CoveringKeys(key)!.Select(pair => (TKey)pair.Key).Distinct().ToArray();
            return new IndexKeyProjection<TKey>(values, selected.Count, 0);
        }

        // A composed selection may have lost its contiguous index shape.
        // Scan persisted keys rather than re-evaluating the computed function.
        int position = snapshot.FieldPosition(key);
        var remaining = selected.Offsets().ToHashSet();
        var keys = new HashSet<TKey>();
        long reads = 0;
        if (remaining.Count != 0)
            foreach (var entry in snapshot.Entries(0, snapshot.Count))
            {
                reads++;
                if (remaining.Remove(entry.Offset)) keys.Add((TKey)entry.Key[position]);
                if (remaining.Count == 0) break;
            }
        if (remaining.Count != 0)
            throw new InvalidOperationException("Index does not cover the entire selection.");
        return new IndexKeyProjection<TKey>(keys.ToArray(), reads, 0);
    });
}
