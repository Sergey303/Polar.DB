namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    /// <summary>Append a deletion marker. Returns false when the logical key is absent.</summary>
    public bool Delete(IComparable key)
    {
        ThrowIfDisposed();
        EnsureStandaloneWrite();
        if (!_scheme.TombstonesEnabled)
            throw new NotSupportedException("Deletion requires EnableDeletion on a new table.");
        var storageKey = _scheme.NormalizeKey(key);
        bool deleted = false;
        _gate.Write(() =>
        {
            if (!_owner.Active.TryGetLiveOffset(storageKey, out long oldOffset))
                return;
            var previous = _owner.Active.GetByOffset(oldOffset);
            var marker = _scheme.CreateTombstone(previous);
            QueryRevision++;
            _hasVersionChangesSinceOpen = true;
            try
            {
                _owner.AppendElement(marker);
                foreach (var index in _queryIndexes.Values)
                    index.RemoveVersion(previous, oldOffset);
                _liveCount--;
                _appendCollector.Append(marker);
                deleted = true;
            }
            catch
            {
                TryRecoverInMemoryMaps();
                throw;
            }
        });
        return deleted;
    }
}
