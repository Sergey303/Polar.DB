namespace Polar.DB.Typed.Runtime;

internal sealed partial class QueryIndex
{
    private QueryCheckpointStore? _checkpointStore;
    private long _checkpointLoads, _replayedRows, _directoryLoads, _verifiedRows, _rankMapLoads;

    internal void ConfigureCheckpoint(QueryCheckpointStore store) => _checkpointStore = store;

    internal void Open(int liveCount, QueryPrefixVerification? verification = null)
    {
        // Identify stale postings during the existing verification scan,
        // without reading every disk block again for replay.
        var stale = _source.StalePrimarySnapshotOffsets.ToHashSet();
        var checkpoint = _checkpointStore?.Load(_source.Count(), _source.LogicalTail, Compare, stale, verification);
        if (checkpoint == null)
        {
            Build();
            return;
        }
        bool transferred = false;
        try
        {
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
            int count = checkpoint.Entries.Count - checkpoint.RemovedRanks.Length + tail.Count;
            if (count > liveCount || (!_partial && count != liveCount))
            {
                Build();
                return;
            }
            SetStatic(checkpoint.Entries);
            transferred = true;
            _removed.Clear();
            _removed.UnionWith(checkpoint.RemovedRanks);
            _delta.Clear();
            foreach (var entry in tail) _delta.Add(entry.Offset, entry);
            _snapshot = null;
            _built = true;
            _checkpointLoads++;
            if (checkpoint.DirectoryLoaded) _directoryLoads++;
            if (checkpoint.RankMapLoaded) _rankMapLoads++;
            _verifiedRows += checkpoint.VerifiedRows;
            _replayedRows += expected;
        }
        finally
        {
            if (!transferred) (checkpoint.Entries as IDisposable)?.Dispose();
        }
    }

    internal void Checkpoint(int liveCount, QueryPrefixVerification? verification = null)
    {
        if (_checkpointStore == null) throw new InvalidOperationException("No checkpoint storage configured.");
        var snapshot = Snapshot();
        if (snapshot.Count > liveCount || (!_partial && snapshot.Count != liveCount))
            throw new InvalidOperationException("Checkpoint live row count mismatch.");
        _source.Flush();
        SetStatic(_checkpointStore.Save(snapshot.Entries(0, snapshot.Count), snapshot.Count,
            _source.LogicalTail, _source.Count(), verification));
        _delta.Clear();
        _removed.Clear();
        _snapshot = new IndexSnapshot(_static, Array.Empty<IndexEntry>(), Compare, ReadEntry, _fieldNames);
    }
}
