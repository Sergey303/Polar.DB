using Polar.DB.Typed.Concurrency;

namespace Polar.DB.Typed.Transactions;

internal enum MutationKind { Append, Replace, Delete }
internal sealed record BatchMutation<T>(MutationKind Kind, T? Value, IComparable? Key);
internal sealed record PreparedBatchTable(RedoEntry Entry, Action Apply, Action Poison);

internal interface IBatchTable
{
    object Table { get; }
    QueryDependency Dependency { get; }
    PreparedBatchTable Prepare();
}

internal sealed class BatchTable<T>(DbSet<T> table) : IBatchTable
{
    public object Table => table;
    public QueryDependency Dependency => table.QueryDependency;
    internal List<BatchMutation<T>> Mutations { get; } = new();
    public PreparedBatchTable Prepare() => table.PrepareBatch(Mutations);
}
