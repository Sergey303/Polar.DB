using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexView<T>
{
    /// <summary>Externally sort scalar or reduced related view keys and retain ordered offsets on disk.
    /// The result is revision-bound and must be disposed.</summary>
    public DiskPreparedSelection<T> PrepareDiskBacked(string? scratchDirectory = null,
        int maxRows = 1_000_000, long maxWork = 20_000_000, CancellationToken cancellation = default)
    {
        var budget = NewBudget(maxRows, maxWork, cancellation);
        var projection = new DiskProjection(_table, _sorts, null, false);
        string directory = scratchDirectory ?? Path.GetTempPath();
        return _dependencies.Execute(() =>
        {
            using var spill = new OffsetSpillScope(directory, cancellation);
            var selection = _evaluate();
            budget.CheckRows(selection.Count);
            string prefix = Path.Combine(directory, "polar-view");
            var builder = new ExternalIndexBuilder(prefix, projection.Types, projection.Compare, cancellation);
            var ordered = spill.StoreScan(write => builder.BuildTo(emit =>
                projection.Emit(selection, prefix, budget, cancellation, emit), entry => write(entry.Offset)));
            if (ordered.Count != selection.Count) throw new InvalidDataException("Ordered selection count changed.");
            var diagnostics = new DiskSelectionDiagnostics(ordered.Count, true, ordered.DiskOffsets!.Bytes)
            {
                PeakOffsetBytes = spill.PeakOffsetBytes,
                ReleasedOffsetFiles = spill.ReleasedOffsetFiles,
                OrderStrategy = projection.HasRelated ? "external-related-view" : "external-scalar-view"
            };
            var result = new DiskPreparedSelection<T>(_table, ordered, _dependencies, _dependencies.Capture(), diagnostics);
            spill.Detach(ordered);
            return result;
        });
    }
}
