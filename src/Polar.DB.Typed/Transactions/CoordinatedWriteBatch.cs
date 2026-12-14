using Polar.DB.Typed.Transactions;

namespace Polar.DB.Typed;

/// <summary>One explicit mutation per logical key; commit once.</summary>
public sealed class CoordinatedWriteBatch
{
    private readonly CoordinatedDatabase _database;
    private readonly List<IBatchTable> _tables = new();
    private bool _consumed;
    private int _operationCount;

    internal CoordinatedWriteBatch(CoordinatedDatabase database) => _database = database;

    public CoordinatedWriteBatch Append<T>(DbSet<T> table, T value) =>
        Add(table, new(MutationKind.Append, value, null));
    public CoordinatedWriteBatch Replace<T>(DbSet<T> table, T value) =>
        Add(table, new(MutationKind.Replace, value, null));
    public CoordinatedWriteBatch Delete<T>(DbSet<T> table, IComparable key) =>
        Add(table, new(MutationKind.Delete, default, key ?? throw new ArgumentNullException(nameof(key))));

    private CoordinatedWriteBatch Add<T>(DbSet<T> table, BatchMutation<T> mutation)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (_consumed) throw new InvalidOperationException("Batch already consumed.");
        if (_operationCount >= 100_000) throw new InvalidOperationException("Batch exceeds 100,000 mutations.");
        var group = _tables.OfType<BatchTable<T>>().FirstOrDefault(t => ReferenceEquals(t.Table, table));
        if (group == null) { group = new BatchTable<T>(table); _tables.Add(group); }
        group.Mutations.Add(mutation);
        _operationCount++;
        return this;
    }

    /// <summary>After journal publication a failure requires reopening, not retrying the batch.</summary>
    public void Commit()
    {
        if (_consumed) throw new InvalidOperationException("Batch already consumed.");
        _consumed = true;
        _database.Commit(_tables);
    }
}
