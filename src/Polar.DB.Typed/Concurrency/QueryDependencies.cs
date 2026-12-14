namespace Polar.DB.Typed.Concurrency;

// IDs are shared across closed generic DbSet types, and ordered identically
// by every query. No query acquires a second gate in an arbitrary order.
internal sealed class QueryDependency(DbSetGate gate, Func<long> revision, Action validate)
{
    private static long _nextId;
    internal long Id { get; } = Interlocked.Increment(ref _nextId);
    internal long Revision => revision();
    internal void Execute(Action action)
    {
        validate();
        gate.Write(() => { validate(); action(); });
    }
}

internal sealed class QueryDependencies
{
    private readonly QueryDependency[] _tables;
    internal QueryDependencies(QueryDependency table) => _tables = new[] { table };
    private QueryDependencies(QueryDependency[] tables) => _tables = tables;

    internal QueryDependencies Combine(QueryDependencies other) =>
        new(_tables.Concat(other._tables).DistinctBy(t => t.Id).OrderBy(t => t.Id).ToArray());

    // Lock only for a bounded synchronous evaluation, never across requests.
    // This is a consistent in-process read cut, not a durable write transaction.
    internal TResult Execute<TResult>(Func<TResult> action)
    {
        TResult result = default!;
        void Enter(int i)
        {
            if (i == _tables.Length) result = action();
            else _tables[i].Execute(() => Enter(i + 1));
        }
        Enter(0);
        return result;
    }

    internal long[] Capture() => _tables.Select(t => t.Revision).ToArray();

    internal void Validate(long[] revisions)
    {
        for (int i = 0; i < _tables.Length; i++)
            if (_tables[i].Revision != revisions[i])
                throw new InvalidOperationException("Prepared selection invalidated by table mutation.");
    }
}
