namespace Polar.DB.Typed.Runtime;

internal sealed partial class QueryIndex
{
    private QueryCheckpointStore? _checkpointStore;
    private long _checkpointLoads, _replayedRows;

    internal void ConfigureCheckpoint(QueryCheckpointStore store) => _checkpointStore = store;

    internal void Open(int liveCount)
    {
        var checkpoint = _checkpointStore?.Load(_source.Count(), _source.LogicalTail, Compare);
        if (checkpoint == null)
        {
            Build();
            return;
        }
        var tail = new List<IndexEntry>();
        long expected = _source.Count() - checkpoint.PhysicalCount;
        if (!_source.TryScanCurrentTail(checkpoint.Tail, expected, (offset, row) =>
        {
            if (MakeEntry(row, offset) is { } entry) tail.Add(entry);
            return true;
        }))
        {
            Build();
            return;
        }

        // Primary snapshot was rebuilt on table open. Identify superseded
        // checkpoint postings without decoding their historical payloads.
        var stale = _source.StalePrimarySnapshotOffsets.ToHashSet();
        var removed = new List<long>();
        if (stale.Count != 0)
            for (int i = 0; i < checkpoint.Entries.Length; i++)
                if (stale.Contains(checkpoint.Entries[i].Offset)) removed.Add(i);
        int count = checkpoint.Entries.Length - removed.Count + tail.Count;
        if (count > liveCount || (!_partial && count != liveCount))
        {
            Build();
            return;
        }
        _static = checkpoint.Entries;
        _removed.Clear();
        _removed.UnionWith(removed);
        _delta.Clear();
        foreach (var entry in tail) _delta.Add(entry.Offset, entry);
        _snapshot = null;
        _built = true;
        _checkpointLoads++;
        _replayedRows += expected;
    }

    internal void Checkpoint(int liveCount)
    {
        if (_checkpointStore == null) throw new InvalidOperationException("No checkpoint storage configured.");
        var snapshot = Snapshot();
        if (snapshot.Count > liveCount || (!_partial && snapshot.Count != liveCount))
            throw new InvalidOperationException("Checkpoint live row count mismatch.");
        _source.Flush();
        var entries = snapshot.Entries(0, snapshot.Count).ToArray();
        _checkpointStore.Save(entries, _source.LogicalTail, _source.Count());
        _static = entries;
        _delta.Clear();
        _removed.Clear();
        _snapshot = new IndexSnapshot(_static, Array.Empty<IndexEntry>(), Compare, ReadEntry, _fieldNames);
    }
}
