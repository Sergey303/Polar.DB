namespace Polar.DB.Typed.Concurrency;

internal sealed class DbSetGate : IDisposable
{
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly object _sequenceReadLock = new();
    private bool _poisoned;
    internal void Poison() => _poisoned = true;
    private void EnsureUsable()
    {
        if (_poisoned) throw new InvalidOperationException("Table requires committed-batch recovery.");
    }

    public TResult Read<TResult>(Func<TResult> read)
    {
        _lock.EnterReadLock();
        try { EnsureUsable(); return read(); }
        finally { _lock.ExitReadLock(); }
    }

    public TResult SequenceRead<TResult>(Func<TResult> read)
    {
        _lock.EnterReadLock();
        try
        {
            EnsureUsable();
            lock (_sequenceReadLock)
            {
                return read();
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public void Write(Action write, Action? rollback = null)
    {
        _lock.EnterWriteLock();
        try { EnsureUsable(); write(); }
        catch
        {
            rollback?.Invoke();
            throw;
        }
        finally { _lock.ExitWriteLock(); }
    }

    public void Dispose() => _lock.Dispose();
}
