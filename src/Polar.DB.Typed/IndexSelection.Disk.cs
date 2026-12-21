using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexSelection<T>
{
    /// <summary>Prepare an ordered selection with disk-backed offset set operations.
    /// Dispose the result when finished. A contiguous range can remain a zero-copy view.
    /// Joins use external sorting for checkpoint-compatible keys.</summary>
    public DiskPreparedSelection<T> PrepareDiskBacked(string? scratchDirectory = null,
        CancellationToken cancellationToken = default) => _dependencies.Execute(() =>
    {
        string directory = scratchDirectory ?? Path.GetTempPath();
        using var spill = new OffsetSpillScope(directory, cancellationToken);
        var ordered = Ordered();
        cancellationToken.ThrowIfCancellationRequested();
        // Some existing plans can return a materialized RAM list with an order.
        if (ordered.Snapshot == null && ordered.DiskOffsets == null)
            ordered = spill.Store(ordered.Offsets());
        var diagnostics = new DiskSelectionDiagnostics(ordered.Count, ordered.DiskOffsets != null,
            ordered.DiskOffsets?.Bytes ?? 0)
        {
            PeakOffsetBytes = spill.PeakOffsetBytes,
            ReleasedOffsetFiles = spill.ReleasedOffsetFiles,
            OrderStrategy = spill.OrderStrategy
        };
        var result = new DiskPreparedSelection<T>(_table, ordered, _dependencies, _dependencies.Capture(), diagnostics);
        spill.Detach(ordered);
        return result;
    });
}

/// <summary>Temporary offset storage; not a durable checkpoint or a query-result cache.</summary>
public sealed record DiskSelectionDiagnostics(int Rows, bool FileBacked, long OffsetBytes)
{
    /// <summary>Peak simultaneously owned offset payloads; excludes sorter runs and buffers.</summary>
    public long PeakOffsetBytes { get; init; }
    public int ReleasedOffsetFiles { get; init; }
    public string OrderStrategy { get; init; } = "already-ordered";
}

/// <summary>Valid until a participating table mutates, or the selection is disposed.</summary>
public sealed class DiskPreparedSelection<T> : IDisposable
{
    private readonly DbSet<T> _table;
    private readonly OffsetSelection _selection;
    private readonly QueryDependencies _dependencies;
    private readonly long[] _revisions;
    private readonly DiskSelectionDiagnostics _diagnostics;
    private readonly object _lifetime = new();
    private bool _disposed;

    internal DiskPreparedSelection(DbSet<T> table, OffsetSelection selection,
        QueryDependencies dependencies, long[] revisions, DiskSelectionDiagnostics diagnostics)
    {
        _table = table;
        _selection = selection;
        _dependencies = dependencies;
        _revisions = revisions;
        _diagnostics = diagnostics;
    }

    private TResult Read<TResult>(Func<TResult> read) => _dependencies.Execute(() =>
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _dependencies.Validate(_revisions);
            return read();
        }
    });

    public long Count() => Read(() => (long)_selection.Count);
    public IReadOnlyList<T> Page(long offset, int limit) =>
        Read(() => _table.ReadQueryPage(_selection, offset, limit));
    public IReadOnlyList<T> GetPage(long offset, int limit) => Page(offset, limit);
    public DiskSelectionDiagnostics Diagnostics() => Read(() => _diagnostics);

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
            _selection.DiskOffsets?.Dispose();
        }
    }
}
