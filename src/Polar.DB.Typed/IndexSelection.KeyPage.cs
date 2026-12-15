namespace Polar.DB.Typed;

public sealed partial class IndexSelection<T>
{
    /// <summary>Read aligned key tuples directly from a contiguous named index range.</summary>
    public IndexPage<IReadOnlyList<IComparable>> PageIndexKeys(string index, long offset, int limit,
        params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Length == 0 || offset < 0 || limit < 0)
            throw new ArgumentException("Invalid index key page.");
        return _dependencies.Execute(() =>
        {
            var snapshot = _table.QueryIndexByName(index).Snapshot();
            var selected = Evaluate();
            if (!ReferenceEquals(selected.Snapshot, snapshot))
                throw new InvalidOperationException("Key pages require a contiguous range of the named index.");
            var positions = keys.Select(snapshot.FieldPosition).ToArray();
            if (positions.Any(p => p < 0)) throw new ArgumentException("Unknown index key.");
            return new IndexPage<IReadOnlyList<IComparable>>(selected.Count, offset,
                selected.KeyPage(positions, offset, limit));
        });
    }
}
