namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    /// <summary>Append a new version of an existing logical key, retaining physical history.</summary>
    public void Replace(T value)
    {
        ThrowIfDisposed();
        EnsureStandaloneWrite();
        object record = _scheme.ToRecord(value);
        var key = _scheme.GetRecordKey(record);
        _gate.Write(() =>
        {
            if (!_owner.Active.TryGetLiveOffset(key, out long oldOffset))
                throw new KeyNotFoundException($"No existing record for key '{key}'.");
            object previous = _owner.Active.GetByOffset(oldOffset);
            _externalKeyIndexes.ValidateAddToBuiltIndexes(record);
            ValidateQueryKeys(record);

            QueryRevision++;
            _hasVersionChangesSinceOpen = true;
            try
            {
                _owner.AppendElement(record);
                foreach (var index in _queryIndexes.Values)
                    index.RemoveVersion(previous, oldOffset);
                _appendCollector.Append(record);
            }
            catch
            {
                TryRecoverInMemoryMaps();
                throw;
            }
        });
    }
}
