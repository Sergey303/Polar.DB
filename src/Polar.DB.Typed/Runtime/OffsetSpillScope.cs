namespace Polar.DB.Typed.Runtime;

internal enum OffsetSetOperation { Intersect, Union, Except }

/// <summary>Only active during a synchronous, gate-held explicit disk preparation.</summary>
internal sealed class OffsetSpillScope : IDisposable
{
    [ThreadStatic] private static OffsetSpillScope? _current;
    internal static OffsetSpillScope? Current => _current;
    private readonly List<DiskOffsetList> _owned = new();
    private readonly string _prefix;
    private readonly CancellationToken _cancellation;

    internal OffsetSpillScope(string directory, CancellationToken cancellation)
    {
        if (_current != null) throw new InvalidOperationException("Nested disk preparation is unsupported.");
        _cancellation = cancellation;
        cancellation.ThrowIfCancellationRequested();
        _prefix = Path.Combine(directory, "polar-query");
        _current = this;
    }

    internal OffsetSelection Store(IEnumerable<long> values, bool sorted = false, IndexSnapshot? order = null)
    {
        var list = DiskOffsetList.Create(_prefix, values, sorted, _cancellation);
        _owned.Add(list);
        return new OffsetSelection(list, order);
    }

    internal OffsetSelection StoreScan(Action<Action<long>> scan)
    {
        var list = DiskOffsetList.Create(_prefix, scan, false, _cancellation);
        _owned.Add(list);
        return new OffsetSelection(list);
    }

    internal OffsetSelection Unique(IEnumerable<long> offsets)
    {
        var builder = new ExternalIndexBuilder(_prefix, Array.Empty<Type>(), (a,b) => a.Offset.CompareTo(b.Offset), _cancellation);
        using var sorted = builder.Build(emit =>
        {
            foreach (long offset in offsets)
            {
                _cancellation.ThrowIfCancellationRequested();
                emit(new IndexEntry(Array.Empty<IComparable>(), offset));
            }
        });
        return Store(Distinct(sorted), sorted: true);
    }

    private static IEnumerable<long> Distinct(IEnumerable<IndexEntry> entries)
    {
        long? last = null;
        foreach (var entry in entries)
        {
            if (last != entry.Offset) yield return entry.Offset;
            last = entry.Offset;
        }
    }

    private OffsetSelection Sorted(OffsetSelection source) =>
        source.DiskOffsets is { Sorted: true } ? source : Unique(source.Offsets());

    internal OffsetSelection Combine(OffsetSelection left, OffsetSelection right, OffsetSetOperation operation)
    {
        var a = Sorted(left);
        var b = Sorted(right);
        return Store(Merge(a.Offsets(), b.Offsets(), operation), sorted: true);
    }

    private IEnumerable<long> Merge(IEnumerable<long> left, IEnumerable<long> right, OffsetSetOperation op)
    {
        using var a = left.GetEnumerator();
        using var b = right.GetEnumerator();
        bool hasA = a.MoveNext(), hasB = b.MoveNext();
        while (hasA || hasB)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (!hasB || hasA && a.Current < b.Current)
            {
                if (op != OffsetSetOperation.Intersect) yield return a.Current;
                hasA = a.MoveNext();
            }
            else if (!hasA || b.Current < a.Current)
            {
                if (op == OffsetSetOperation.Union) yield return b.Current;
                hasB = b.MoveNext();
            }
            else
            {
                if (op != OffsetSetOperation.Except) yield return a.Current;
                hasA = a.MoveNext();
                hasB = b.MoveNext();
            }
        }
    }

    internal OffsetSelection Order(OffsetSelection selection, IndexSnapshot? order)
    {
        if (order == null) return Sorted(selection);
        // Sort by rank rather than keeping a dense membership hash set.
        var builder = new ExternalIndexBuilder(_prefix, new[] { typeof(int) },
            (a,b) => ((int)a.Key[0]).CompareTo((int)b.Key[0]), _cancellation);
        using var sorted = builder.Build(emit =>
        {
            foreach (long offset in selection.Offsets())
            {
                _cancellation.ThrowIfCancellationRequested();
                emit(new IndexEntry(new IComparable[] { order.Rank(offset) }, offset));
            }
        });
        return Store(sorted.Select(e => e.Offset), order: order);
    }

    internal void Detach(OffsetSelection selection)
    {
        if (selection.DiskOffsets is { } list) _owned.Remove(list);
    }

    public void Dispose()
    {
        _current = null;
        foreach (var list in _owned) list.Dispose();
        _owned.Clear();
    }
}
