using Polar.DB.Typed.Transactions;

namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    private sealed record BatchRow(object Record, object? Previous, long OldOffset, int CountChange);

    // Called only with the table's query write gate held.
    internal PreparedBatchTable PrepareBatch(IReadOnlyList<BatchMutation<T>> changes)
    {
        var rows = new List<BatchRow>();
        var keys = new HashSet<IComparable>();
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload);
        foreach (var change in changes)
        {
            object? record = change.Kind == MutationKind.Delete ? null : _scheme.ToRecord(change.Value!);
            var key = record == null ? _scheme.NormalizeKey(change.Key!) : _scheme.GetRecordKey(record);
            if (!keys.Add(key)) throw new InvalidOperationException("Duplicate logical key in batch.");
            bool exists = _owner.Active.TryGetLiveOffset(key, out long oldOffset);
            if (change.Kind == MutationKind.Append && exists)
                throw new InvalidOperationException($"Duplicate primary key '{key}'.");
            if (change.Kind != MutationKind.Append && !exists)
                throw new KeyNotFoundException($"No existing record for key '{key}'.");
            object? previous = exists ? _owner.Active.GetByOffset(oldOffset) : null;
            record ??= _scheme.CreateTombstone(previous!);
            if (change.Kind != MutationKind.Delete)
            {
                _externalKeyIndexes.ValidateAddToBuiltIndexes(record);
                ValidateQueryKeys(record);
            }
            int countChange = change.Kind == MutationKind.Append ? 1 : change.Kind == MutationKind.Delete ? -1 : 0;
            rows.Add(new(record, previous, oldOffset, countChange));
            ByteFlow.Serialize(writer, record, _scheme.RecordType);
            if (payload.Length > RedoJournal.MaxBytes) throw new InvalidOperationException("Batch exceeds journal budget.");
        }
        writer.Flush();
        _owner.Active.FlushDurableData();
        long tail = _owner.Active.LogicalTail, count = _owner.Active.Count();
        string path = Path.Combine(_tablePath, "data-00.bin");
        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (source.Length != tail) throw new InvalidDataException("Unexpected sequence tail.");
        var entry = new RedoEntry(_scheme.StorageName, tail, count, rows.Count,
            RedoJournal.SchemaHash(_tablePath), RedoJournal.BoundaryHash(source, tail), payload.ToArray());
        return new(entry, () => ApplyBatch(rows, entry), _gate.Poison);
    }

    private void ApplyBatch(List<BatchRow> rows, RedoEntry entry)
    {
        QueryRevision++;
        foreach (var row in rows)
        {
            _owner.AppendElement(row.Record);
            if (row.Previous != null)
            {
                _hasVersionChangesSinceOpen = true;
                foreach (var index in _queryIndexes.Values) index.RemoveVersion(row.Previous, row.OldOffset);
            }
            _liveCount += row.CountChange;
            _appendCollector.Append(row.Record);
        }
        if (_owner.Active.LogicalTail != checked(entry.Tail + entry.Payload.Length) ||
            _owner.Active.Count() != checked(entry.Count + entry.Rows))
            throw new InvalidDataException("Unexpected batch sequence length.");
        _owner.Active.FlushDurableData();
    }
}
