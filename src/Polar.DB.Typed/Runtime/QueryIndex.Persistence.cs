namespace Polar.DB.Typed.Runtime;

internal sealed partial class QueryIndex
{
    private QueryCheckpointStore? _checkpointStore;
    private long _checkpointLoads, _replayedRows;

    internal void ConfigureCheckpoint(QueryCheckpointStore store) => _checkpointStore = store;

    internal void Open()
    {
        if (_checkpointStore == null || _source.HasStalePrimarySnapshotRows)
        {
            Build();
            return;
        }
        var checkpoint = _checkpointStore.Load(_source.Count(), _source.LogicalTail, Compare);
        if (checkpoint == null)
        {
            Build();
            return;
        }
        var tail = new List<IndexEntry>();
        long expected = _source.Count() - checkpoint.Entries.Length;
        if (!_source.TryScanAppendTail(checkpoint.Tail, expected, (offset, row) =>
        {
            tail.Add(MakeEntry(row, offset));
            return true;
        }))
        {
            Build();
            return;
        }

        _static = checkpoint.Entries;
        _delta.Clear();
        _delta.AddRange(tail);
        _snapshot = null;
        _built = true;
        _checkpointLoads++;
        _replayedRows += tail.Count;
    }

    internal void Checkpoint()
    {
        if (_checkpointStore == null) throw new InvalidOperationException("No checkpoint storage configured.");
        var snapshot = Snapshot();
        if (snapshot.Count != _source.Count() || _source.HasStalePrimarySnapshotRows)
            throw new InvalidOperationException("Typed checkpoints require an append-only sequence.");
        _source.Flush();
        // Consolidate at an explicit checkpoint, never in ordinary read-after-append.
        var entries = snapshot.Entries(0, snapshot.Count).ToArray();
        _checkpointStore.Save(entries, _source.LogicalTail);
        _static = entries;
        _delta.Clear();
        _snapshot = new IndexSnapshot(_static, Array.Empty<IndexEntry>(), Compare, ReadEntry, _fieldNames);
    }
}
