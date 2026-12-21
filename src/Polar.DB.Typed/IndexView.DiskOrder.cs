using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexView<T>
{
    /// <summary>Externally sort scalar view keys and retain only ordered offsets on disk.
    /// The result is revision-bound and must be disposed.</summary>
    public DiskPreparedSelection<T> PrepareDiskBacked(string? scratchDirectory = null,
        int maxRows = 1_000_000, long maxWork = 20_000_000, CancellationToken cancellation = default)
    {
        var budget = NewBudget(maxRows, maxWork, cancellation);
        if (_sorts.Any(s => s.Source.ScalarField == null))
            throw new NotSupportedException("Disk ordering does not support related ordering.");
        string[] names = _sorts.Select(s => s.Source.ScalarField!).Append(_table.ViewIdentityField).ToArray();
        Type[] fieldTypes = names.Select(_table.ViewFieldType).ToArray();
        if (fieldTypes.Any(t => !QueryCheckpointCodec.SupportsKeyType(t)))
            throw new NotSupportedException("Disk ordering requires supported checkpoint key types.");
        Type[] types = fieldTypes.SelectMany(t => new[] { typeof(bool), t }).ToArray();
        var defaults = fieldTypes.Select(t => (IComparable)(t == typeof(string) ? "" : Activator.CreateInstance(t)!)).ToArray();
        bool[] directions = _sorts.Select(s => s.Descending).Append(false).ToArray();
        int Compare(IndexEntry a, IndexEntry b)
        {
            for (int i = 0; i < directions.Length; i++)
            {
                int pos = i * 2;
                int c = ((bool)a.Key[pos]).CompareTo((bool)b.Key[pos]);
                if (c != 0) return c;
                if ((bool)a.Key[pos]) continue;
                c = Math.Sign(ViewKeyComparer.Compare(a.Key[pos + 1], b.Key[pos + 1]));
                if (c != 0) return directions[i] ? -c : c;
            }
            return a.Offset.CompareTo(b.Offset);
        }
        string directory = scratchDirectory ?? Path.GetTempPath();
        return _dependencies.Execute(() =>
        {
            using var spill = new OffsetSpillScope(directory, cancellation);
            var selection = _evaluate();
            budget.CheckRows(selection.Count);
            var builder = new ExternalIndexBuilder(Path.Combine(directory, "polar-view"), types, Compare, cancellation);
            var ordered = spill.StoreScan(write => builder.BuildTo(emit =>
            {
                foreach (var entry in _table.ReadDiskViewKeys(selection, names))
                {
                    budget.Visit(names.Length + 1);
                    var keys = new IComparable[types.Length];
                    for (int i = 0; i < names.Length; i++)
                    {
                        keys[i * 2] = entry.Key[i] == null;
                        keys[i * 2 + 1] = entry.Key[i] ?? defaults[i];
                    }
                    emit(new(keys, entry.Offset));
                }
            }, entry => write(entry.Offset)));
            if (ordered.Count != selection.Count) throw new InvalidDataException("Ordered selection count changed.");
            var diagnostics = new DiskSelectionDiagnostics(ordered.Count, true, ordered.DiskOffsets!.Bytes)
            {
                PeakOffsetBytes = spill.PeakOffsetBytes,
                ReleasedOffsetFiles = spill.ReleasedOffsetFiles,
                OrderStrategy = "external-scalar-view"
            };
            var result = new DiskPreparedSelection<T>(_table, ordered, _dependencies, _dependencies.Capture(), diagnostics);
            spill.Detach(ordered);
            return result;
        });
    }
}
